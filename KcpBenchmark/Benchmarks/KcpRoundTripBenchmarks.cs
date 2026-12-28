using System;
using System.Net.Sockets.Kcp;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;

namespace KcpBenchmark.Benchmarks
{
    /// <summary>
    /// 对比不同 SegmentManager 与 IRentable 缓冲区策略在完整双端往返（发送、刷新、接收、ACK 闭环）
    /// 下的吞吐耗时与 GC 分配。
    /// </summary>
    [MemoryDiagnoser]
    [Orderer(SummaryOrderPolicy.FastestToSlowest)]
    [RankColumn]
    public class KcpRoundTripBenchmarks
    {
        private byte[] _payload;
        private byte[] _recvBuffer;
        private DateTimeOffset _now;

        private SimpleSegManager.Kcp _simpleDefaultA;
        private SimpleSegManager.Kcp _simpleDefaultB;
        private SimpleSegManager.Kcp _simplePooledA;
        private SimpleSegManager.Kcp _simplePooledB;
        private PoolSegManager.Kcp _poolDefaultA;
        private PoolSegManager.Kcp _poolDefaultB;
        private PoolSegManager.Kcp _poolMemPoolA;
        private PoolSegManager.Kcp _poolMemPoolB;
        private PoolSegManager.Kcp _poolPooledA;
        private PoolSegManager.Kcp _poolPooledB;
        private UnSafeSegManager.Kcp _unsafePooledA;
        private UnSafeSegManager.Kcp _unsafePooledB;

        // 覆盖小包、中包以及跨 MTU 多分片（4096 字节）场景
        [Params(64, 512, 4096)]
        public int PayloadSize { get; set; }

        [GlobalSetup]
        public void GlobalSetup()
        {
            _payload = BenchmarkHelpers.CreatePayload(PayloadSize);
            _recvBuffer = new byte[PayloadSize];
            _now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            (_simpleDefaultA, _simpleDefaultB) = CreatePair<SimpleSegManager.Kcp, KcpSegment>(100, (conv, cb, r) => new SimpleSegManager.Kcp(conv, cb, r), null);
            (_simplePooledA, _simplePooledB) = CreatePair<SimpleSegManager.Kcp, KcpSegment>(101, (conv, cb, r) => new SimpleSegManager.Kcp(conv, cb, r), PooledArrayRentable.Shared);
            (_poolDefaultA, _poolDefaultB) = CreatePair<PoolSegManager.Kcp, PoolSegManager.Seg>(102, (conv, cb, r) => new PoolSegManager.Kcp(conv, cb, r), null);
            (_poolMemPoolA, _poolMemPoolB) = CreatePair<PoolSegManager.Kcp, PoolSegManager.Seg>(103, (conv, cb, r) => new PoolSegManager.Kcp(conv, cb, r), MemoryPoolRentable.Shared);
            (_poolPooledA, _poolPooledB) = CreatePair<PoolSegManager.Kcp, PoolSegManager.Seg>(104, (conv, cb, r) => new PoolSegManager.Kcp(conv, cb, r), PooledArrayRentable.Shared);
            (_unsafePooledA, _unsafePooledB) = CreatePair<UnSafeSegManager.Kcp, KcpSegment>(105, (conv, cb, r) => new UnSafeSegManager.Kcp(conv, cb, r), PooledArrayRentable.Shared);
        }

        [GlobalCleanup]
        public void GlobalCleanup()
        {
            _simpleDefaultA?.Dispose();
            _simpleDefaultB?.Dispose();
            _simplePooledA?.Dispose();
            _simplePooledB?.Dispose();
            _poolDefaultA?.Dispose();
            _poolDefaultB?.Dispose();
            _poolMemPoolA?.Dispose();
            _poolMemPoolB?.Dispose();
            _poolPooledA?.Dispose();
            _poolPooledB?.Dispose();
            _unsafePooledA?.Dispose();
            _unsafePooledB?.Dispose();
        }

        private (TKcp a, TKcp b) CreatePair<TKcp, TSegment>(
            uint conv,
            Func<uint, IKcpCallback, IRentable, TKcp> factory,
            IRentable rentable)
            where TKcp : Kcp<TSegment>
            where TSegment : IKcpSegment
        {
            var cbA = new DirectLoopbackCallback<TSegment>();
            var cbB = new DirectLoopbackCallback<TSegment>();
            var a = factory(conv, cbA, rentable);
            var b = factory(conv, cbB, rentable);
            cbA.Peer = b;
            cbB.Peer = a;

            ConfigureEndpoint(a);
            ConfigureEndpoint(b);
            return (a, b);
        }

        private void ConfigureEndpoint<TSegment>(Kcp<TSegment> kcp)
            where TSegment : IKcpSegment
        {
            kcp.NoDelay(1, 10, 2, 1);
            kcp.WndSize(256, 256);
            // 预先执行一次 Update 初始化内部刷新时间戳
            kcp.Update(_now);
        }

        private int RunRoundTrip<TSegment>(Kcp<TSegment> sender, Kcp<TSegment> receiver)
            where TSegment : IKcpSegment
        {
            // 每次使用确定性 10ms 步进，匹配 NoDelay 的 interval 设置，避免依赖真实时钟
            _now = _now.AddMilliseconds(10);
            sender.Send(_payload);
            sender.Update(_now);
            int recvLen = receiver.Recv(_recvBuffer);
            // 接收端 Update 立即回传 ACK 清空发送端 snd_buf，防止队列无限膨胀
            receiver.Update(_now);

            if (recvLen != PayloadSize)
            {
                throw new InvalidOperationException($"接收长度异常：期望 {PayloadSize}，实际 {recvLen}");
            }

            return recvLen;
        }

        [Benchmark(Baseline = true)]
        public int Simple_DefaultBuffer() => RunRoundTrip(_simpleDefaultA, _simpleDefaultB);

        [Benchmark]
        public int Simple_PooledRentable() => RunRoundTrip(_simplePooledA, _simplePooledB);

        [Benchmark]
        public int Pool_DefaultBuffer() => RunRoundTrip(_poolDefaultA, _poolDefaultB);

        [Benchmark]
        public int Pool_MemoryPoolRentable() => RunRoundTrip(_poolMemPoolA, _poolMemPoolB);

        [Benchmark]
        public int Pool_PooledRentable() => RunRoundTrip(_poolPooledA, _poolPooledB);

        [Benchmark]
        public int UnSafe_PooledRentable() => RunRoundTrip(_unsafePooledA, _unsafePooledB);
    }
}
