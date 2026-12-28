using System;
using System.Buffers;
using System.Net.Sockets.Kcp;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;

namespace KcpBenchmark.Benchmarks
{
    /// <summary>
    /// 对比 Kcp 的多种同步接收 API（Recv/TryRecv + Span/IBufferWriter/IMemoryOwner）
    /// 以及 KcpIO 的异步收发 API（ArraySegment/IBufferWriter）开销。
    /// </summary>
    [MemoryDiagnoser]
    [Orderer(SummaryOrderPolicy.FastestToSlowest)]
    [RankColumn]
    public class KcpRecvApiBenchmarks
    {
        private byte[] _payload;
        private byte[] _recvBuffer;
        private ArrayBufferWriter<byte> _recvWriter;
        private ArrayBufferWriter<byte> _ioOutWriter;
        private ArrayBufferWriter<byte> _ioAckWriter;
        private ArraySegment<byte> _recvSegment;
        private DateTimeOffset _now;

        private PoolSegManager.Kcp _kcpA;
        private PoolSegManager.Kcp _kcpB;
        private PoolSegManager.KcpIO _ioA;
        private PoolSegManager.KcpIO _ioB;

        [Params(512)]
        public int PayloadSize { get; set; }

        [GlobalSetup]
        public void GlobalSetup()
        {
            _payload = BenchmarkHelpers.CreatePayload(PayloadSize);
            _recvBuffer = new byte[PayloadSize];
            _recvSegment = new ArraySegment<byte>(_recvBuffer);
            _recvWriter = new ArrayBufferWriter<byte>(PayloadSize);
            _ioOutWriter = new ArrayBufferWriter<byte>(PayloadSize + 128);
            _ioAckWriter = new ArrayBufferWriter<byte>(128);
            _now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            var cbA = new DirectLoopbackCallback<PoolSegManager.Seg>();
            var cbB = new DirectLoopbackCallback<PoolSegManager.Seg>();
            _kcpA = new PoolSegManager.Kcp(200, cbA, PooledArrayRentable.Shared);
            _kcpB = new PoolSegManager.Kcp(200, cbB, PooledArrayRentable.Shared);
            cbA.Peer = _kcpB;
            cbB.Peer = _kcpA;

            _kcpA.NoDelay(1, 10, 2, 1);
            _kcpA.WndSize(256, 256);
            _kcpA.Update(_now);

            _kcpB.NoDelay(1, 10, 2, 1);
            _kcpB.WndSize(256, 256);
            _kcpB.Update(_now);

            _ioA = new PoolSegManager.KcpIO(201);
            _ioB = new PoolSegManager.KcpIO(201);

            _ioA.NoDelay(1, 10, 2, 1);
            _ioA.WndSize(256, 256);
            _ioA.Update(_now);

            _ioB.NoDelay(1, 10, 2, 1);
            _ioB.WndSize(256, 256);
            _ioB.Update(_now);
        }

        [GlobalCleanup]
        public void GlobalCleanup()
        {
            _kcpA?.Dispose();
            _kcpB?.Dispose();
            _ioA?.Dispose();
            _ioB?.Dispose();
        }

        private void SendAndFlushKcp()
        {
            _now = _now.AddMilliseconds(10);
            _kcpA.Send(_payload);
            _kcpA.Update(_now);
        }

        private int FinishAckKcp(int recvLen)
        {
            _kcpB.Update(_now);
            if (recvLen != PayloadSize)
            {
                throw new InvalidOperationException($"Kcp 接收长度异常：期望 {PayloadSize}，实际 {recvLen}");
            }

            return recvLen;
        }

        [Benchmark(Baseline = true)]
        public int Kcp_Recv_Span()
        {
            SendAndFlushKcp();
            int len = _kcpB.Recv(_recvBuffer);
            return FinishAckKcp(len);
        }

        [Benchmark]
        public int Kcp_Recv_BufferWriter()
        {
            SendAndFlushKcp();
            _recvWriter.ResetWrittenCount();
            int len = _kcpB.Recv(_recvWriter);
            return FinishAckKcp(len);
        }

        [Benchmark]
        public int Kcp_TryRecv_MemoryOwner()
        {
            SendAndFlushKcp();
            var (buffer, len) = _kcpB.TryRecv();
            using (buffer)
            {
                return FinishAckKcp(len);
            }
        }

        [Benchmark]
        public int Kcp_TryRecv_BufferWriter()
        {
            SendAndFlushKcp();
            _recvWriter.ResetWrittenCount();
            int len = _kcpB.TryRecv(_recvWriter);
            return FinishAckKcp(len);
        }

        [Benchmark]
        public async Task<int> KcpIO_RecvAsync_ArraySegment()
        {
            _now = _now.AddMilliseconds(10);
            _ioA.Send(_payload);
            _ioA.Update(_now);

            _ioOutWriter.ResetWrittenCount();
            await _ioA.OutputAsync(_ioOutWriter);
            _ioB.Input(_ioOutWriter.WrittenSpan);

            int len = await _ioB.RecvAsync(_recvSegment);

            // 刷出 ACK 并喂回发送端，防止 snd_buf 在高频基准下堆积
            _ioB.Update(_now);
            _ioAckWriter.ResetWrittenCount();
            await _ioB.OutputAsync(_ioAckWriter);
            _ioA.Input(_ioAckWriter.WrittenSpan);

            if (len != PayloadSize)
            {
                throw new InvalidOperationException($"KcpIO 接收长度异常：期望 {PayloadSize}，实际 {len}");
            }

            return len;
        }

        [Benchmark]
        public async Task<int> KcpIO_RecvAsync_BufferWriter()
        {
            _now = _now.AddMilliseconds(10);
            _ioA.Send(_payload);
            _ioA.Update(_now);

            _ioOutWriter.ResetWrittenCount();
            await _ioA.OutputAsync(_ioOutWriter);
            _ioB.Input(_ioOutWriter.WrittenSpan);

            _recvWriter.ResetWrittenCount();
            await _ioB.RecvAsync(_recvWriter);
            int len = _recvWriter.WrittenCount;

            _ioB.Update(_now);
            _ioAckWriter.ResetWrittenCount();
            await _ioB.OutputAsync(_ioAckWriter);
            _ioA.Input(_ioAckWriter.WrittenSpan);

            if (len != PayloadSize)
            {
                throw new InvalidOperationException($"KcpIO 接收长度异常：期望 {PayloadSize}，实际 {len}");
            }

            return len;
        }
    }
}
