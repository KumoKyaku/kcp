using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets.Kcp;
using System.Threading;

namespace KcpBenchmark.Benchmarks
{
    /// <summary>
    /// 直连回环回调：在 Output 时直接将数据投递给对端 Input 并立即归还缓冲区。
    /// </summary>
    internal sealed class DirectLoopbackCallback<TSegment> : IKcpCallback
        where TSegment : IKcpSegment
    {
        public KcpCore<TSegment> Peer { get; set; }

        public void Output(IMemoryOwner<byte> buffer, int avalidLength)
        {
            // 必须使用 using 释放 buffer，避免默认 KcpInnerBuffer 或内存池租用对象泄漏
            using (buffer)
            {
                Peer.Input(buffer.Memory.Span.Slice(0, avalidLength));
            }
        }
    }

    /// <summary>
    /// 基于 BCL MemoryPool&lt;byte&gt;.Shared 的标准内存池适配器。
    /// </summary>
    internal sealed class MemoryPoolRentable : IRentable
    {
        public static MemoryPoolRentable Shared { get; } = new MemoryPoolRentable();

        public IMemoryOwner<byte> RentBuffer(int length)
        {
            return MemoryPool<byte>.Shared.Rent(length);
        }
    }

    /// <summary>
    /// 基于 ArrayPool&lt;byte&gt;.Shared 并复用 IMemoryOwner 包装对象的零分配缓冲池适配器。
    /// </summary>
    internal sealed class PooledArrayRentable : IRentable
    {
        public static PooledArrayRentable Shared { get; } = new PooledArrayRentable();

        private readonly ConcurrentStack<PooledOwner> _ownerPool = new ConcurrentStack<PooledOwner>();

        public IMemoryOwner<byte> RentBuffer(int length)
        {
            byte[] array = ArrayPool<byte>.Shared.Rent(length);
            if (!_ownerPool.TryPop(out PooledOwner owner))
            {
                owner = new PooledOwner(_ownerPool);
            }

            owner.Init(array);
            return owner;
        }

        private sealed class PooledOwner : IMemoryOwner<byte>
        {
            private readonly ConcurrentStack<PooledOwner> _ownerPool;
            private byte[] _array;
            private int _disposed;

            public PooledOwner(ConcurrentStack<PooledOwner> ownerPool)
            {
                _ownerPool = ownerPool;
            }

            public void Init(byte[] array)
            {
                _array = array;
                Volatile.Write(ref _disposed, 0);
            }

            public Memory<byte> Memory
            {
                get
                {
                    byte[] array = _array;
                    if (array == null)
                    {
                        throw new ObjectDisposedException(nameof(PooledOwner));
                    }

                    return new Memory<byte>(array);
                }
            }

            public void Dispose()
            {
                // 通过原子交换防止重复 Dispose 把同一个包装对象多次压栈
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                byte[] array = Interlocked.Exchange(ref _array, null);
                if (array != null)
                {
                    ArrayPool<byte>.Shared.Return(array);
                }

                _ownerPool.Push(this);
            }
        }
    }

    /// <summary>
    /// 基准测试公共辅助方法。
    /// </summary>
    internal static class BenchmarkHelpers
    {
        /// <summary>
        /// 生成确定性测试负载，避免依赖随机数带来的基准波动。
        /// </summary>
        public static byte[] CreatePayload(int size)
        {
            var data = new byte[size];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)((i * 31 + 17) & 0xFF);
            }

            return data;
        }
    }
}
