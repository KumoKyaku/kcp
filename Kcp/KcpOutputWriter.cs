using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;

namespace System.Net.Sockets.Kcp
{
    public abstract class KcpOutputWriter : IKcpOutputWriter
    {
        public int UnflushedBytes { get; set; }
        public IMemoryOwner<byte> MemoryOwner { get; set; }
        public void Flush()
        {
            Output(MemoryOwner, UnflushedBytes);
            MemoryOwner = null;
            UnflushedBytes = 0;
        }

        public void Advance(int count)
        {
            UnflushedBytes += count;
        }

        // 按需求动态扩容输出缓冲，保留已写入未刷新数据并归还旧缓冲。
        private void EnsureCapacity(int sizeHint)
        {
            int needed = UnflushedBytes + Math.Max(sizeHint, 0);
            if (MemoryOwner == null)
            {
                MemoryOwner = MemoryPool<byte>.Shared.Rent(Math.Max(2048, needed));
            }
            else if (MemoryOwner.Memory.Length < needed)
            {
                var next = MemoryPool<byte>.Shared.Rent(Math.Max(MemoryOwner.Memory.Length * 2, needed));
                if (UnflushedBytes > 0)
                {
                    MemoryOwner.Memory.Span.Slice(0, UnflushedBytes).CopyTo(next.Memory.Span);
                }
                MemoryOwner.Dispose();
                MemoryOwner = next;
            }
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return MemoryOwner.Memory.Slice(UnflushedBytes);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return MemoryOwner.Memory.Span.Slice(UnflushedBytes);
        }

        /// <summary>
        /// Socket发送是要pin byte[],为了不阻塞KcpFlush，动态缓存是必须的。
        /// </summary>
        /// <param name="buffer"></param>
        /// <param name="avalidLength"></param>
        public abstract void Output(IMemoryOwner<byte> buffer, int avalidLength);
    }
}




