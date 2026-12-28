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

        private sealed class SimpleBufferWriter : IBufferWriter<byte>
        {
            private byte[] _buffer = Array.Empty<byte>();
            private int _index;

            public byte[] ToArray()
            {
                var result = new byte[_index];
                Array.Copy(_buffer, 0, result, 0, _index);
                return result;
            }

            public void Advance(int count)
            {
                if (count < 0 || _index + count > _buffer.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(count));
                }

                _index += count;
            }

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                EnsureCapacity(sizeHint);
                return _buffer.AsMemory(_index);
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                EnsureCapacity(sizeHint);
                return _buffer.AsSpan(_index);
            }

            private void EnsureCapacity(int sizeHint)
            {
                if (sizeHint <= 0) sizeHint = 256;
                int required = _index + sizeHint;
                if (required <= _buffer.Length) return;
                var next = new byte[Math.Max(required, Math.Max(256, _buffer.Length * 2))];
                if (_index > 0) Array.Copy(_buffer, 0, next, 0, _index);
                _buffer = next;
            }
        }

        private static async System.Threading.Tasks.Task WithTimeout(System.Threading.Tasks.Task task, string label)
        {
            var done = await System.Threading.Tasks.Task.WhenAny(task, System.Threading.Tasks.Task.Delay(5000));
            if (done != task)
            {
                Assert.Fail($"Timed out waiting for {label}.");
            }

            await task;
        }

        private static async System.Threading.Tasks.Task<T> WithTimeout<T>(System.Threading.Tasks.Task<T> task, string label)
        {
            var done = await System.Threading.Tasks.Task.WhenAny(task, System.Threading.Tasks.Task.Delay(5000));
            if (done != task)
            {
                Assert.Fail($"Timed out waiting for {label}.");
            }

            return await task;
        }

        private static async System.Threading.Tasks.Task RunZeroLengthKcpIOTest<TSeg>(KcpIO<TSeg> io1, KcpIO<TSeg> io2)
            where TSeg : IKcpSegment
        {
            using (io1)
            using (io2)
            {
                io1.NoDelay(1, 10, 2, 1);
                io2.NoDelay(1, 10, 2, 1);
                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                var afterZero = System.Text.Encoding.UTF8.GetBytes("after-zero");
                Assert.AreEqual(0, io1.Send(ReadOnlySpan<byte>.Empty));
                Assert.AreEqual(afterZero.Length, io1.Send(afterZero));
                io1.Update(now);

                var outWriter = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(outWriter).AsTask(), "OutputAsync zero+data");
                Assert.AreEqual(0, io2.Input(outWriter.ToArray()));

                var emptyArr = new byte[8];
                int n0 = await WithTimeout(io2.RecvAsync(new ArraySegment<byte>(emptyArr)).AsTask(), "RecvAsync(ArraySegment) empty");
                Assert.AreEqual(0, n0);

                var w1 = new SimpleBufferWriter();
                await WithTimeout(io2.RecvAsync(w1).AsTask(), "RecvAsync(IBufferWriter) after-zero");
                CollectionAssert.AreEqual(afterZero, w1.ToArray());

                // Reverse order: IBufferWriter receives 0-byte, then ArraySegment receives non-empty.
                var afterZero2 = System.Text.Encoding.UTF8.GetBytes("after-zero-2");
                Assert.AreEqual(0, io1.Send(ReadOnlySpan<byte>.Empty));
                Assert.AreEqual(afterZero2.Length, io1.Send(afterZero2));
                io1.Update(now.AddMilliseconds(20));

                var outWriter2 = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(outWriter2).AsTask(), "OutputAsync zero+data 2");
                Assert.AreEqual(0, io2.Input(outWriter2.ToArray()));

                var wEmpty = new SimpleBufferWriter();
                await WithTimeout(io2.RecvAsync(wEmpty).AsTask(), "RecvAsync(IBufferWriter) empty");
                Assert.AreEqual(0, wEmpty.ToArray().Length);

                var arr2 = new byte[afterZero2.Length];
                int n2 = await WithTimeout(io2.RecvAsync(new ArraySegment<byte>(arr2)).AsTask(), "RecvAsync(ArraySegment) after-zero-2");
                Assert.AreEqual(afterZero2.Length, n2);
                CollectionAssert.AreEqual(afterZero2, arr2);
            }
        }

        [TestMethod]
        public async System.Threading.Tasks.Task TestKcpIOZeroLengthMessageDoesNotDropOrStall()
        {
            await RunZeroLengthKcpIOTest(new SimpleSegManager.KcpIO(320), new SimpleSegManager.KcpIO(320));
            await RunZeroLengthKcpIOTest(new PoolSegManager.KcpIO(321), new PoolSegManager.KcpIO(321));
        }

        [TestMethod]
        public async System.Threading.Tasks.Task TestKcpIOBurstExceedingRcvWndDrainsRcvBuf()
        {
            const int totalMessages = 150;
            using (var io1 = new SimpleSegManager.KcpIO(322))
            using (var io2 = new SimpleSegManager.KcpIO(322))
            {
                io1.WndSize(256, 128);
                io2.WndSize(128, 128);
                io1.NoDelay(1, 10, 2, 1);
                io2.NoDelay(1, 10, 2, 1);
                io1.SetMtu(100);
                io2.SetMtu(100);

                var expected = new System.Collections.Generic.List<byte[]>();
                for (int i = 0; i < totalMessages; i++)
                {
                    var p = new byte[40];
                    BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(0, 4), i);
                    for (int b = 4; b < p.Length; b++) p[b] = (byte)((i + b) % 256);
                    expected.Add(p);
                    Assert.AreEqual(p.Length, io1.Send(p));
                }

                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                io1.Update(now);

                // Collect initial burst packets; hold back packet 0 so 1..127 sit in rcv_buf.
                var packets = new System.Collections.Generic.List<byte[]>();
                for (int i = 0; i < 128; i++)
                {
                    var outW = new SimpleBufferWriter();
                    await WithTimeout(io1.OutputAsync(outW).AsTask(), $"OutputAsync burst {i}");
                    packets.Add(outW.ToArray());
                }

                for (int i = 1; i < packets.Count; i++)
                {
                    Assert.AreEqual(0, io2.Input(packets[i]));
                }

                // Release packet 0 -> triggers draining 0..127 through rcv_queue and rcv_buf.
                Assert.AreEqual(0, io2.Input(packets[0]));

                for (int i = 0; i < 128; i++)
                {
                    var w = new SimpleBufferWriter();
                    await WithTimeout(io2.RecvAsync(w).AsTask(), $"RecvAsync burst {i}");
                    CollectionAssert.AreEqual(expected[i], w.ToArray());
                }

                // Flush ACKs for 0..127 (MTU=100 holds 4 ACKs of 24 bytes per packet -> 32 ACK packets).
                io2.Update(now);
                const int ackPackets = 128 / 4;
                for (int i = 0; i < ackPackets; i++)
                {
                    var ackOut = new SimpleBufferWriter();
                    await WithTimeout(io2.OutputAsync(ackOut).AsTask(), $"io2 ACK {i}");
                    Assert.AreEqual(0, io1.Input(ackOut.ToArray()));
                }

                // Remaining 22 messages (128..149) should now flush cleanly from io1 to io2.
                now = now.AddMilliseconds(10);
                io1.Update(now);
                for (int i = 128; i < totalMessages; i++)
                {
                    var remOut = new SimpleBufferWriter();
                    await WithTimeout(io1.OutputAsync(remOut).AsTask(), $"OutputAsync rem {i}");
                    Assert.AreEqual(0, io2.Input(remOut.ToArray()));
                }

                for (int i = 128; i < totalMessages; i++)
                {
                    var w = new SimpleBufferWriter();
                    await WithTimeout(io2.RecvAsync(w).AsTask(), $"RecvAsync rem {i}");
                    CollectionAssert.AreEqual(expected[i], w.ToArray());
                }
            }
        }

        [TestMethod]
        public async System.Threading.Tasks.Task TestKcpIORecvAsyncArraySegmentRespectsSliceBounds()
        {
            using (var io1 = new SimpleSegManager.KcpIO(323))
            using (var io2 = new SimpleSegManager.KcpIO(323))
            {
                io1.NoDelay(1, 10, 2, 1);
                io2.NoDelay(1, 10, 2, 1);
                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                var payload1 = MakePattern(10, 7);
                Assert.AreEqual(payload1.Length, io1.Send(payload1));
                io1.Update(now);
                var out1 = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(out1).AsTask(), "OutputAsync slice 1");
                Assert.AreEqual(0, io2.Input(out1.ToArray()));

                var backing = new byte[32];
                for (int i = 0; i < backing.Length; i++) backing[i] = 0xAA;

                int read = await WithTimeout(
                    io2.RecvAsync(new ArraySegment<byte>(backing, 4, 10)).AsTask(),
                    "RecvAsync exact slice");
                Assert.AreEqual(10, read);
                for (int i = 0; i < 4; i++) Assert.AreEqual((byte)0xAA, backing[i]);
                for (int i = 0; i < 10; i++) Assert.AreEqual(payload1[i], backing[4 + i]);
                for (int i = 14; i < 32; i++) Assert.AreEqual((byte)0xAA, backing[i]);

                // Now pass an undersized slice (count=5 for a 10-byte payload): must throw and not overwrite past Count.
                var payload2 = MakePattern(10, 23);
                Assert.AreEqual(payload2.Length, io1.Send(payload2));
                io1.Update(now.AddMilliseconds(20));
                var out2 = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(out2).AsTask(), "OutputAsync slice 2");
                Assert.AreEqual(0, io2.Input(out2.ToArray()));

                for (int i = 0; i < backing.Length; i++) backing[i] = 0xAA;
                await Assert.ThrowsExceptionAsync<ArgumentException>(async () =>
                    await io2.RecvAsync(new ArraySegment<byte>(backing, 4, 5)).AsTask());
                for (int i = 9; i < 32; i++) Assert.AreEqual((byte)0xAA, backing[i]);

                // Subsequent valid message still arrives cleanly (pool array & segments were released in finally).
                var payload3 = MakePattern(8, 99);
                Assert.AreEqual(payload3.Length, io1.Send(payload3));
                io1.Update(now.AddMilliseconds(40));
                var out3 = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(out3).AsTask(), "OutputAsync slice 3");
                Assert.AreEqual(0, io2.Input(out3.ToArray()));

                var w3 = new SimpleBufferWriter();
                await WithTimeout(io2.RecvAsync(w3).AsTask(), "RecvAsync after error");
                CollectionAssert.AreEqual(payload3, w3.ToArray());
            }
        }

        [TestMethod]
        public void TestFlushSimultaneousFastRetransmitAndTimeoutUsesPriorCwnd()
        {
            var sent1 = new System.Collections.Generic.List<byte[]>();
            var acks2 = new System.Collections.Generic.Queue<byte[]>();

            using (var kcp1 = new InspectableKcp(330, new PacketCallback(sent1.Add)))
            using (var kcp2 = new SimpleSegManager.Kcp(330, new PacketCallback(acks2.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 0);
                kcp2.NoDelay(1, 10, 2, 0);
                kcp1.WndSize(64, 128);
                kcp2.WndSize(64, 128);
                kcp1.SetMtu(100);
                kcp2.SetMtu(100);

                var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                // Send sn=0 at t0 (resendts = t0 + 200ms). Open initial cwnd first because nocwnd=0 starts at cwnd=0.
                kcp1.SetCwnd(20);
                Assert.AreEqual(60, kcp1.Send(MakePattern(60, 1)));
                kcp1.Update(t0);
                Assert.AreEqual(1, sent1.Count); // sn=0 (dropped)

                // Open cwnd so sn=1,2,3 can all be sent at t0 + 100ms (resendts = t0 + 300ms).
                kcp1.SetCwnd(20);
                Assert.AreEqual(60, kcp1.Send(MakePattern(60, 2))); // sn=1 (dropped)
                Assert.AreEqual(60, kcp1.Send(MakePattern(60, 3))); // sn=2
                Assert.AreEqual(60, kcp1.Send(MakePattern(60, 4))); // sn=3
                kcp1.Update(t0.AddMilliseconds(100));
                Assert.AreEqual(4, sent1.Count);

                // Deliver sn=2 and sn=3 on separate flush intervals so sn=1 accumulates fastack == 2.
                Assert.AreEqual(0, kcp2.Input(sent1[2]));
                kcp2.Update(t0.AddMilliseconds(110));
                Assert.AreEqual(0, kcp1.Input(acks2.Dequeue()));

                Assert.AreEqual(0, kcp2.Input(sent1[3]));
                kcp2.Update(t0.AddMilliseconds(120));
                Assert.AreEqual(0, kcp1.Input(acks2.Dequeue()));

                // Force prior_cwnd = 20 right before the flush that triggers both timeout (sn=0) and fast retransmit (sn=1).
                kcp1.SetCwnd(20);
                sent1.Clear();
                kcp1.Update(t0.AddMilliseconds(210));

                Assert.AreEqual(2, sent1.Count, "Expected both sn=0 (RTO) and sn=1 (fast retransmit) in the same flush.");
                // With prior_cwnd=20, lost=1 must set ssthresh = prior_cwnd / 2 = 10 (not cwnd / 2 from change = 2).
                Assert.AreEqual(10u, kcp1.Ssthresh);
                Assert.AreEqual(1u, kcp1.Cwnd);
            }
        }

        [TestMethod]
        public void TestConcurrentProbeFlagUpdatesAreNotLost()
        {
            const uint conv = 331;
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            // 1) Deterministic simulation: IKCP_ASK_TELL arrives during Output of a WASK flush.
            var emittedCmds = new System.Collections.Generic.List<byte>();
            InspectableKcp kcpDet = null;
            bool injectedDuringOutput = false;

            kcpDet = new InspectableKcp(conv, new PacketCallback(pkt =>
            {
                uint c = 0, ts = 0, sn = 0, una = 0, len = 0;
                ushort wnd = 0;
                byte cmd = 0, frg = 0;
                KcpCore<KcpSegment>.ReadHeader(pkt.AsSpan(0, KcpConst.IKCP_OVERHEAD),
                    ref c, ref cmd, ref frg, ref wnd, ref ts, ref sn, ref una, ref len);
                emittedCmds.Add(cmd);

                if (cmd == KcpConst.IKCP_CMD_WASK && !injectedDuringOutput)
                {
                    injectedDuringOutput = true;
                    // Simulate another thread calling Input(WASK) mid-flush.
                    var waskPkt = BuildPacket(conv, KcpConst.IKCP_CMD_WASK, 0, 128, 0, 0, 0);
                    kcpDet.Input(waskPkt);
                }
            }));

            using (kcpDet)
            {
                kcpDet.NoDelay(1, 10, 2, 1);
                var wask = BuildPacket(conv, KcpConst.IKCP_CMD_WASK, 0, 128, 0, 0, 0);
                Assert.AreEqual(0, kcpDet.Input(wask));

                // First make kcpDet think remote window is 0 so it emits WASK alongside WINS, or emit WASK via Update.
                var zeroWndAck = BuildPacket(conv, KcpConst.IKCP_CMD_ACK, 0, wnd: 0, ts: 0, sn: 0, una: 0);
                Assert.AreEqual(0, kcpDet.Input(zeroWndAck));
                kcpDet.Update(t0); // arms probe_wait = 7000, flushes first WINS
                emittedCmds.Clear();

                kcpDet.Update(t0.AddMilliseconds(7000)); // emits WASK; callback injects another WASK mid-flush
                Assert.IsTrue(injectedDuringOutput);
                CollectionAssert.Contains(emittedCmds, (byte)KcpConst.IKCP_CMD_WASK);
                Assert.AreEqual((uint)KcpConst.IKCP_ASK_TELL, kcpDet.Probe, "Mid-flush IKCP_ASK_TELL must not be cleared by TakeProbeFlags.");

                emittedCmds.Clear();
                kcpDet.Update(t0.AddMilliseconds(7010));
                CollectionAssert.Contains(emittedCmds, (byte)KcpConst.IKCP_CMD_WINS);
                Assert.AreEqual(0u, kcpDet.Probe);
            }

            // 2) Multi-threaded stress check: concurrent Input(WASK) and Update().
            int winsCount = 0;
            using (var kcp = new InspectableKcp(conv + 1, new PacketCallback(pkt =>
            {
                uint c = 0, ts = 0, sn = 0, una = 0, len = 0;
                ushort wnd = 0;
                byte cmd = 0, frg = 0;
                KcpCore<KcpSegment>.ReadHeader(pkt.AsSpan(0, KcpConst.IKCP_OVERHEAD),
                    ref c, ref cmd, ref frg, ref wnd, ref ts, ref sn, ref una, ref len);
                if (cmd == KcpConst.IKCP_CMD_WINS)
                {
                    Interlocked.Increment(ref winsCount);
                }
            })))
            {
                kcp.NoDelay(1, 10, 2, 1);
                var wask = BuildPacket(conv + 1, KcpConst.IKCP_CMD_WASK, 0, 128, 0, 0, 0);
                var done = 0;

                var sender = System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 500; i++)
                    {
                        kcp.Input(wask);
                    }

                    Volatile.Write(ref done, 1);
                });

                var now = t0;
                while (Volatile.Read(ref done) == 0)
                {
                    kcp.Update(now);
                    now = now.AddMilliseconds(10);
                }

                sender.Wait();
                kcp.Update(now);
                Assert.AreEqual(0u, kcp.Probe);
                Assert.IsTrue(winsCount > 0);
            }
        }

        private sealed class CapturingOutputWriter : KcpOutputWriter
        {
            public System.Collections.Generic.List<(byte[] data, int len)> Outputs { get; }
                = new System.Collections.Generic.List<(byte[] data, int len)>();

            public override void Output(IMemoryOwner<byte> buffer, int avalidLength)
            {
                using (buffer)
                {
                    Outputs.Add((buffer.Memory.Span.Slice(0, avalidLength).ToArray(), avalidLength));
                }
            }
        }

        [TestMethod]
        public void TestKcpOutputWriterDynamicGrowthAndFlush()
        {
            var writer = new CapturingOutputWriter();

            // 单次请求超过 2048 字节时应直接分配足够容量并完整输出。
            var single = MakePattern(5000, 17);
            var span1 = writer.GetSpan(single.Length);
            Assert.IsTrue(span1.Length >= single.Length);
            single.AsSpan().CopyTo(span1);
            writer.Advance(single.Length);
            writer.Flush();

            Assert.AreEqual(1, writer.Outputs.Count);
            Assert.AreEqual(5000, writer.Outputs[0].len);
            CollectionAssert.AreEqual(single, writer.Outputs[0].data);
            Assert.AreEqual(0, writer.UnflushedBytes);
            Assert.IsNull(writer.MemoryOwner);

            // 分两次写入跨过 2048 字节边界时，扩容必须保留前一段已写数据。
            var part1 = MakePattern(1500, 3);
            var part2 = MakePattern(1500, 9);
            var mem1 = writer.GetMemory(part1.Length);
            part1.AsSpan().CopyTo(mem1.Span);
            writer.Advance(part1.Length);

            var span2 = writer.GetSpan(part2.Length);
            Assert.IsTrue(span2.Length >= part2.Length);
            part2.AsSpan().CopyTo(span2);
            writer.Advance(part2.Length);
            writer.Flush();

            Assert.AreEqual(2, writer.Outputs.Count);
            Assert.AreEqual(3000, writer.Outputs[1].len);
            var expectedCombined = new byte[3000];
            Array.Copy(part1, 0, expectedCombined, 0, 1500);
            Array.Copy(part2, 0, expectedCombined, 1500, 1500);
            CollectionAssert.AreEqual(expectedCombined, writer.Outputs[1].data);
            Assert.AreEqual(0, writer.UnflushedBytes);
            Assert.IsNull(writer.MemoryOwner);
        }
    }
}
