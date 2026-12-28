using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets.Kcp;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace System.Net.Sockets.Kcp.Tests
{
    [TestClass]
    public class KcpProtocolTests
    {
        private sealed class SimpleBufferWriter : IBufferWriter<byte>
        {
            private byte[] _buffer = Array.Empty<byte>();
            private int _index;

            public int WrittenCount => _index;

            public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _index);

            public byte[] ToArray()
            {
                var result = new byte[_index];
                Array.Copy(_buffer, 0, result, 0, _index);
                return result;
            }

            public void Clear()
            {
                _index = 0;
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

        private sealed class DeadlinkTrackingKcp : SimpleSegManager.Kcp
        {
            public int DeadlinkCount { get; private set; }

            public DeadlinkTrackingKcp(uint conv, IKcpCallback callback, uint deadLink)
                : base(conv, callback)
            {
                dead_link = deadLink;
            }

            protected override void OnDeadlink()
            {
                DeadlinkCount++;
            }
        }

        private static ReadOnlySequence<byte> BuildMultiSegmentSequence(byte[] data, params int[] chunkSizes)
        {
            int offset = 0;
            ChunkSegment first = null;
            ChunkSegment last = null;

            foreach (int size in chunkSizes)
            {
                int count = Math.Min(size, data.Length - offset);
                if (count <= 0)
                {
                    break;
                }

                var memory = new ReadOnlyMemory<byte>(data, offset, count);
                if (first == null)
                {
                    first = new ChunkSegment(memory);
                    last = first;
                }
                else
                {
                    last = last.Append(memory);
                }

                offset += count;
            }

            if (offset < data.Length)
            {
                var remaining = new ReadOnlyMemory<byte>(data, offset, data.Length - offset);
                if (first == null)
                {
                    first = new ChunkSegment(remaining);
                    last = first;
                }
                else
                {
                    last = last.Append(remaining);
                }
            }

            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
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

        private static void PumpUntilAcked<TSeg>(
            Kcp<TSeg> kcp1,
            Kcp<TSeg> kcp2,
            Queue<byte[]> wire1To2,
            Queue<byte[]> wire2To1,
            ref DateTimeOffset now,
            List<byte[]> receivedBy2,
            int maxIterations = 200)
            where TSeg : IKcpSegment
        {
            for (int i = 0; i < maxIterations; i++)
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

                int peek;
                while ((peek = kcp2.PeekSize()) >= 0)
                {
                    var buf = new byte[peek];
                    int read = kcp2.Recv(buf);
                    Assert.AreEqual(peek, read);
                    receivedBy2.Add(buf);
                }

                if (kcp1.WaitSnd == 0 && wire1To2.Count == 0 && wire2To1.Count == 0 && receivedBy2.Count > 0)
                {
                    return;
                }

                now = now.AddMilliseconds(10);
            }
        }

        private static void RunManagerRoundTrip<TSeg>(
            Kcp<TSeg> kcp1,
            Kcp<TSeg> kcp2,
            Queue<byte[]> wire1To2,
            Queue<byte[]> wire2To1)
            where TSeg : IKcpSegment
        {
            try
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                int[] sizes = { 1, 1376, 6000 };
                foreach (int size in sizes)
                {
                    var expected = MakePattern(size, (byte)(size % 97));
                    Assert.AreEqual(size, kcp1.Send(expected));

                    var received = new List<byte[]>();
                    PumpUntilAcked(kcp1, kcp2, wire1To2, wire2To1, ref now, received);

                    Assert.AreEqual(1, received.Count);
                    CollectionAssert.AreEqual(expected, received[0]);
                    Assert.AreEqual(0, kcp1.WaitSnd);
                }
            }
            finally
            {
                kcp1.Dispose();
                kcp2.Dispose();
            }
        }

        private static byte[] BuildHeader(uint conv, byte cmd, byte frg, ushort wnd, uint ts, uint sn, uint una, uint len)
        {
            var header = new byte[KcpConst.IKCP_OVERHEAD];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), conv);
            header[4] = cmd;
            header[5] = frg;
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), wnd);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), ts);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), sn);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), una);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), len);
            return header;
        }

        [TestMethod]
        public void TestAllSegmentManagersMultiSizeRoundTrip()
        {
            var q1 = new Queue<byte[]>();
            var q2 = new Queue<byte[]>();
            RunManagerRoundTrip(
                new SimpleSegManager.Kcp(10, new PacketCallback(q1.Enqueue)),
                new SimpleSegManager.Kcp(10, new PacketCallback(q2.Enqueue)),
                q1, q2);

            q1.Clear();
            q2.Clear();
            RunManagerRoundTrip(
                new PoolSegManager.Kcp(11, new PacketCallback(q1.Enqueue)),
                new PoolSegManager.Kcp(11, new PacketCallback(q2.Enqueue)),
                q1, q2);

            q1.Clear();
            q2.Clear();
            RunManagerRoundTrip(
                new UnSafeSegManager.Kcp(12, new PacketCallback(q1.Enqueue)),
                new UnSafeSegManager.Kcp(12, new PacketCallback(q2.Enqueue)),
                q1, q2);
        }

        [TestMethod]
        public void TestZeroLengthMessageDoesNotBlockQueue()
        {
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();

            using (var kcp1 = new SimpleSegManager.Kcp(20, new PacketCallback(wire1To2.Enqueue)))
            using (var kcp2 = new SimpleSegManager.Kcp(20, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                for (int mode = 0; mode < 3; mode++)
                {
                    var marker = Encoding.UTF8.GetBytes($"after-empty-{mode}");
                    Assert.AreEqual(0, kcp1.Send(ReadOnlySpan<byte>.Empty));
                    Assert.AreEqual(marker.Length, kcp1.Send(marker));

                    kcp1.Update(now);
                    while (wire1To2.Count > 0)
                    {
                        kcp2.Input(wire1To2.Dequeue());
                    }

                    Assert.AreEqual(0, kcp2.PeekSize());

                    if (mode == 0)
                    {
                        var emptyBuf = new byte[0];
                        Assert.AreEqual(0, kcp2.Recv(emptyBuf));
                        var buf = new byte[kcp2.PeekSize()];
                        Assert.AreEqual(marker.Length, kcp2.Recv(buf));
                        CollectionAssert.AreEqual(marker, buf);
                    }
                    else if (mode == 1)
                    {
                        var (emptyOwner, emptyLen) = kcp2.TryRecv();
                        using (emptyOwner)
                        {
                            Assert.IsNotNull(emptyOwner);
                            Assert.AreEqual(0, emptyLen);
                        }

                        var (owner, len) = kcp2.TryRecv();
                        Assert.IsNotNull(owner);
                        using (owner)
                        {
                            Assert.AreEqual(marker.Length, len);
                            CollectionAssert.AreEqual(marker, owner.Memory.Span.Slice(0, len).ToArray());
                        }
                    }
                    else
                    {
                        var writer = new SimpleBufferWriter();
                        Assert.AreEqual(0, kcp2.TryRecv(writer));
                        Assert.AreEqual(0, writer.WrittenCount);

                        Assert.AreEqual(marker.Length, kcp2.TryRecv(writer));
                        CollectionAssert.AreEqual(marker, writer.ToArray());
                    }

                    kcp2.Update(now);
                    while (wire2To1.Count > 0)
                    {
                        kcp1.Input(wire2To1.Dequeue());
                    }

                    now = now.AddMilliseconds(20);
                }

                Assert.AreEqual(0, kcp1.WaitSnd);
            }
        }

        [TestMethod]
        public void TestDeterministicPacketLossAndRetransmission()
        {
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();
            int packetIndex = 0;

            using (var kcp1 = new SimpleSegManager.Kcp(30, new PacketCallback(pkt =>
            {
                packetIndex++;
                if (packetIndex == 1 || packetIndex == 3)
                {
                    return; // deterministically drop 1st and 3rd packets
                }

                wire1To2.Enqueue(pkt);
            })))
            using (var kcp2 = new SimpleSegManager.Kcp(30, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                var expected = MakePattern(4000, 7);
                Assert.AreEqual(expected.Length, kcp1.Send(expected));

                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                var received = new List<byte[]>();
                PumpUntilAcked(kcp1, kcp2, wire1To2, wire2To1, ref now, received, maxIterations: 300);

                Assert.AreEqual(1, received.Count);
                CollectionAssert.AreEqual(expected, received[0]);
                Assert.AreEqual(0, kcp1.WaitSnd);
                Assert.IsTrue(packetIndex > 3);
            }
        }

        [TestMethod]
        public void TestOutOfOrderAndDuplicateDelivery()
        {
            var captured = new List<byte[]>();
            using (var kcp1 = new SimpleSegManager.Kcp(40, new PacketCallback(captured.Add)))
            using (var kcp2 = new SimpleSegManager.Kcp(40, new PacketCallback(_ => { })))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                var expected = MakePattern(4500, 13);
                Assert.AreEqual(expected.Length, kcp1.Send(expected));
                kcp1.Update(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
                Assert.IsTrue(captured.Count >= 3);

                // Deliver in reverse order with duplicates.
                for (int i = captured.Count - 1; i >= 0; i--)
                {
                    Assert.AreEqual(0, kcp2.Input(captured[i]));
                    Assert.AreEqual(0, kcp2.Input(captured[i]));
                }

                Assert.AreEqual(expected.Length, kcp2.PeekSize());
                var received = new byte[expected.Length];
                Assert.AreEqual(expected.Length, kcp2.Recv(received));
                CollectionAssert.AreEqual(expected, received);
                Assert.AreEqual(-1, kcp2.PeekSize());
            }
        }

        [TestMethod]
        public void TestInputValidationErrorCodes()
        {
            using (var kcp = new SimpleSegManager.Kcp(50, new PacketCallback(_ => { })))
            {
                Assert.AreEqual(-1, kcp.Input(new byte[KcpConst.IKCP_OVERHEAD - 1]));

                var wrongConv = BuildHeader(999, KcpConst.IKCP_CMD_PUSH, 0, 128, 0, 0, 0, 0);
                Assert.AreEqual(-1, kcp.Input(wrongConv));

                var truncatedPayload = BuildHeader(50, KcpConst.IKCP_CMD_PUSH, 0, 128, 0, 0, 0, 10);
                Assert.AreEqual(-2, kcp.Input(truncatedPayload));

                var invalidCmd = BuildHeader(50, 99, 0, 128, 0, 0, 0, 0);
                Assert.AreEqual(-3, kcp.Input(invalidCmd));
            }
        }

        [TestMethod]
        public void TestRecvAndSequenceApiVariants()
        {
            var wire1To2 = new Queue<byte[]>();
            using (var kcp1 = new SimpleSegManager.Kcp(60, new PacketCallback(wire1To2.Enqueue)))
            using (var kcp2 = new SimpleSegManager.Kcp(60, new PacketCallback(_ => { })))
            {
                var emptyWriter = new SimpleBufferWriter();
                Assert.AreEqual(-1, kcp2.PeekSize());
                Assert.AreEqual(-1, kcp2.Recv(new byte[16]));
                Assert.AreEqual(-1, kcp2.Recv(emptyWriter));
                var (emptyBuf, emptyLen) = kcp2.TryRecv();
                Assert.IsNull(emptyBuf);
                Assert.AreEqual(-1, emptyLen);
                Assert.AreEqual(-1, kcp2.TryRecv(emptyWriter));

                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                var expected1 = MakePattern(200, 3);
                var sendSeq1 = BuildMultiSegmentSequence(expected1, 60, 70);
                Assert.AreEqual(expected1.Length, kcp1.Send(sendSeq1));
                kcp1.Update(now);

                while (wire1To2.Count > 0)
                {
                    var packet = wire1To2.Dequeue();
                    var inputSeq = BuildMultiSegmentSequence(packet, Math.Max(1, packet.Length / 2));
                    Assert.AreEqual(0, kcp2.Input(inputSeq));
                }

                // Buffer too small returns -3 without dropping the packet.
                Assert.AreEqual(-3, kcp2.Recv(new byte[10]));
                Assert.AreEqual(expected1.Length, kcp2.PeekSize());

                var writer1 = new SimpleBufferWriter();
                Assert.AreEqual(expected1.Length, kcp2.Recv(writer1));
                CollectionAssert.AreEqual(expected1, writer1.ToArray());

                var expected2 = MakePattern(350, 19);
                var sendSeq2 = BuildMultiSegmentSequence(expected2, 100, 120);
                Assert.AreEqual(expected2.Length, kcp1.Send(sendSeq2));
                kcp1.Update(now.AddMilliseconds(20));

                while (wire1To2.Count > 0)
                {
                    var packet = wire1To2.Dequeue();
                    var inputSeq = BuildMultiSegmentSequence(packet, Math.Max(1, packet.Length / 2));
                    Assert.AreEqual(0, kcp2.Input(inputSeq));
                }

                var writer2 = new SimpleBufferWriter();
                Assert.AreEqual(expected2.Length, kcp2.TryRecv(writer2));
                CollectionAssert.AreEqual(expected2, writer2.ToArray());
            }
        }

        [TestMethod]
        public void TestStreamModeChunkedDelivery()
        {
            var wire1To2 = new Queue<byte[]>();
            var wire2To1 = new Queue<byte[]>();

            using (var kcp1 = new SimpleSegManager.Kcp(70, new PacketCallback(wire1To2.Enqueue)))
            using (var kcp2 = new SimpleSegManager.Kcp(70, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.stream = 1;
                kcp2.stream = 1;

                var expected = MakePattern(3000, 29);
                Assert.AreEqual(expected.Length, kcp1.Send(expected));

                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                var chunks = new List<byte[]>();
                PumpUntilAcked(kcp1, kcp2, wire1To2, wire2To1, ref now, chunks);

                Assert.IsTrue(chunks.Count > 1, "Expected stream mode to deliver multiple segments.");
                var combined = chunks.SelectMany(c => c).ToArray();
                CollectionAssert.AreEqual(expected, combined);
                Assert.AreEqual(0, kcp1.WaitSnd);
            }
        }

        [TestMethod]
        public void TestCheckSchedulingAndDeadlinkCallback()
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            using (var kcp = new SimpleSegManager.Kcp(80, new PacketCallback(_ => { })))
            {
                kcp.Interval(50);
                Assert.AreEqual(t0, kcp.Check(t0));

                kcp.Update(t0);
                Assert.AreEqual(t0.AddMilliseconds(50), kcp.Check(t0));
                Assert.AreEqual(t0.AddMilliseconds(50), kcp.Check(t0.AddMilliseconds(20)));
            }

            using (var deadKcp = new DeadlinkTrackingKcp(81, new PacketCallback(_ => { }), deadLink: 4))
            {
                deadKcp.NoDelay(1, 10, 2, 1);
                var payload = Encoding.UTF8.GetBytes("drop forever");
                Assert.AreEqual(payload.Length, deadKcp.Send(payload));

                var now = t0;
                for (int i = 0; i < 200 && deadKcp.DeadlinkCount == 0; i++)
                {
                    deadKcp.Update(now);
                    var next = deadKcp.Check(now);
                    now = next > now ? next : now.AddMilliseconds(10);
                }

                Assert.IsTrue(deadKcp.DeadlinkCount > 0);
            }
        }

        [TestMethod]
        public void TestSendExceedsMaxFragmentsReturnsError()
        {
            using (var kcp = new SimpleSegManager.Kcp(90, new PacketCallback(_ => { })))
            {
                var tooLarge = new byte[(KcpConst.IKCP_WND_RCV + 1) * 1376];
                Assert.AreEqual(-2, kcp.Send(tooLarge));
            }
        }

        [TestMethod]
        public async Task TestKcpIOAsyncRoundTripAndDispose()
        {
            await RunKcpIORoundTripAsync(new SimpleSegManager.KcpIO(100), new SimpleSegManager.KcpIO(100));
            await RunKcpIORoundTripAsync(new PoolSegManager.KcpIO(101), new PoolSegManager.KcpIO(101));
        }

        private static async Task RunKcpIORoundTripAsync<TSeg>(KcpIO<TSeg> io1, KcpIO<TSeg> io2)
            where TSeg : IKcpSegment
        {
            using (io1)
            using (io2)
            {
                io1.NoDelay(1, 10, 2, 1);
                io2.NoDelay(1, 10, 2, 1);
                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

                // 1) Input before RecvAsync (multiple queued packets before any consumer awaits).
                var payload1 = MakePattern(200, 41);
                var payload2 = MakePattern(300, 53);
                Assert.AreEqual(payload1.Length, io1.Send(payload1));
                io1.Update(now);
                var outWriter1 = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(outWriter1).AsTask(), "OutputAsync 1");

                Assert.AreEqual(payload2.Length, io1.Send(payload2));
                io1.Update(now.AddMilliseconds(20));
                var outWriter2 = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(outWriter2).AsTask(), "OutputAsync 2");

                Assert.AreEqual(0, io2.Input(outWriter1.ToArray()));
                Assert.AreEqual(0, io2.Input(outWriter2.ToArray()));

                var recvWriter1 = new SimpleBufferWriter();
                await WithTimeout(io2.RecvAsync(recvWriter1).AsTask(), "RecvAsync(IBufferWriter) queued");
                CollectionAssert.AreEqual(payload1, recvWriter1.ToArray());

                var recvArray2 = new byte[payload2.Length];
                int read2 = await WithTimeout(io2.RecvAsync(new ArraySegment<byte>(recvArray2)).AsTask(), "RecvAsync(ArraySegment) queued");
                Assert.AreEqual(payload2.Length, read2);
                CollectionAssert.AreEqual(payload2, recvArray2);

                // 2) RecvAsync before Input (waiting consumer scenario).
                var payload3 = MakePattern(250, 67);
                var recvWriter3 = new SimpleBufferWriter();
                var recvTask3 = io2.RecvAsync(recvWriter3).AsTask();

                Assert.AreEqual(payload3.Length, io1.Send(payload3));
                io1.Update(now.AddMilliseconds(40));
                var outWriter3 = new SimpleBufferWriter();
                await WithTimeout(io1.OutputAsync(outWriter3).AsTask(), "OutputAsync 3");

                Assert.AreEqual(0, io2.Input(outWriter3.ToArray()));
                await WithTimeout(recvTask3, "RecvAsync(IBufferWriter) waiting");
                CollectionAssert.AreEqual(payload3, recvWriter3.ToArray());
            }
        }

        private static async Task WithTimeout(Task task, string label)
        {
            var completed = await Task.WhenAny(task, Task.Delay(5000));
            if (completed != task)
            {
                Assert.Fail($"Timed out waiting for {label}.");
            }

            await task;
        }

        private static async Task<T> WithTimeout<T>(Task<T> task, string label)
        {
            var completed = await Task.WhenAny(task, Task.Delay(5000));
            if (completed != task)
            {
                Assert.Fail($"Timed out waiting for {label}.");
            }

            return await task;
        }

        [TestMethod]
        public void TestConcurrentSendThreadSafety()
        {
            const int taskCount = 4;
            const int messagesPerTask = 20;
            const int totalMessages = taskCount * messagesPerTask;

            var wire1To2 = new ConcurrentQueue<byte[]>();
            var wire2To1 = new ConcurrentQueue<byte[]>();

            using (var kcp1 = new SimpleSegManager.Kcp(110, new PacketCallback(wire1To2.Enqueue)))
            using (var kcp2 = new SimpleSegManager.Kcp(110, new PacketCallback(wire2To1.Enqueue)))
            {
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                kcp1.WndSize(128, 128);
                kcp2.WndSize(128, 128);

                var expected = new Dictionary<int, byte[]>();
                var sendTasks = new Task[taskCount];
                for (int t = 0; t < taskCount; t++)
                {
                    int taskId = t;
                    var taskPayloads = new List<byte[]>();
                    for (int m = 0; m < messagesPerTask; m++)
                    {
                        int id = taskId * messagesPerTask + m;
                        var payload = new byte[64];
                        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), id);
                        for (int b = 4; b < payload.Length; b++)
                        {
                            payload[b] = (byte)((id + b * 13) % 256);
                        }

                        expected[id] = payload;
                        taskPayloads.Add(payload);
                    }

                    sendTasks[t] = Task.Run(() =>
                    {
                        foreach (var payload in taskPayloads)
                        {
                            Assert.AreEqual(payload.Length, kcp1.Send(payload));
                        }
                    });
                }

                var received = new Dictionary<int, byte[]>();
                var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(10);

                while ((!Task.WhenAll(sendTasks).IsCompleted || received.Count < totalMessages || kcp1.WaitSnd > 0)
                    && DateTimeOffset.UtcNow < deadline)
                {
                    kcp1.Update(now);
                    while (wire1To2.TryDequeue(out var p1))
                    {
                        kcp2.Input(p1);
                    }

                    kcp2.Update(now);
                    while (wire2To1.TryDequeue(out var p2))
                    {
                        kcp1.Input(p2);
                    }

                    int peek;
                    while ((peek = kcp2.PeekSize()) > 0)
                    {
                        var buf = new byte[peek];
                        int read = kcp2.Recv(buf);
                        Assert.AreEqual(peek, read);
                        int id = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
                        Assert.IsFalse(received.ContainsKey(id), $"Duplicate message id {id}");
                        received[id] = buf;
                    }

                    now = now.AddMilliseconds(10);
                }

                Task.WaitAll(sendTasks);
                Assert.AreEqual(totalMessages, received.Count);
                Assert.AreEqual(0, kcp1.WaitSnd);

                foreach (var kvp in expected)
                {
                    CollectionAssert.AreEqual(kvp.Value, received[kvp.Key]);
                }
            }
        }
    }
}
