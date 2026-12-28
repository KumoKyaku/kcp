using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net.Sockets.Kcp;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace System.Net.Sockets.Kcp.Tests
{
    [TestClass]
    public class KcpCComparisonTests
    {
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
                if (sizeHint <= 0)
                {
                    sizeHint = 256;
                }

                int required = _index + sizeHint;
                if (required <= _buffer.Length)
                {
                    return;
                }

                int newSize = Math.Max(required, Math.Max(256, _buffer.Length * 2));
                var next = new byte[newSize];
                if (_index > 0)
                {
                    Array.Copy(_buffer, 0, next, 0, _index);
                }

                _buffer = next;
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
                    var packet = buffer.Memory.Span.Slice(0, avalidLength).ToArray();
                    _handler(packet);
                }
            }
        }

        private sealed class VirtualLatencyNetwork
        {
            private readonly Random _random;
            private readonly int _lossPercent;
            private readonly int _minOneWayMs;
            private readonly int _maxOneWayMs;
            private readonly List<(long deliverAt, byte[] packet)> _p1ToP2 = new List<(long, byte[])>();
            private readonly List<(long deliverAt, byte[] packet)> _p2ToP1 = new List<(long, byte[])>();

            public VirtualLatencyNetwork(int seed, int lossPercent, int minOneWayMs, int maxOneWayMs)
            {
                _random = new Random(seed);
                _lossPercent = lossPercent;
                _minOneWayMs = minOneWayMs;
                _maxOneWayMs = maxOneWayMs;
            }

            public void Send(int fromPeer, byte[] packet, long nowMs)
            {
                if (_random.Next(100) < _lossPercent)
                {
                    return;
                }

                int delay = _minOneWayMs + _random.Next(_maxOneWayMs - _minOneWayMs + 1);
                var target = fromPeer == 0 ? _p1ToP2 : _p2ToP1;
                target.Add((nowMs + delay, packet));
            }

            public List<byte[]> Poll(int toPeer, long nowMs)
            {
                var source = toPeer == 1 ? _p1ToP2 : _p2ToP1;
                var ready = new List<byte[]>();
                for (int i = source.Count - 1; i >= 0; i--)
                {
                    if (source[i].deliverAt <= nowMs)
                    {
                        ready.Add(source[i].packet);
                        source.RemoveAt(i);
                    }
                }

                return ready;
            }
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

        private static (byte cmd, byte frg, ushort wnd, uint ts, uint sn, uint una, uint len) DecodePacketHeader(byte[] packet)
        {
            uint conv = 0, ts = 0, sn = 0, una = 0, len = 0;
            ushort wnd = 0;
            byte cmd = 0, frg = 0;
            KcpCore<KcpSegment>.ReadHeader(
                packet.AsSpan(0, KcpConst.IKCP_OVERHEAD),
                ref conv, ref cmd, ref frg, ref wnd, ref ts, ref sn, ref una, ref len);
            return (cmd, frg, wnd, ts, sn, una, len);
        }

        private static double RunLatencyBenchmarkMode(int mode)
        {
            const uint conv = 0x11223344;
            const int totalPackets = 100;
            var net = new VirtualLatencyNetwork(seed: 42, lossPercent: 10, minOneWayMs: 30, maxOneWayMs: 62);
            long nowMs = 0;
            var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            using (var kcp1 = new SimpleSegManager.Kcp(conv, new PacketCallback(pkt => net.Send(0, pkt, nowMs))))
            using (var kcp2 = new SimpleSegManager.Kcp(conv, new PacketCallback(pkt => net.Send(1, pkt, nowMs))))
            {
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                if (mode == 0)
                {
                    kcp1.NoDelay(0, 10, 0, 0);
                    kcp2.NoDelay(0, 10, 0, 0);
                }
                else if (mode == 1)
                {
                    kcp1.NoDelay(0, 10, 0, 1);
                    kcp2.NoDelay(0, 10, 0, 1);
                }
                else
                {
                    kcp1.NoDelay(2, 10, 2, 1);
                    kcp2.NoDelay(2, 10, 2, 1);
                    kcp1.fastresend = 1;
                }

                uint nextSendIndex = 0;
                uint nextExpectedSn = 0;
                long slap = 20;
                long sumRtt = 0;
                var sendBuf = new byte[8];
                var recvBuf = new byte[64];

                for (nowMs = 0; nowMs < 120_000 && nextExpectedSn < totalPackets; nowMs++)
                {
                    var now = baseTime.AddMilliseconds(nowMs);
                    kcp1.Update(now);
                    kcp2.Update(now);

                    while (nowMs >= slap && nextSendIndex < totalPackets)
                    {
                        slap += 20;
                        BinaryPrimitives.WriteUInt32LittleEndian(sendBuf.AsSpan(0, 4), nextSendIndex++);
                        BinaryPrimitives.WriteUInt32LittleEndian(sendBuf.AsSpan(4, 4), (uint)nowMs);
                        Assert.AreEqual(8, kcp1.Send(sendBuf));
                    }

                    foreach (var pkt in net.Poll(1, nowMs))
                    {
                        kcp2.Input(pkt);
                    }

                    foreach (var pkt in net.Poll(0, nowMs))
                    {
                        kcp1.Input(pkt);
                    }

                    while (kcp2.PeekSize() >= 0)
                    {
                        int n = kcp2.Recv(recvBuf);
                        Assert.AreEqual(8, n);
                        Assert.AreEqual(8, kcp2.Send(recvBuf.AsSpan(0, n)));
                    }

                    while (kcp1.PeekSize() >= 0)
                    {
                        int n = kcp1.Recv(recvBuf);
                        Assert.AreEqual(8, n);
                        uint sn = BinaryPrimitives.ReadUInt32LittleEndian(recvBuf.AsSpan(0, 4));
                        uint ts = BinaryPrimitives.ReadUInt32LittleEndian(recvBuf.AsSpan(4, 4));
                        Assert.AreEqual(nextExpectedSn, sn, $"Mode {mode} received out-of-order sn");
                        nextExpectedSn++;
                        sumRtt += nowMs - ts;
                    }
                }

                Assert.AreEqual((uint)totalPackets, nextExpectedSn, $"Mode {mode} did not complete all packets");
                return (double)sumRtt / totalPackets;
            }
        }

        private static void FillRemoteReceiveWindow(
            SimpleSegManager.Kcp kcp1,
            SimpleSegManager.Kcp kcp2,
            Queue<byte[]> wire1To2,
            Queue<byte[]> wire2To1,
            ref DateTimeOffset now)
        {
            for (int i = 0; i < KcpConst.IKCP_WND_RCV; i++)
            {
                Assert.AreEqual(1, kcp1.Send(new[] { (byte)i }));
            }

            for (int i = 0; i < 300; i++)
            {
                kcp1.Update(now);
                while (wire1To2.Count > 0)
                {
                    kcp2.Input(wire1To2.Dequeue());
                }

                kcp2.Update(now);
                while (wire2To1.Count > 0)
                {
                    kcp1.Input(wire2To1.Dequeue());
                }

                if (kcp1.WaitSnd == 0 && wire1To2.Count == 0 && wire2To1.Count == 0)
                {
                    break;
                }

                now = now.AddMilliseconds(10);
            }

            Assert.AreEqual(0, kcp1.WaitSnd);
        }

        [TestMethod]
        public void TestLatencySimulatorThreeModes_CBenchmarkPort()
        {
            double defaultAvgRtt = RunLatencyBenchmarkMode(0);
            double normalAvgRtt = RunLatencyBenchmarkMode(1);
            double fastAvgRtt = RunLatencyBenchmarkMode(2);

            Assert.IsTrue(normalAvgRtt > 0);
            Assert.IsTrue(fastAvgRtt < defaultAvgRtt,
                $"Expected fast mode avg RTT ({fastAvgRtt:F1}ms) < default mode avg RTT ({defaultAvgRtt:F1}ms).");
        }

        [TestMethod]
        public void TestZeroRemoteWindowProbeBackoffAndRecovery()
        {
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();

            using (var kcp1 = new SimpleSegManager.Kcp(200, new PacketCallback(wire1To2.Enqueue)))
            using (var kcp2 = new SimpleSegManager.Kcp(200, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.WndSize(256, 128);
                kcp2.WndSize(128, 128);
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);

                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                FillRemoteReceiveWindow(kcp1, kcp2, wire1To2, wire2To1, ref now);

                // Queue one more message while remote window is zero.
                var pendingPayload = Encoding.UTF8.GetBytes("after-window-full");
                Assert.AreEqual(pendingPayload.Length, kcp1.Send(pendingPayload));

                // Advance past kcp1's next ts_flush so Update runs Flush(), arming probe_wait = 7000ms.
                now = now.AddMilliseconds(10);
                kcp1.Update(now);
                Assert.AreEqual(0, wire1To2.Count);

                kcp1.Update(now.AddMilliseconds(6900));
                Assert.AreEqual(0, wire1To2.Count);

                // At +7000ms, 1st WASK is emitted.
                kcp1.Update(now.AddMilliseconds(7000));
                Assert.AreEqual(1, wire1To2.Count);
                var wask1 = wire1To2.Dequeue();
                var header1 = DecodePacketHeader(wask1);
                Assert.AreEqual((byte)KcpConst.IKCP_CMD_WASK, header1.cmd);

                // Drop 1st WASK and verify 1.5x backoff (7000 + 3500 = 10500ms).
                kcp1.Update(now.AddMilliseconds(7000 + 10400));
                Assert.AreEqual(0, wire1To2.Count);

                kcp1.Update(now.AddMilliseconds(7000 + 10500));
                Assert.AreEqual(1, wire1To2.Count);
                var wask2 = wire1To2.Dequeue();
                var header2 = DecodePacketHeader(wask2);
                Assert.AreEqual((byte)KcpConst.IKCP_CMD_WASK, header2.cmd);

                // Feed 2nd WASK while kcp2 is still full -> kcp2 answers WINS with wnd == 0.
                Assert.AreEqual(0, kcp2.Input(wask2));
                wire2To1.Clear();
                kcp2.Update(now.AddMilliseconds(17500));
                Assert.AreEqual(1, wire2To1.Count);
                var winsZero = DecodePacketHeader(wire2To1.Dequeue());
                Assert.AreEqual((byte)KcpConst.IKCP_CMD_WINS, winsZero.cmd);
                Assert.AreEqual((ushort)0, winsZero.wnd);

                // Drain all 128 queued messages on kcp2 -> triggers IKCP_ASK_TELL and WINS(128).
                var single = new byte[1];
                for (int i = 0; i < KcpConst.IKCP_WND_RCV; i++)
                {
                    Assert.AreEqual(1, kcp2.Recv(single));
                    Assert.AreEqual((byte)i, single[0]);
                }

                wire2To1.Clear();
                kcp2.Update(now.AddMilliseconds(17510));
                Assert.AreEqual(1, wire2To1.Count);
                var winsOpenPacket = wire2To1.Dequeue();
                var winsOpen = DecodePacketHeader(winsOpenPacket);
                Assert.AreEqual((byte)KcpConst.IKCP_CMD_WINS, winsOpen.cmd);
                Assert.AreEqual((ushort)KcpConst.IKCP_WND_RCV, winsOpen.wnd);

                // Feed WINS(128) to kcp1 -> pending message is flushed immediately.
                Assert.AreEqual(0, kcp1.Input(winsOpenPacket));
                wire1To2.Clear();
                kcp1.Update(now.AddMilliseconds(17510));
                Assert.AreEqual(1, wire1To2.Count);

                Assert.AreEqual(0, kcp2.Input(wire1To2.Dequeue()));
                var recvBuf = new byte[kcp2.PeekSize()];
                Assert.AreEqual(pendingPayload.Length, kcp2.Recv(recvBuf));
                CollectionAssert.AreEqual(pendingPayload, recvBuf);
            }
        }

        [TestMethod]
        public void TestTryRecvFastWindowRecoverSendsWins()
        {
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();

            using (var kcp1 = new SimpleSegManager.Kcp(201, new PacketCallback(wire1To2.Enqueue)))
            using (var kcp2 = new SimpleSegManager.Kcp(201, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.WndSize(256, 128);
                kcp2.WndSize(128, 128);
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);

                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                FillRemoteReceiveWindow(kcp1, kcp2, wire1To2, wire2To1, ref now);

                wire2To1.Clear();
                var (owner, len) = kcp2.TryRecv();
                Assert.IsNotNull(owner);
                using (owner)
                {
                    Assert.AreEqual(1, len);
                }

                kcp2.Update(now.AddMilliseconds(10));
                Assert.AreEqual(1, wire2To1.Count);
                var header = DecodePacketHeader(wire2To1.Dequeue());
                Assert.AreEqual((byte)KcpConst.IKCP_CMD_WINS, header.cmd);
                Assert.IsTrue(header.wnd > 0);
            }
        }

        [TestMethod]
        public void TestFastRetransmitAndFastLimitCap()
        {
            var initial = new List<byte[]>();
            var retransmitted = new List<byte[]>();
            var acks = new Queue<byte[]>();
            bool captureInitial = true;

            using (var kcp1 = new SimpleSegManager.Kcp(203, new PacketCallback(pkt =>
            {
                if (captureInitial) initial.Add(pkt);
                else retransmitted.Add(pkt);
            })))
            using (var kcp2 = new SimpleSegManager.Kcp(203, new PacketCallback(acks.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.fastlimit = 1;
                kcp1.WndSize(32, 128);
                kcp2.WndSize(32, 128);
                kcp1.SetMtu(100);
                kcp2.SetMtu(100);

                var payloads = new List<byte[]>();
                for (int i = 0; i < 5; i++)
                {
                    var p = MakePattern(60, (byte)(i + 20));
                    payloads.Add(p);
                    Assert.AreEqual(p.Length, kcp1.Send(p));
                }

                var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                kcp1.Update(t0);
                Assert.AreEqual(5, initial.Count);
                captureInitial = false;

                // Deliver sn=1 then sn=2 on separate 10ms flush intervals -> fastack reaches 2.
                Assert.AreEqual(0, kcp2.Input(initial[1]));
                kcp2.Update(t0.AddMilliseconds(2));
                Assert.AreEqual(0, kcp1.Input(acks.Dequeue()));

                Assert.AreEqual(0, kcp2.Input(initial[2]));
                kcp2.Update(t0.AddMilliseconds(12));
                Assert.AreEqual(0, kcp1.Input(acks.Dequeue()));

                // Fast retransmit sn=0 (xmit: 1 -> 2, resendts: 20 + 200 = 220), dropped.
                kcp1.Update(t0.AddMilliseconds(20));
                Assert.AreEqual(1, retransmitted.Count);
                Assert.AreEqual((uint)0, DecodePacketHeader(retransmitted[0]).sn);
                retransmitted.Clear();

                // Deliver sn=3 then sn=4 separately -> fastack reaches 2 again, but fastlimit == 1 blocks 2nd fast retransmit.
                Assert.AreEqual(0, kcp2.Input(initial[3]));
                kcp2.Update(t0.AddMilliseconds(22));
                Assert.AreEqual(0, kcp1.Input(acks.Dequeue()));

                Assert.AreEqual(0, kcp2.Input(initial[4]));
                kcp2.Update(t0.AddMilliseconds(32));
                Assert.AreEqual(0, kcp1.Input(acks.Dequeue()));

                kcp1.Update(t0.AddMilliseconds(40));
                Assert.AreEqual(0, retransmitted.Count, "fastlimit=1 should suppress a second fast retransmission.");

                // Past RTO (20 + 200 = 220ms), RTO retransmission sends sn=0.
                kcp1.Update(t0.AddMilliseconds(230));
                Assert.AreEqual(1, retransmitted.Count);
                Assert.AreEqual((uint)0, DecodePacketHeader(retransmitted[0]).sn);
                Assert.AreEqual(0, kcp2.Input(retransmitted[0]));

                for (int i = 0; i < 5; i++)
                {
                    var buf = new byte[kcp2.PeekSize()];
                    Assert.AreEqual(payloads[i].Length, kcp2.Recv(buf));
                    CollectionAssert.AreEqual(payloads[i], buf);
                }
            }
        }

        [TestMethod]
        public void TestRtoBackoffStrategies_NoDelay0_1_2()
        {
            AssertRtoSchedule(nodelay: 0, maxMs: 1600, new[] { 0, 230, 630, 1430 });
            AssertRtoSchedule(nodelay: 1, maxMs: 1600, new[] { 0, 200, 500, 950 });
            AssertRtoSchedule(nodelay: 2, maxMs: 1600, new[] { 0, 200, 500, 900, 1400 });
        }

        private static void AssertRtoSchedule(int nodelay, int maxMs, int[] expectedTimes)
        {
            var sentAt = new List<int>();
            int currentMs = 0;

            using (var kcp = new SimpleSegManager.Kcp((uint)(210 + nodelay), new PacketCallback(_ => sentAt.Add(currentMs))))
            {
                kcp.NoDelay(nodelay, 10, 0, 1);
                Assert.AreEqual(32, kcp.Send(new byte[32]));

                var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                for (currentMs = 0; currentMs <= maxMs; currentMs += 10)
                {
                    kcp.Update(t0.AddMilliseconds(currentMs));
                }
            }

            CollectionAssert.AreEqual(expectedTimes, sentAt.ToArray(), $"Unexpected RTO schedule for nodelay={nodelay}");
        }

        [TestMethod]
        public void TestMtuCoalescingAndAckBatchSplitting()
        {
            var wire1To2 = new List<byte[]>();
            var wire2To1 = new List<byte[]>();

            // 1) Coalescing five 100-byte messages into a single 620-byte packet.
            using (var kcp1 = new SimpleSegManager.Kcp(220, new PacketCallback(wire1To2.Add)))
            using (var kcp2 = new SimpleSegManager.Kcp(220, new PacketCallback(wire2To1.Add)))
            {
                kcp1.WndSize(32, 128);
                kcp2.WndSize(32, 128);
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);

                var expected = new List<byte[]>();
                for (int i = 0; i < 5; i++)
                {
                    var p = MakePattern(100, (byte)(i + 1));
                    expected.Add(p);
                    Assert.AreEqual(100, kcp1.Send(p));
                }

                kcp1.Update(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
                Assert.AreEqual(1, wire1To2.Count);
                Assert.AreEqual(5 * (KcpConst.IKCP_OVERHEAD + 100), wire1To2[0].Length);

                Assert.AreEqual(0, kcp2.Input(wire1To2[0]));
                for (int i = 0; i < 5; i++)
                {
                    var buf = new byte[kcp2.PeekSize()];
                    Assert.AreEqual(100, kcp2.Recv(buf));
                    CollectionAssert.AreEqual(expected[i], buf);
                }
            }

            // 2) ACK batch splitting: 70 * 24 = 1680 > 1400 -> 2 packets (1392 + 288).
            wire1To2.Clear();
            wire2To1.Clear();
            using (var kcp1 = new SimpleSegManager.Kcp(221, new PacketCallback(wire1To2.Add)))
            using (var kcp2 = new SimpleSegManager.Kcp(221, new PacketCallback(wire2To1.Add)))
            {
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);

                for (int i = 0; i < 70; i++)
                {
                    Assert.AreEqual(10, kcp1.Send(MakePattern(10, (byte)i)));
                }

                var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                kcp1.Update(t0);
                foreach (var pkt in wire1To2)
                {
                    Assert.AreEqual(0, kcp2.Input(pkt));
                }

                kcp2.Update(t0);
                Assert.AreEqual(2, wire2To1.Count);
                Assert.AreEqual(58 * KcpConst.IKCP_OVERHEAD, wire2To1[0].Length);
                Assert.AreEqual(12 * KcpConst.IKCP_OVERHEAD, wire2To1[1].Length);

                foreach (var ackPkt in wire2To1)
                {
                    Assert.AreEqual(0, kcp1.Input(ackPkt));
                }

                Assert.AreEqual(0, kcp1.WaitSnd);
            }
        }

        [TestMethod]
        public void TestTimestampWraparoundAndLargeClockJump()
        {
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();
            bool droppedFirst = false;

            using (var kcp1 = new SimpleSegManager.Kcp(230, new PacketCallback(pkt =>
            {
                if (!droppedFirst)
                {
                    droppedFirst = true;
                    return;
                }

                wire1To2.Enqueue(pkt);
            })))
            using (var kcp2 = new SimpleSegManager.Kcp(230, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                var now = DateTimeOffset.FromUnixTimeMilliseconds(0xFFFFFF00L);
                Assert.AreEqual(0xFFFFFF00u, now.ConvertTime());

                var wrapPayload = MakePattern(4000, 33);
                Assert.AreEqual(wrapPayload.Length, kcp1.Send(wrapPayload));

                byte[] received = null;
                for (int i = 0; i < 200; i++)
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

                Assert.IsNotNull(received);
                CollectionAssert.AreEqual(wrapPayload, received);
                Assert.AreEqual(0, kcp1.WaitSnd);

                // Forward jump +60s and backward jump -30s (|slap| >= 10s resync path).
                long[] jumps = { 60_000, -30_000 };
                for (int j = 0; j < jumps.Length; j++)
                {
                    now = now.AddMilliseconds(jumps[j]);
                    var msg = Encoding.UTF8.GetBytes($"after-jump-{j}");
                    Assert.AreEqual(msg.Length, kcp1.Send(msg));

                    byte[] jumpReceived = null;
                    for (int i = 0; i < 50; i++)
                    {
                        kcp1.Update(now);
                        while (wire1To2.Count > 0) kcp2.Input(wire1To2.Dequeue());
                        kcp2.Update(now);
                        while (wire2To1.Count > 0) kcp1.Input(wire2To1.Dequeue());

                        if (jumpReceived == null && kcp2.PeekSize() >= 0)
                        {
                            jumpReceived = new byte[kcp2.PeekSize()];
                            Assert.AreEqual(jumpReceived.Length, kcp2.Recv(jumpReceived));
                        }

                        if (jumpReceived != null && kcp1.WaitSnd == 0)
                        {
                            break;
                        }

                        now = now.AddMilliseconds(10);
                    }

                    Assert.IsNotNull(jumpReceived);
                    CollectionAssert.AreEqual(msg, jumpReceived);
                    Assert.AreEqual(0, kcp1.WaitSnd);
                }
            }
        }

        [TestMethod]
        public void TestCongestionControlSlowStartVsNoCwnd()
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            // nocwnd = 0: initial cwnd is 0 -> first Update sends 0 packets, second sends 1, then grows via slow start.
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();
            using (var kcp1 = new SimpleSegManager.Kcp(240, new PacketCallback(wire1To2.Enqueue)))
            using (var kcp2 = new SimpleSegManager.Kcp(240, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.WndSize(64, 64);
                kcp2.WndSize(64, 64);
                kcp1.SetMtu(200);
                kcp2.SetMtu(200);
                kcp1.NoDelay(1, 10, 0, 0);
                kcp2.NoDelay(1, 10, 0, 0);

                for (int i = 0; i < 10; i++)
                {
                    Assert.AreEqual(100, kcp1.Send(MakePattern(100, (byte)i)));
                }

                kcp1.Update(t0);
                Assert.AreEqual(0, wire1To2.Count, "With nocwnd=0 and initial cwnd=0, first Update should emit 0 segments.");

                kcp1.Update(t0.AddMilliseconds(10));
                Assert.AreEqual(1, wire1To2.Count, "Second Update with cwnd=1 should emit exactly 1 segment.");

                var received = new List<byte[]>();
                var now = t0.AddMilliseconds(10);
                for (int i = 0; i < 100 && received.Count < 10; i++)
                {
                    while (wire1To2.Count > 0) kcp2.Input(wire1To2.Dequeue());
                    kcp2.Update(now);
                    while (wire2To1.Count > 0) kcp1.Input(wire2To1.Dequeue());
                    while (kcp2.PeekSize() >= 0)
                    {
                        var buf = new byte[kcp2.PeekSize()];
                        Assert.AreEqual(100, kcp2.Recv(buf));
                        received.Add(buf);
                    }

                    now = now.AddMilliseconds(10);
                    kcp1.Update(now);
                }

                Assert.AreEqual(10, received.Count);
            }

            // nocwnd = 1: first Update immediately emits all 10 segments.
            wire1To2.Clear();
            using (var kcp1 = new SimpleSegManager.Kcp(241, new PacketCallback(wire1To2.Enqueue)))
            {
                kcp1.WndSize(64, 64);
                kcp1.SetMtu(200);
                kcp1.NoDelay(1, 10, 0, 1);

                for (int i = 0; i < 10; i++)
                {
                    Assert.AreEqual(100, kcp1.Send(MakePattern(100, (byte)i)));
                }

                kcp1.Update(t0);
                Assert.AreEqual(10, wire1To2.Count, "With nocwnd=1, first Update should emit all 10 segments immediately.");
            }
        }

        [TestMethod]
        public async Task TestBigEndianWireFormatAndFakeKcpIO()
        {
            // Big-endian protocol wire check for SimpleSegManager and UnSafeSegManager.
            try
            {
                KcpConst.IsLittleEndian = false;
                AssertBigEndianRoundTrip((conv, cb) => new SimpleSegManager.Kcp(conv, cb), 0x01020304u);
                AssertBigEndianRoundTrip((conv, cb) => new UnSafeSegManager.Kcp(conv, cb), 0x0A0B0C0Du);
            }
            finally
            {
                KcpConst.IsLittleEndian = true;
            }

            // FakeKcpIO smoke test across Span, Sequence, IBufferWriter, and ArraySegment overloads.
            var fake = new FakeKcpIO();
            var p1 = MakePattern(50, 3);
            var p2 = MakePattern(70, 9);

            var seq = new ChunkSegment(new ReadOnlyMemory<byte>(p2, 0, 30));
            var tail = seq.Append(new ReadOnlyMemory<byte>(p2, 30, 40));
            var roSeq = new ReadOnlySequence<byte>(seq, 0, tail, tail.Memory.Length);

            Assert.AreEqual(0, fake.Send(p1.AsSpan()));
            Assert.AreEqual(0, fake.Send(roSeq));

            var out1 = new SimpleBufferWriter();
            var out2 = new SimpleBufferWriter();
            await fake.OutputAsync(out1);
            await fake.OutputAsync(out2);
            CollectionAssert.AreEqual(p1, out1.ToArray());
            CollectionAssert.AreEqual(p2, out2.ToArray());

            var inBytes1 = out1.ToArray();
            var inBytes2 = out2.ToArray();
            var inSeg = new ChunkSegment(new ReadOnlyMemory<byte>(inBytes2, 0, 25));
            var inTail = inSeg.Append(new ReadOnlyMemory<byte>(inBytes2, 25, inBytes2.Length - 25));
            Assert.AreEqual(0, fake.Input(inBytes1.AsSpan()));
            Assert.AreEqual(0, fake.Input(new ReadOnlySequence<byte>(inSeg, 0, inTail, inTail.Memory.Length)));

            var recvWriter = new SimpleBufferWriter();
            await fake.RecvAsync(recvWriter);
            CollectionAssert.AreEqual(p1, recvWriter.ToArray());

            var recvArr = new byte[p2.Length];
            int n = await fake.RecvAsync(new ArraySegment<byte>(recvArr));
            Assert.AreEqual(p2.Length, n);
            CollectionAssert.AreEqual(p2, recvArr);
        }

        private static void AssertBigEndianRoundTrip(Func<uint, IKcpCallback, Kcp<KcpSegment>> factory, uint conv)
        {
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();
            bool checkedHeader = false;

            using (var kcp1 = factory(conv, new PacketCallback(pkt =>
            {
                if (!checkedHeader)
                {
                    checkedHeader = true;
                    Assert.AreEqual(conv, BinaryPrimitives.ReadUInt32BigEndian(pkt.AsSpan(0, 4)));
                }

                wire1To2.Enqueue(pkt);
            })))
            using (var kcp2 = factory(conv, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                var expected = MakePattern(3500, 17);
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
    }
}
