using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets.Kcp;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace System.Net.Sockets.Kcp.Tests
{
    [TestClass]
    public class BugFixRegressionTests
    {
        private sealed class InspectableKcp : SimpleSegManager.Kcp
        {
            public InspectableKcp(uint conv, IKcpCallback callback, IRentable rentable = null)
                : base(conv, callback, rentable)
            {
            }

            public uint Nodelay => nodelay;
            public uint RxMinRto => rx_minrto;
            public uint IntervalValue => interval;
            public uint RcvWnd => rcv_wnd;
            public uint SndWnd => snd_wnd;
            public uint Cwnd => cwnd;
            public uint Ssthresh => ssthresh;
            public uint Probe => probe;

            public void SetCwnd(uint value) => cwnd = value;
            public void SetSsthresh(uint value) => ssthresh = value;
            public void InvokeFlush() => Flush();
        }

        private sealed class PacketCallback : IKcpCallback
        {
            private readonly Action<byte[]> _handler;

            public PacketCallback(Action<byte[]> handler)
            {
                _handler = handler;
            }

            public void Output(IMemoryOwner<byte> buffer, int avalidLength)
            {
                using (buffer)
                {
                    _handler(buffer.Memory.Span.Slice(0, avalidLength).ToArray());
                }
            }
        }

        private sealed class CountingSegmentManager : ISegmentManager<KcpSegment>
        {
            private readonly ISegmentManager<KcpSegment> _inner = SimpleSegManager.Default;
            private int _allocCount;
            private int _freeCount;

            public int AllocCount => Volatile.Read(ref _allocCount);
            public int FreeCount => Volatile.Read(ref _freeCount);

            public KcpSegment Alloc(int appendDateSize)
            {
                Interlocked.Increment(ref _allocCount);
                return _inner.Alloc(appendDateSize);
            }

            public void Free(KcpSegment seg)
            {
                Interlocked.Increment(ref _freeCount);
                _inner.Free(seg);
            }
        }

        private sealed class ChunkSegment : ReadOnlySequenceSegment<byte>
        {
            public ChunkSegment(ReadOnlyMemory<byte> memory)
            {
                Memory = memory;
            }

            public ChunkSegment Append(ReadOnlyMemory<byte> memory)
            {
                var next = new ChunkSegment(memory)
                {
                    RunningIndex = RunningIndex + Memory.Length
                };
                Next = next;
                return next;
            }
        }

        private static ReadOnlySequence<byte> BuildMultiSegmentSequence(byte[] data, int chunkSize)
        {
            int offset = 0;
            ChunkSegment first = null;
            ChunkSegment last = null;
            while (offset < data.Length)
            {
                int count = Math.Min(chunkSize, data.Length - offset);
                var mem = new ReadOnlyMemory<byte>(data, offset, count);
                if (first == null)
                {
                    first = new ChunkSegment(mem);
                    last = first;
                }
                else
                {
                    last = last.Append(mem);
                }

                offset += count;
            }

            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        private static byte[] BuildPacket(uint conv, byte cmd, byte frg, ushort wnd, uint ts, uint sn, uint una, byte[] payload = null)
        {
            int len = payload?.Length ?? 0;
            var pkt = new byte[KcpConst.IKCP_OVERHEAD + len];
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), conv);
            pkt[4] = cmd;
            pkt[5] = frg;
            BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(6, 2), wnd);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(8, 4), ts);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(12, 4), sn);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(16, 4), una);
            BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(20, 4), (uint)len);
            if (len > 0)
            {
                Array.Copy(payload, 0, pkt, KcpConst.IKCP_OVERHEAD, len);
            }

            return pkt;
        }

        private static byte[] MakePattern(int length, byte seed = 1)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)((i * 31 + seed) % 256);
            }

            return data;
        }

        [TestMethod]
        public void TestNoDelayDisableAndNegativeIntervalIgnored()
        {
            using (var kcp = new InspectableKcp(300, new PacketCallback(_ => { })))
            {
                Assert.AreEqual(0, kcp.NoDelay(1, 20, 2, 1));
                Assert.AreEqual(1u, kcp.Nodelay);
                Assert.AreEqual((uint)KcpConst.IKCP_RTO_NDL, kcp.RxMinRto);
                Assert.AreEqual(20u, kcp.IntervalValue);
                Assert.AreEqual(2, kcp.fastresend);

                // Disabling nodelay must restore rx_minrto, and negative interval must be ignored (not clamped to 0).
                Assert.AreEqual(0, kcp.NoDelay(0, -1, -1, -1));
                Assert.AreEqual(0u, kcp.Nodelay);
                Assert.AreEqual((uint)KcpConst.IKCP_RTO_MIN, kcp.RxMinRto);
                Assert.AreEqual(20u, kcp.IntervalValue);
                Assert.AreEqual(2, kcp.fastresend);

                Assert.AreEqual(0, kcp.NoDelay(-1, 50, -1, -1));
                Assert.AreEqual(0u, kcp.Nodelay);
                Assert.AreEqual(50u, kcp.IntervalValue);
            }
        }

        [TestMethod]
        public void TestWndSizeClampsRcvWndToMinimum128()
        {
            using (var kcp = new InspectableKcp(301, new PacketCallback(_ => { })))
            {
                Assert.AreEqual(0, kcp.WndSize(16, 16));
                Assert.AreEqual(16u, kcp.SndWnd);
                Assert.AreEqual((uint)KcpConst.IKCP_WND_RCV, kcp.RcvWnd);

                Assert.AreEqual(0, kcp.WndSize(16, 256));
                Assert.AreEqual(16u, kcp.SndWnd);
                Assert.AreEqual(256u, kcp.RcvWnd);
            }
        }

        [TestMethod]
        public void TestSendMaxFragmentsMatchesC_127Allowed_128Rejected()
        {
            const int mss = KcpConst.IKCP_MTU_DEF - KcpConst.IKCP_OVERHEAD; // 1376
            var maxAllowed = new byte[127 * mss];
            var tooManyExact = new byte[128 * mss];
            var tooManyPlusOne = new byte[127 * mss + 1];

            using (var kcp = new SimpleSegManager.Kcp(302, new PacketCallback(_ => { })))
            {
                Assert.AreEqual(maxAllowed.Length, kcp.Send(maxAllowed.AsSpan()));
                Assert.AreEqual(-2, kcp.Send(tooManyExact.AsSpan()));
                Assert.AreEqual(-2, kcp.Send(tooManyPlusOne.AsSpan()));
            }

            using (var kcp = new SimpleSegManager.Kcp(303, new PacketCallback(_ => { })))
            {
                Assert.AreEqual(maxAllowed.Length, kcp.Send(BuildMultiSegmentSequence(maxAllowed, 4096)));
                Assert.AreEqual(-2, kcp.Send(BuildMultiSegmentSequence(tooManyExact, 4096)));
                Assert.AreEqual(-2, kcp.Send(BuildMultiSegmentSequence(tooManyPlusOne, 4096)));
            }
        }

        [TestMethod]
        public void TestParseDataFrgExceedsRcvWndFreesSegmentAndChecksOutOfOrder()
        {
            const uint conv = 304;
            var mgr = new CountingSegmentManager();
            using (var kcp = new SimpleSegManager.Kcp(conv, new PacketCallback(_ => { })))
            {
                kcp.SegmentManager = mgr;

                // Case A: p == null (in-order head insertion)
                var badHead = BuildPacket(conv, KcpConst.IKCP_CMD_PUSH, frg: 128, wnd: 128, ts: 0, sn: 0, una: 0, payload: new byte[] { 1 });
                Assert.ThrowsException<NotSupportedException>(() => kcp.Input(badHead));
                Assert.AreEqual(mgr.AllocCount, mgr.FreeCount, "Invalid segment must be freed before throwing.");

                var valid0 = BuildPacket(conv, KcpConst.IKCP_CMD_PUSH, frg: 0, wnd: 128, ts: 0, sn: 0, una: 0, payload: new byte[] { 10 });
                Assert.AreEqual(0, kcp.Input(valid0));
                var recv = new byte[1];
                Assert.AreEqual(1, kcp.Recv(recv));
                Assert.AreEqual((byte)10, recv[0]);
                Assert.AreEqual(mgr.AllocCount, mgr.FreeCount);
            }

            // Case B: p != null (out-of-order insertion into rcv_buf after sn=1)
            mgr = new CountingSegmentManager();
            using (var kcp = new SimpleSegManager.Kcp(conv + 1, new PacketCallback(_ => { })))
            {
                kcp.SegmentManager = mgr;

                var valid1 = BuildPacket(conv + 1, KcpConst.IKCP_CMD_PUSH, frg: 0, wnd: 128, ts: 0, sn: 1, una: 0, payload: new byte[] { 22 });
                Assert.AreEqual(0, kcp.Input(valid1));
                Assert.AreEqual(1, mgr.AllocCount - mgr.FreeCount);

                var badAfter1 = BuildPacket(conv + 1, KcpConst.IKCP_CMD_PUSH, frg: 128, wnd: 128, ts: 0, sn: 2, una: 0, payload: new byte[] { 99 });
                Assert.ThrowsException<NotSupportedException>(() => kcp.Input(badAfter1));
                Assert.AreEqual(1, mgr.AllocCount - mgr.FreeCount, "Only valid sn=1 should remain buffered.");

                var valid0 = BuildPacket(conv + 1, KcpConst.IKCP_CMD_PUSH, frg: 0, wnd: 128, ts: 0, sn: 0, una: 0, payload: new byte[] { 11 });
                Assert.AreEqual(0, kcp.Input(valid0));

                var recv = new byte[1];
                Assert.AreEqual(1, kcp.Recv(recv));
                Assert.AreEqual((byte)11, recv[0]);
                Assert.AreEqual(1, kcp.Recv(recv));
                Assert.AreEqual((byte)22, recv[0]);
                Assert.AreEqual(mgr.AllocCount, mgr.FreeCount);
            }
        }

        [TestMethod]
        public void TestPoolSegManagerBigEndianRoundTrip()
        {
            const uint conv = 0x01020304u;
            try
            {
                KcpConst.IsLittleEndian = false;

                // Pool <-> Pool
                AssertBigEndianPoolPair(conv);

                // Pool <-> Simple cross-manager interoperability
                var wire1To2 = new System.Collections.Generic.Queue<byte[]>();
                var wire2To1 = new System.Collections.Generic.Queue<byte[]>();
                bool checkedHeader = false;

                using (var poolKcp = new PoolSegManager.Kcp(conv, new PacketCallback(pkt =>
                {
                    if (!checkedHeader)
                    {
                        checkedHeader = true;
                        Assert.AreEqual(conv, BinaryPrimitives.ReadUInt32BigEndian(pkt.AsSpan(0, 4)));
                    }

                    wire1To2.Enqueue(pkt);
                })))
                using (var simpleKcp = new SimpleSegManager.Kcp(conv, new PacketCallback(wire2To1.Enqueue)))
                {
                    poolKcp.NoDelay(1, 10, 2, 1);
                    simpleKcp.NoDelay(1, 10, 2, 1);
                    poolKcp.WndSize(128, 128);
                    simpleKcp.WndSize(128, 128);

                    var expected = MakePattern(3500, 11);
                    Assert.AreEqual(expected.Length, poolKcp.Send(expected));

                    var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    byte[] received = null;
                    for (int i = 0; i < 100; i++)
                    {
                        poolKcp.Update(now);
                        while (wire1To2.Count > 0) simpleKcp.Input(wire1To2.Dequeue());
                        simpleKcp.Update(now);
                        while (wire2To1.Count > 0) poolKcp.Input(wire2To1.Dequeue());

                        if (received == null && simpleKcp.PeekSize() >= 0)
                        {
                            received = new byte[simpleKcp.PeekSize()];
                            Assert.AreEqual(received.Length, simpleKcp.Recv(received));
                        }

                        if (received != null && poolKcp.WaitSnd == 0)
                        {
                            break;
                        }

                        now = now.AddMilliseconds(10);
                    }

                    Assert.IsTrue(checkedHeader);
                    Assert.IsNotNull(received);
                    CollectionAssert.AreEqual(expected, received);
                    Assert.AreEqual(0, poolKcp.WaitSnd);
                }
            }
            finally
            {
                KcpConst.IsLittleEndian = true;
            }
        }

        private static void AssertBigEndianPoolPair(uint conv)
        {
            var wire1To2 = new System.Collections.Generic.Queue<byte[]>();
            var wire2To1 = new System.Collections.Generic.Queue<byte[]>();
            bool checkedHeader = false;

            using (var kcp1 = new PoolSegManager.Kcp(conv, new PacketCallback(pkt =>
            {
                if (!checkedHeader)
                {
                    checkedHeader = true;
                    Assert.AreEqual(conv, BinaryPrimitives.ReadUInt32BigEndian(pkt.AsSpan(0, 4)));
                }

                wire1To2.Enqueue(pkt);
            })))
            using (var kcp2 = new PoolSegManager.Kcp(conv, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                var expected = MakePattern(3500, 5);
                Assert.AreEqual(expected.Length, kcp1.Send(expected));

                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                byte[] received = null;
                for (int i = 0; i < 100; i++)
                {
                    kcp1.Update(now);
                    while (wire1To2.Count > 0) kcp2.Input(wire1To2.Dequeue());
                    kcp2.Update(now);
                    while (wire2To1.Count > 0) kcp1.Input(wire2To1.Dequeue());

                    if (received == null && kcp2.PeekSize() >= 0)
                    {
                        received = new byte[kcp2.PeekSize()];
                        Assert.AreEqual(received.Length, kcp2.Recv(received));
                    }

                    if (received != null && kcp1.WaitSnd == 0)
                    {
                        break;
                    }

                    now = now.AddMilliseconds(10);
                }

                Assert.IsTrue(checkedHeader);
                Assert.IsNotNull(received);
                CollectionAssert.AreEqual(expected, received);
                Assert.AreEqual(0, kcp1.WaitSnd);
            }
        }

        [TestMethod]
        public void TestSegManagerFreeDefaultAndNullSafety()
        {
            UnSafeSegManager.Default.Free(default);
            var unsafeSeg = UnSafeSegManager.Default.Alloc(16);
            try
            {
                Assert.AreEqual(16, unsafeSeg.data.Length);
                unsafeSeg.data[0] = 0x5A;
                Assert.AreEqual((byte)0x5A, unsafeSeg.data[0]);
            }
            finally
            {
                UnSafeSegManager.Default.Free(unsafeSeg);
            }

            PoolSegManager.Default.Free(null);
            var poolSeg = PoolSegManager.Default.Alloc(16);
            try
            {
                Assert.AreEqual(16, poolSeg.data.Length);
                poolSeg.data[0] = 0xA5;
                Assert.AreEqual((byte)0xA5, poolSeg.data[0]);
            }
            finally
            {
                PoolSegManager.Default.Free(poolSeg);
            }

            // Dispose with non-empty snd_queue across all 3 segment managers.
            var payload = MakePattern(64, 3);
            using (var k1 = new SimpleSegManager.Kcp(310, new PacketCallback(_ => { })))
            using (var k2 = new PoolSegManager.Kcp(311, new PacketCallback(_ => { })))
            using (var k3 = new UnSafeSegManager.Kcp(312, new PacketCallback(_ => { })))
            {
                Assert.AreEqual(payload.Length, k1.Send(payload));
                Assert.AreEqual(payload.Length, k2.Send(payload));
                Assert.AreEqual(payload.Length, k3.Send(payload));
            }
        }
    }
}
