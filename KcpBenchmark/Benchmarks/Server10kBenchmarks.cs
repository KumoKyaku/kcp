using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets.Kcp;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;

namespace KcpBenchmark.Benchmarks
{
    /// <summary>
    /// 服务端 10,000 并发基准配置档位。
    /// </summary>
    public enum ServerProfile
    {
        /// <summary>
        /// 推荐生产配置：PoolSegManager + MemoryPool&lt;byte&gt;.Shared 缓冲池。
        /// </summary>
        Pool_MemoryPoolRentable,

        /// <summary>
        /// 默认开箱配置：SimpleSegManager + 未传入外部 IRentable。
        /// </summary>
        Simple_DefaultBuffer
    }

    /// <summary>
    /// 10,000 并发连接服务端基准测试（响应 Issue #40）。
    /// 模拟单 UDP 端口服务端通过 conv 路由表分发入站报文，并评估：
    /// 1. 空闲连接 10ms 帧轮询（单线程 vs 按处理器核数静态分片并行）；
    /// 2. 10% 活跃连接（1,000 活跃 + 9,000 空闲）与 100% 全量活跃连接的 64B Echo 闭环开销。
    /// 注意：Echo 基准包含客户端发送、conv 路由、服务端回显及客户端 ACK 回传的完整闭环开销。
    /// </summary>
    [MemoryDiagnoser]
    [Orderer(SummaryOrderPolicy.FastestToSlowest)]
    [RankColumn]
    public class Server10kBenchmarks
    {
        private const int ConnectionCount = 10_000;
        private const int PayloadSize = 64;

        private byte[] _payload;
        private byte[] _singleThreadRecvBuffer;
        private IServerTopology _topology;

        [Params(ServerProfile.Pool_MemoryPoolRentable, ServerProfile.Simple_DefaultBuffer)]
        public ServerProfile Profile { get; set; }

        [GlobalSetup]
        public void GlobalSetup()
        {
            _payload = BenchmarkHelpers.CreatePayload(PayloadSize);
            _singleThreadRecvBuffer = new byte[PayloadSize];

            var startTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            _topology = Profile switch
            {
                ServerProfile.Pool_MemoryPoolRentable => new ServerTopology<PoolSegManager.Seg>(
                    ConnectionCount,
                    PayloadSize,
                    startTime,
                    (conv, cb) => new PoolSegManager.Kcp(conv, cb, MemoryPoolRentable.Shared)),
                ServerProfile.Simple_DefaultBuffer => new ServerTopology<KcpSegment>(
                    ConnectionCount,
                    PayloadSize,
                    startTime,
                    (conv, cb) => new SimpleSegManager.Kcp(conv, cb, null)),
                _ => throw new ArgumentOutOfRangeException(nameof(Profile), Profile, "未知的服务端配置档位")
            };
        }

        [GlobalCleanup]
        public void GlobalCleanup()
        {
            _topology?.Dispose();
            _topology = null;
        }

        [Benchmark(Baseline = true)]
        public int IdleTick_10k_SingleThread()
        {
            return _topology.IdleTickSingleThread();
        }

        [Benchmark]
        public int IdleTick_10k_Parallel()
        {
            return _topology.IdleTickParallel();
        }

        [Benchmark]
        public int Active10Pct_EchoTick_10k_SingleThread()
        {
            return _topology.Active10PctEchoTickSingleThread(_payload, _singleThreadRecvBuffer);
        }

        [Benchmark]
        public int Active100Pct_EchoTick_10k_SingleThread()
        {
            return _topology.Active100PctEchoTickSingleThread(_payload, _singleThreadRecvBuffer);
        }

        [Benchmark]
        public int Active100Pct_EchoTick_10k_Parallel()
        {
            return _topology.Active100PctEchoTickParallel(_payload);
        }

        private interface IServerTopology : IDisposable
        {
            int IdleTickSingleThread();
            int IdleTickParallel();
            int Active10PctEchoTickSingleThread(ReadOnlySpan<byte> payload, Span<byte> recvBuffer);
            int Active100PctEchoTickSingleThread(ReadOnlySpan<byte> payload, Span<byte> recvBuffer);
            int Active100PctEchoTickParallel(byte[] payload);
        }

        private sealed class ServerSession<TSegment>
            where TSegment : IKcpSegment
        {
            public Kcp<TSegment> Client { get; set; }
            public Kcp<TSegment> Server { get; set; }
        }

