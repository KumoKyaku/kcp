using System;
using System.Buffers;
using System.Net.Sockets.Kcp;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace System.Net.Sockets.Kcp.Tests
{
    [TestClass]
    public class RentableTests
    {
        private sealed class TrackingMemoryOwner : IMemoryOwner<byte>
        {
            private readonly Action _onDispose;
            private bool _disposed;

            public Memory<byte> Memory { get; }

            public TrackingMemoryOwner(int size, Action onDispose)
            {
                Memory = new byte[size];
                _onDispose = onDispose;
            }

            public void Dispose()
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _onDispose?.Invoke();
                }
            }
        }

        private sealed class TrackingRentable : IRentable
        {
            public int RentCount { get; private set; }
            public int DisposeCount { get; private set; }
            public int LastRequestedSize { get; private set; }

            public IMemoryOwner<byte> RentBuffer(int length)
            {
                RentCount++;
                LastRequestedSize = length;
                return new TrackingMemoryOwner(length, () => DisposeCount++);
            }
        }

        private sealed class NullRentable : IRentable
        {
            public int RentCount { get; private set; }

            public IMemoryOwner<byte> RentBuffer(int length)
            {
                RentCount++;
                return null;
            }
        }

        private sealed class TooSmallRentable : IRentable
        {
            public IMemoryOwner<byte> RentBuffer(int length)
            {
                return new TrackingMemoryOwner(Math.Max(0, length - 1), null);
            }
        }

        private sealed class ConditionalRentable : IRentable
        {
            private readonly Func<int, bool> _returnTooSmall;

            public int RentCount { get; private set; }
            public int DisposeCount { get; private set; }
            public int LastRequestedSize { get; private set; }

            public ConditionalRentable(Func<int, bool> returnTooSmall)
            {
                _returnTooSmall = returnTooSmall;
            }

            public IMemoryOwner<byte> RentBuffer(int length)
            {
                LastRequestedSize = length;
                if (_returnTooSmall(length))
                {
                    // KcpCore rejects this buffer before taking ownership, so don't track it as leased.
                    return new TrackingMemoryOwner(Math.Max(0, length - 1), null);
                }

                RentCount++;
                return new TrackingMemoryOwner(length, () => DisposeCount++);
            }
        }

        private sealed class TrackingCallback : IKcpCallback
        {
            public int OutputCount { get; private set; }
            public bool AllOutputsFromRentable { get; private set; } = true;
            public Action<ReadOnlyMemory<byte>> OnOutput { get; set; }

            public void Output(IMemoryOwner<byte> buffer, int avalidLength)
            {
                OutputCount++;
                if (!(buffer is TrackingMemoryOwner))
                {
                    AllOutputsFromRentable = false;
                }

                using (buffer)
                {
                    OnOutput?.Invoke(buffer.Memory.Slice(0, avalidLength));
                }
            }
        }

        private static void AssertImmediateEffectRoundTrip(
            Func<uint, IKcpCallback, IRentable, Kcp<KcpSegment>> factory)
        {
            const uint conv = 456;
            var rentable1 = new TrackingRentable();
            var rentable2 = new TrackingRentable();
            var callback1 = new TrackingCallback();
            var callback2 = new TrackingCallback();

            var kcp1 = factory(conv, callback1, rentable1);
            var kcp2 = factory(conv, callback2, rentable2);

            try
            {
                AssertImmediateEffectRoundTripCore(kcp1, kcp2, rentable1, rentable2, callback1, callback2);
            }
            finally
            {
                kcp1.Dispose();
                kcp2.Dispose();
            }

            Assert.AreEqual(rentable1.RentCount, rentable1.DisposeCount);
            Assert.AreEqual(rentable2.RentCount, rentable2.DisposeCount);
        }

        private static void AssertImmediateEffectRoundTripCore<TSeg>(
            Kcp<TSeg> kcp1,
            Kcp<TSeg> kcp2,
            TrackingRentable rentable1,
            TrackingRentable rentable2,
            TrackingCallback callback1,
            TrackingCallback callback2)
            where TSeg : IKcpSegment
        {
            Assert.AreEqual(1, rentable1.RentCount);
            Assert.AreEqual(1, rentable2.RentCount);
            Assert.AreEqual(KcpConst.IKCP_MTU_DEF, rentable1.LastRequestedSize);
            Assert.AreEqual(KcpConst.IKCP_MTU_DEF, rentable2.LastRequestedSize);

            kcp1.NoDelay(1, 10, 2, 1);
            kcp2.NoDelay(1, 10, 2, 1);

            callback1.OnOutput = data => kcp2.Input(data.Span);
            callback2.OnOutput = data => kcp1.Input(data.Span);

            var now = DateTimeOffset.UtcNow;
            var payload = Encoding.UTF8.GetBytes("hello rentable immediate effect");
            Assert.AreEqual(payload.Length, kcp1.Send(payload));

            kcp1.Update(now);
            Assert.IsTrue(callback1.OutputCount >= 1);
            Assert.IsTrue(callback1.AllOutputsFromRentable);

            var (recvBuf, recvLen) = kcp2.TryRecv();
            Assert.IsNotNull(recvBuf);
            Assert.IsInstanceOfType(recvBuf, typeof(TrackingMemoryOwner));
            using (recvBuf)
            {
                Assert.AreEqual(payload.Length, recvLen);
                CollectionAssert.AreEqual(payload, recvBuf.Memory.Span.Slice(0, recvLen).ToArray());
            }

            // Flush ACK back from kcp2 and verify kcp2's first output also comes from rentable2.
            kcp2.Update(now);
            Assert.IsTrue(callback2.OutputCount >= 1);
            Assert.IsTrue(callback2.AllOutputsFromRentable);
        }

        [TestMethod]
        public void TestKcpCoreConstructorBinaryCompatibility()
        {
            var singleArgCtor = typeof(KcpCore<KcpSegment>).GetConstructor(new[] { typeof(uint) });
            var twoArgCtor = typeof(KcpCore<KcpSegment>).GetConstructor(new[] { typeof(uint), typeof(IRentable) });

            Assert.IsNotNull(singleArgCtor);
            Assert.IsNotNull(twoArgCtor);

            using (var core1 = new KcpCore<KcpSegment>(1))
            {
                Assert.AreEqual(1u, core1.conv);
            }

            var rentable = new TrackingRentable();
            using (var core2 = new KcpCore<KcpSegment>(2, rentable))
            {
                Assert.AreEqual(2u, core2.conv);
                Assert.AreEqual(1, rentable.RentCount);
                Assert.AreEqual(KcpConst.IKCP_MTU_DEF, rentable.LastRequestedSize);
            }

            Assert.AreEqual(rentable.RentCount, rentable.DisposeCount);
        }

        [TestMethod]
        public void TestRentableImmediateEffect_SimpleSegManager()
        {
            AssertImmediateEffectRoundTrip((conv, cb, r) => new SimpleSegManager.Kcp(conv, cb, r));
        }

        [TestMethod]
        public void TestRentableImmediateEffect_PoolSegManager()
        {
            const uint conv = 457;
            var rentable1 = new TrackingRentable();
            var rentable2 = new TrackingRentable();
            var callback1 = new TrackingCallback();
            var callback2 = new TrackingCallback();

            var kcp1 = new PoolSegManager.Kcp(conv, callback1, rentable1);
            var kcp2 = new PoolSegManager.Kcp(conv, callback2, rentable2);

            try
            {
                AssertImmediateEffectRoundTripCore(kcp1, kcp2, rentable1, rentable2, callback1, callback2);
            }
            finally
            {
                kcp1.Dispose();
                kcp2.Dispose();
            }

            Assert.AreEqual(rentable1.RentCount, rentable1.DisposeCount);
            Assert.AreEqual(rentable2.RentCount, rentable2.DisposeCount);
        }

        [TestMethod]
        public void TestRentableImmediateEffect_UnSafeSegManager()
        {
            AssertImmediateEffectRoundTrip((conv, cb, r) => new UnSafeSegManager.Kcp(conv, cb, r));
        }

        [TestMethod]
        public void TestRentableReturnsNullFallsBackToDefaultBuffer()
        {
            const uint conv = 458;
            var nullRentable1 = new NullRentable();
            var nullRentable2 = new NullRentable();
            var callback1 = new TrackingCallback();
            var callback2 = new TrackingCallback();

            using (var kcp1 = new SimpleSegManager.Kcp(conv, callback1, nullRentable1))
            using (var kcp2 = new SimpleSegManager.Kcp(conv, callback2, nullRentable2))
            {
                Assert.AreEqual(1, nullRentable1.RentCount);
                Assert.AreEqual(1, nullRentable2.RentCount);

                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                callback1.OnOutput = data => kcp2.Input(data.Span);
                callback2.OnOutput = data => kcp1.Input(data.Span);

                var now = DateTimeOffset.UtcNow;
                var payload = Encoding.UTF8.GetBytes("fallback default buffer");
                Assert.AreEqual(payload.Length, kcp1.Send(payload));
                kcp1.Update(now);
                Assert.IsFalse(callback1.AllOutputsFromRentable);

                var (recvBuf, recvLen) = kcp2.TryRecv();
                Assert.IsNotNull(recvBuf);
                using (recvBuf)
                {
                    Assert.AreEqual(payload.Length, recvLen);
                    CollectionAssert.AreEqual(payload, recvBuf.Memory.Span.Slice(0, recvLen).ToArray());
                }
            }
        }

        [TestMethod]
        public void TestRentableBufferTooSmallThrowsOnConstructorAndSetMtu()
        {
            var callback = new TrackingCallback();

            Assert.ThrowsException<ArgumentException>(() =>
                new SimpleSegManager.Kcp(100, callback, new TooSmallRentable()));

            var rentable1 = new ConditionalRentable(size => size == 2000);
            var rentable2 = new TrackingRentable();
            var cb1 = new TrackingCallback();
            var cb2 = new TrackingCallback();

            var kcp1 = new SimpleSegManager.Kcp(101, cb1, rentable1);
            var kcp2 = new SimpleSegManager.Kcp(101, cb2, rentable2);

            try
            {
                Assert.AreEqual(1, rentable1.RentCount);
                Assert.ThrowsException<ArgumentException>(() => kcp1.SetMtu(2000));
                Assert.AreEqual(2000, rentable1.LastRequestedSize);

                // Original MTU (1400) should remain intact so subsequent traffic succeeds.
                cb1.OnOutput = data => kcp2.Input(data.Span);
                cb2.OnOutput = data => kcp1.Input(data.Span);
                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);

                var payload = new byte[1000];
                for (int i = 0; i < payload.Length; i++)
                {
                    payload[i] = (byte)(i % 251);
                }

                var now = DateTimeOffset.UtcNow;
                Assert.AreEqual(payload.Length, kcp1.Send(payload));
                kcp1.Update(now);

                var (recvBuf, recvLen) = kcp2.TryRecv();
                Assert.IsNotNull(recvBuf);
                using (recvBuf)
                {
                    Assert.AreEqual(payload.Length, recvLen);
                    CollectionAssert.AreEqual(payload, recvBuf.Memory.Span.Slice(0, recvLen).ToArray());
                }
            }
            finally
            {
                kcp1.Dispose();
                kcp2.Dispose();
            }

            Assert.AreEqual(rentable1.RentCount, rentable1.DisposeCount);
            Assert.AreEqual(rentable2.RentCount, rentable2.DisposeCount);
        }

        [TestMethod]
        public void TestSetMtuValidationResizeUpAndDown()
        {
            const uint conv = 459;
            var rentable1 = new TrackingRentable();
            var rentable2 = new TrackingRentable();
            var callback1 = new TrackingCallback();
            var callback2 = new TrackingCallback();

            var kcp1 = new SimpleSegManager.Kcp(conv, callback1, rentable1);
            var kcp2 = new SimpleSegManager.Kcp(conv, callback2, rentable2);

            try
            {
                Assert.AreEqual(-1, kcp1.SetMtu(0));
                Assert.AreEqual(-1, kcp1.SetMtu(23));
                Assert.AreEqual(-1, kcp1.SetMtu(49));
                Assert.AreEqual(1, rentable1.RentCount);

                kcp1.NoDelay(1, 10, 2, 1);
                kcp2.NoDelay(1, 10, 2, 1);
                callback1.OnOutput = data => kcp2.Input(data.Span);
                callback2.OnOutput = data => kcp1.Input(data.Span);

                // Resize up to 2000: old buffer disposed, new buffer sized to 2000.
                Assert.AreEqual(0, kcp1.SetMtu(2000));
                Assert.AreEqual(0, kcp2.SetMtu(2000));
                Assert.AreEqual(2000, rentable1.LastRequestedSize);
                Assert.AreEqual(2000, rentable2.LastRequestedSize);
                Assert.AreEqual(1, rentable1.DisposeCount);

                var now = DateTimeOffset.UtcNow;
                var largePayload = new byte[1800];
                for (int i = 0; i < largePayload.Length; i++)
                {
                    largePayload[i] = (byte)(i % 241);
                }

                int outputsBefore = callback1.OutputCount;
                Assert.AreEqual(largePayload.Length, kcp1.Send(largePayload));
                kcp1.Update(now);
                Assert.AreEqual(1, callback1.OutputCount - outputsBefore);

                var (recvBuf1, recvLen1) = kcp2.TryRecv();
                Assert.IsNotNull(recvBuf1);
                using (recvBuf1)
                {
                    Assert.AreEqual(largePayload.Length, recvLen1);
                    CollectionAssert.AreEqual(largePayload, recvBuf1.Memory.Span.Slice(0, recvLen1).ToArray());
                }

                kcp2.Update(now);

                // Resize down to 500: 1200-byte payload should be fragmented into multiple packets.
                int disposeBeforeShrink = rentable1.DisposeCount;
                Assert.AreEqual(0, kcp1.SetMtu(500));
                Assert.AreEqual(0, kcp2.SetMtu(500));
                Assert.AreEqual(500, rentable1.LastRequestedSize);
                Assert.AreEqual(disposeBeforeShrink + 1, rentable1.DisposeCount);

                var shrinkPayload = new byte[1200];
                for (int i = 0; i < shrinkPayload.Length; i++)
                {
                    shrinkPayload[i] = (byte)((i * 7) % 256);
                }

                outputsBefore = callback1.OutputCount;
                Assert.AreEqual(shrinkPayload.Length, kcp1.Send(shrinkPayload));
                kcp1.Update(now.AddMilliseconds(20));
                Assert.IsTrue(callback1.OutputCount - outputsBefore > 1);

                var (recvBuf2, recvLen2) = kcp2.TryRecv();
                Assert.IsNotNull(recvBuf2);
                using (recvBuf2)
                {
                    Assert.AreEqual(shrinkPayload.Length, recvLen2);
                    CollectionAssert.AreEqual(shrinkPayload, recvBuf2.Memory.Span.Slice(0, recvLen2).ToArray());
                }
            }
            finally
            {
                kcp1.Dispose();
                kcp2.Dispose();
            }

            Assert.AreEqual(rentable1.RentCount, rentable1.DisposeCount);
            Assert.AreEqual(rentable2.RentCount, rentable2.DisposeCount);
        }

        [TestMethod]
        public void TestDisposeIdempotentAndThrowsOnSubsequentCalls()
        {
            const uint conv = 460;
            var rentable = new TrackingRentable();
            var callback = new TrackingCallback();
            var kcp = new SimpleSegManager.Kcp(conv, callback, rentable);

            var data = Encoding.UTF8.GetBytes("unacked payload");
            Assert.AreEqual(data.Length, kcp.Send(data));
            kcp.Update(DateTimeOffset.UtcNow);

            kcp.Dispose();
            kcp.Dispose();

            Assert.AreEqual(rentable.RentCount, rentable.DisposeCount);
            Assert.ThrowsException<ObjectDisposedException>(() => kcp.Send(data));
            Assert.ThrowsException<ObjectDisposedException>(() => kcp.Input(new byte[KcpConst.IKCP_OVERHEAD]));
            Assert.ThrowsException<ObjectDisposedException>(() => kcp.Update(DateTimeOffset.UtcNow));
            Assert.ThrowsException<ObjectDisposedException>(() => kcp.Check(DateTimeOffset.UtcNow));
        }
    }
}
