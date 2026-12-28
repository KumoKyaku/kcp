using System;
using System.Net.Sockets.Kcp;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;

namespace KcpBenchmark.Benchmarks
{
    /// <summary>
    /// 评估单窗口 64KB 突发传输（64 条 1KB 消息）下三种 SegmentManager 的批量吞吐与分配。
    /// </summary>
    [MemoryDiagnoser]
    [Orderer(SummaryOrderPolicy.FastestToSlowest)]
    [RankColumn]
    public class KcpThroughputBenchmarks
    {
        private const int MessageCount = 64;
        private const int MessageSize = 1024;

        private byte[] _payload;
        private byte[] _recvBuffer;
        private DateTimeOffset _now;

        private SimpleSegManager.Kcp _simpleA;
        private SimpleSegManager.Kcp _simpleB;
        private PoolSegManager.Kcp _poolA;
        private PoolSegManager.Kcp _poolB;
        private UnSafeSegManager.Kcp _unsafeA;
        private UnSafeSegManager.Kcp _unsafeB;

        [GlobalSetup]
        public void GlobalSetup()
        {
            _payload = BenchmarkHelpers.CreatePayload(MessageSize);
            _recvBuffer = new byte[MessageSize];
            _now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            (_simpleA, _simpleB) = CreatePair<SimpleSegManager.Kcp, KcpSegment>(300, (conv, cb) => new SimpleSegManager.Kcp(conv, cb, PooledArrayRentable.Shared));
            (_poolA, _poolB) = CreatePair<PoolSegManager.Kcp, PoolSegManager.Seg>(301, (conv, cb) => new PoolSegManager.Kcp(conv, cb, PooledArrayRentable.Shared));
            (_unsafeA, _unsafeB) = CreatePair<UnSafeSegManager.Kcp, KcpSegment>(302, (conv, cb) => new UnSafeSegManager.Kcp(conv, cb, PooledArrayRentable.Shared));
        }

        [GlobalCleanup]
        public void GlobalCleanup()
        {
            _simpleA?.Dispose();
            _simpleB?.Dispose();
            _poolA?.Dispose();
            _poolB?.Dispose();
            _unsafeA?.Dispose();
            _unsafeB?.Dispose();
        }

        private (TKcp a, TKcp b) CreatePair<TKcp, TSegment>(
            uint conv,
            Func<uint, IKcpCallback, TKcp> factory)
            where TKcp : Kcp<TSegment>
            where TSegment : IKcpSegment
        {
            var cbA = new DirectLoopbackCallback<TSegment>();
            var cbB = new DirectLoopbackCallback<TSegment>();
            var a = factory(conv, cbA);
            var b = factory(conv, cbB);
            cbA.Peer = b;
            cbB.Peer = a;

            a.NoDelay(1, 10, 2, 1);
            a.WndSize(256, 256);
            a.Update(_now);

            b.NoDelay(1, 10, 2, 1);
            b.WndSize(256, 256);
            b.Update(_now);
            return (a, b);
        }

        private int RunBurst<TSegment>(Kcp<TSegment> sender, Kcp<TSegment> receiver)
            where TSegment : IKcpSegment
        {
            _now = _now.AddMilliseconds(10);
            for (int i = 0; i < MessageCount; i++)
            {
                sender.Send(_payload);
            }

            sender.Update(_now);

            int totalRecv = 0;
            for (int i = 0; i < MessageCount; i++)
            {
                int n = receiver.Recv(_recvBuffer);
                if (n < 0)
                {
                    throw new InvalidOperationException($"突发接收中断：第 {i} 条返回 {n}");
                }
                totalRecv += n;
            }

            // 刷出 ACK 确保发送窗口彻底归零，避免后续基准迭代堆积窗口
            receiver.Update(_now);

            if (totalRecv != MessageCount * MessageSize)
            {
                throw new InvalidOperationException($"累计接收异常：期望 {MessageCount * MessageSize}，实际 {totalRecv}");
            }

            if (sender.WaitSnd != 0)
            {
                throw new InvalidOperationException($"发送队列未清空：WaitSnd={sender.WaitSnd}");
            }

            return totalRecv;
        }

        [Benchmark(Baseline = true)]
        public int Simple_Burst64KB() => RunBurst(_simpleA, _simpleB);

        [Benchmark]
        public int Pool_Burst64KB() => RunBurst(_poolA, _poolB);

        [Benchmark]
        public int UnSafe_Burst64KB() => RunBurst(_unsafeA, _unsafeB);
    }
}