        /// <summary>
        /// 客户端到服务端路由回调：解析报文前 4 字节小端 conv，再经 ConcurrentDictionary 分发。
        /// </summary>
        private sealed class ClientToServerRouterCallback<TSegment> : IKcpCallback
            where TSegment : IKcpSegment
        {
            private readonly ConcurrentDictionary<uint, ServerSession<TSegment>> _router;

            public ClientToServerRouterCallback(ConcurrentDictionary<uint, ServerSession<TSegment>> router)
            {
                _router = router;
            }

            public void Output(IMemoryOwner<byte> buffer, int avalidLength)
            {
                using (buffer)
                {
                    ReadOnlySpan<byte> span = buffer.Memory.Span.Slice(0, avalidLength);
                    if (span.Length < KcpConst.IKCP_OVERHEAD)
                    {
                        return;
                    }

                    uint conv = BinaryPrimitives.ReadUInt32LittleEndian(span);
                    if (_router.TryGetValue(conv, out ServerSession<TSegment> session))
                    {
                        session.Server.Input(span);
                    }
                }
            }
        }

        /// <summary>
        /// 服务端到客户端回传回调：直接投递回对应客户端并立即归还发送缓冲区。
        /// </summary>
        private sealed class ServerToClientCallback<TSegment> : IKcpCallback
            where TSegment : IKcpSegment
        {
            private readonly ServerSession<TSegment> _session;

            public ServerToClientCallback(ServerSession<TSegment> session)
            {
                _session = session;
            }

            public void Output(IMemoryOwner<byte> buffer, int avalidLength)
            {
                using (buffer)
                {
                    _session.Client.Input(buffer.Memory.Span.Slice(0, avalidLength));
                }
            }
        }

