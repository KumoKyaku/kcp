using System;
using System.Net.Sockets.Kcp;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;

namespace KcpBenchmark.Benchmarks
{
    /// <summary>
    /// 对比三种 SegmentManager（Simple / Pool / UnSafe）在分配、编解码、释放上的开销，
    /// 以及 ReadHeader 协议头解析性能。
    /// </summary>
    [MemoryDiagnoser]
    [Orderer(SummaryOrderPolicy.FastestToSlowest)]
    [RankColumn]
    public class SegmentManagerBenchmarks
    {
        private byte[] _payload;
        private byte[] _encodeBuffer;
        private byte[] _headerPacket;

        // UnSafeSegManager.blockSize=1536，扣除头与本地字段(40)后最大 1496，这里上限取默认 MSS 1376
        [Params(64, 512, 1376)]
        public int PayloadSize { get; set; }

        [GlobalSetup]
        public void GlobalSetup()
        {
            _payload = BenchmarkHelpers.CreatePayload(PayloadSize);
            _encodeBuffer = new byte[PayloadSize + KcpConst.IKCP_OVERHEAD];
            _headerPacket = new byte[PayloadSize + KcpConst.IKCP_OVERHEAD];

            // 预编码一帧合法报文用于单独评估 ReadHeader
            var seg = SimpleSegManager.Default.Alloc(PayloadSize);
            try
            {
                seg.conv = 1001;
                seg.cmd = KcpConst.IKCP_CMD_PUSH;
                seg.frg = 0;
                seg.wnd = 128;
                seg.ts = 123456;
                seg.sn = 42;
                seg.una = 41;
                _payload.AsSpan().CopyTo(seg.data);
                seg.Encode(_headerPacket);
            }
            finally
            {
                SimpleSegManager.Default.Free(seg);
            }
        }

        [Benchmark(Baseline = true)]
        public int SimpleSegManager_AllocEncodeFree()
        {
            var seg = SimpleSegManager.Default.Alloc(PayloadSize);
            seg.conv = 1001;
            seg.cmd = KcpConst.IKCP_CMD_PUSH;
            seg.frg = 0;
            seg.wnd = 128;
            seg.ts = 123456;
            seg.sn = 42;
            seg.una = 41;
            _payload.AsSpan().CopyTo(seg.data);
            int written = seg.Encode(_encodeBuffer);
            SimpleSegManager.Default.Free(seg);
            return written;
        }

        [Benchmark]
        public int PoolSegManager_AllocEncodeFree()
        {
            var seg = PoolSegManager.Default.Alloc(PayloadSize);
            seg.conv = 1001;
            seg.cmd = KcpConst.IKCP_CMD_PUSH;
            seg.frg = 0;
            seg.wnd = 128;
            seg.ts = 123456;
            seg.sn = 42;
            seg.una = 41;
            _payload.AsSpan().CopyTo(seg.data);
            int written = seg.Encode(_encodeBuffer);
            PoolSegManager.Default.Free(seg);
            return written;
        }

        [Benchmark]
        public int UnSafeSegManager_AllocEncodeFree()
        {
            var seg = UnSafeSegManager.Default.Alloc(PayloadSize);
            seg.conv = 1001;
            seg.cmd = KcpConst.IKCP_CMD_PUSH;
            seg.frg = 0;
            seg.wnd = 128;
            seg.ts = 123456;
            seg.sn = 42;
            seg.una = 41;
            _payload.AsSpan().CopyTo(seg.data);
            int written = seg.Encode(_encodeBuffer);
            UnSafeSegManager.Default.Free(seg);
            return written;
        }

        [Benchmark]
        public uint KcpSegment_ReadHeader()
        {
            uint conv = 0, ts = 0, sn = 0, una = 0, len = 0;
            ushort wnd = 0;
            byte cmd = 0, frg = 0;
            KcpCore<KcpSegment>.ReadHeader(_headerPacket, ref conv, ref cmd, ref frg, ref wnd, ref ts, ref sn, ref una, ref len);
            return conv + ts + sn + una + len + wnd + cmd + frg;
        }
    }
}