        private sealed class ServerTopology<TSegment> : IServerTopology
            where TSegment : IKcpSegment
        {
            private readonly ServerSession<TSegment>[] _sessions;
            private readonly ConcurrentDictionary<uint, ServerSession<TSegment>> _router;
            private readonly int _payloadSize;
            private readonly int _workerCount;
            private DateTimeOffset _now;
            private int _tickPhase;

            public ServerTopology(
                int connectionCount,
                int payloadSize,
                DateTimeOffset startTime,
                Func<uint, IKcpCallback, Kcp<TSegment>> factory)
            {
                _payloadSize = payloadSize;
                _now = startTime;
                _workerCount = Math.Max(1, Environment.ProcessorCount);
                _sessions = new ServerSession<TSegment>[connectionCount];
                _router = new ConcurrentDictionary<uint, ServerSession<TSegment>>(
                    concurrencyLevel: _workerCount,
                    capacity: connectionCount);

                // 所有客户端共享同一个基于 conv 的入站路由回调，模拟单端口 UDP 服务端分发
                var clientCallback = new ClientToServerRouterCallback<TSegment>(_router);

                for (int i = 0; i < connectionCount; i++)
                {
                    uint conv = (uint)(i + 1);
                    var session = new ServerSession<TSegment>();
                    var serverCallback = new ServerToClientCallback<TSegment>(session);

                    var client = factory(conv, clientCallback);
                    var server = factory(conv, serverCallback);

                    client.NoDelay(1, 10, 2, 1);
                    client.WndSize(128, 128);
                    client.Update(_now);

                    server.NoDelay(1, 10, 2, 1);
                    server.WndSize(128, 128);
                    server.Update(_now);

                    session.Client = client;
                    session.Server = server;

                    _sessions[i] = session;
                    _router[conv] = session;
                }
            }

            public int IdleTickSingleThread()
            {
                _now = _now.AddMilliseconds(10);
                DateTimeOffset tickTime = _now;
                ServerSession<TSegment>[] sessions = _sessions;

                for (int i = 0; i < sessions.Length; i++)
                {
                    sessions[i].Server.Update(tickTime);
                }

                return sessions.Length;
            }

            public int IdleTickParallel()
            {
                _now = _now.AddMilliseconds(10);
                DateTimeOffset tickTime = _now;
                ServerSession<TSegment>[] sessions = _sessions;
                int total = sessions.Length;
                int workers = _workerCount;

                // 按静态分区将连接绑定到互不重叠的切片，满足单连接 Update 单线程调用约束
                Parallel.For(0, workers, workerId =>
                {
                    int start = (int)((long)total * workerId / workers);
                    int end = (int)((long)total * (workerId + 1) / workers);
                    for (int i = start; i < end; i++)
                    {
                        sessions[i].Server.Update(tickTime);
                    }
                });

                return total;
            }

            public int Active10PctEchoTickSingleThread(ReadOnlySpan<byte> payload, Span<byte> recvBuffer)
            {
                // 推进 10ms 执行数据发送与回显，再推进 10ms 让客户端立即刷出 ACK 清空服务端 snd_buf
                DateTimeOffset sendTime = _now.AddMilliseconds(10);
                DateTimeOffset ackTime = sendTime.AddMilliseconds(10);
                _now = ackTime;

                int phase = _tickPhase++ % 10;
                int totalRecv = 0;
                int activeCount = 0;
                ServerSession<TSegment>[] sessions = _sessions;

                for (int i = 0; i < sessions.Length; i++)
                {
                    ServerSession<TSegment> session = sessions[i];
                    if (i % 10 == phase)
                    {
                        totalRecv += ExecuteEcho(session, payload, recvBuffer, sendTime, ackTime);
                        activeCount++;
                    }
                    else
                    {
                        session.Server.Update(sendTime);
                    }
                }

                int expected = activeCount * _payloadSize;
                if (totalRecv != expected)
                {
                    throw new InvalidOperationException($"10% 活跃回显字节异常：期望 {expected}，实际 {totalRecv}");
                }

                return totalRecv;
            }

            public int Active100PctEchoTickSingleThread(ReadOnlySpan<byte> payload, Span<byte> recvBuffer)
            {
                DateTimeOffset sendTime = _now.AddMilliseconds(10);
                DateTimeOffset ackTime = sendTime.AddMilliseconds(10);
                _now = ackTime;

                int totalRecv = 0;
                ServerSession<TSegment>[] sessions = _sessions;

                for (int i = 0; i < sessions.Length; i++)
                {
                    totalRecv += ExecuteEcho(sessions[i], payload, recvBuffer, sendTime, ackTime);
                }

                int expected = sessions.Length * _payloadSize;
                if (totalRecv != expected)
                {
                    throw new InvalidOperationException($"100% 活跃回显字节异常：期望 {expected}，实际 {totalRecv}");
                }

                return totalRecv;
            }

            public int Active100PctEchoTickParallel(byte[] payload)
            {
                DateTimeOffset sendTime = _now.AddMilliseconds(10);
                DateTimeOffset ackTime = sendTime.AddMilliseconds(10);
                _now = ackTime;

                ServerSession<TSegment>[] sessions = _sessions;
                int total = sessions.Length;
                int workers = _workerCount;
                int payloadSize = _payloadSize;
                int totalRecv = 0;

                Parallel.For(0, workers, workerId =>
                {
                    // 每个 Worker 在栈上持有私有接收缓冲，避免跨线程竞争和堆分配
                    Span<byte> localRecvBuffer = stackalloc byte[payloadSize];
                    ReadOnlySpan<byte> localPayload = payload;
                    int localTotal = 0;

                    int start = (int)((long)total * workerId / workers);
                    int end = (int)((long)total * (workerId + 1) / workers);
                    for (int i = start; i < end; i++)
                    {
                        localTotal += ExecuteEcho(sessions[i], localPayload, localRecvBuffer, sendTime, ackTime);
                    }

                    Interlocked.Add(ref totalRecv, localTotal);
                });

                int expected = total * payloadSize;
                if (totalRecv != expected)
                {
                    throw new InvalidOperationException($"并行 100% 活跃回显字节异常：期望 {expected}，实际 {totalRecv}");
                }

                return totalRecv;
            }

            private int ExecuteEcho(
                ServerSession<TSegment> session,
                ReadOnlySpan<byte> payload,
                Span<byte> recvBuffer,
                DateTimeOffset sendTime,
                DateTimeOffset ackTime)
            {
                session.Client.Send(payload);
                session.Client.Update(sendTime);

                int serverRecv = session.Server.Recv(recvBuffer);
                if (serverRecv != _payloadSize)
                {
                    throw new InvalidOperationException($"服务端接收长度异常：期望 {_payloadSize}，实际 {serverRecv}");
                }

                session.Server.Send(recvBuffer.Slice(0, serverRecv));
                session.Server.Update(sendTime);

                int clientRecv = session.Client.Recv(recvBuffer);
                if (clientRecv != _payloadSize)
                {
                    throw new InvalidOperationException($"客户端接收长度异常：期望 {_payloadSize}，实际 {clientRecv}");
                }

                // 在下一 10ms 帧点刷新客户端以回传 ACK，确保服务端 snd_buf 即时清空
                session.Client.Update(ackTime);
                return clientRecv;
            }

            public void Dispose()
            {
                for (int i = 0; i < _sessions.Length; i++)
                {
                    ServerSession<TSegment> session = _sessions[i];
                    if (session != null)
                    {
                        session.Server?.Dispose();
                        session.Client?.Dispose();
                        _sessions[i] = null;
                    }
                }

                _router.Clear();
            }
        }
    }
}
