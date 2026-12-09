#if MANAGEDIL_LEGACY_HOST
using System;
using System.IO;

namespace ManagedILInterpreter.LegacyHost
{
    // A bounded view over host bytes. Guest Span<T> is still a VM value and
    // does not use this type. Creating a view does not copy the backing array.
    internal struct HostByteView
    {
        private static readonly byte[] EmptyBuffer = new byte[0];
        private readonly byte[] buffer;
        private readonly int start;
        private readonly int length;

        internal HostByteView(byte[] buffer) : this(buffer, 0, BufferLength(buffer)) { }

        internal HostByteView(byte[] buffer, int start, int length)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            ValidateRange(buffer.Length, start, length);
            this.buffer = buffer;
            this.start = start;
            this.length = length;
        }

        internal int Length { get { return length; } }

        internal byte this[int index]
        {
            get
            {
                if ((uint)index >= (uint)length) throw new ArgumentOutOfRangeException("index");
                return buffer[start + index];
            }
        }

        internal HostByteView Slice(int offset, int count)
        {
            ValidateRange(length, offset, count);
            return new HostByteView(buffer ?? EmptyBuffer, start + offset, count);
        }

        internal int ReadInt32LittleEndian(int offset)
        {
            ValidateRange(length, offset, 4);
            int index = start + offset;
            return buffer[index] | buffer[index + 1] << 8 | buffer[index + 2] << 16 | buffer[index + 3] << 24;
        }

        internal void CopyTo(byte[] destination, int offset)
        {
            if (destination == null) throw new ArgumentNullException("destination");
            ValidateRange(destination.Length, offset, length);
            if (length != 0) Buffer.BlockCopy(buffer, start, destination, offset, length);
        }

        internal MemoryStream OpenRead()
        {
            return new MemoryStream(buffer ?? EmptyBuffer, start, length, false);
        }

        private static int BufferLength(byte[] buffer)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            return buffer.Length;
        }

        private static void ValidateRange(int limit, int offset, int count)
        {
            if ((uint)offset > (uint)limit) throw new ArgumentOutOfRangeException("offset");
            if ((uint)count > (uint)(limit - offset)) throw new ArgumentOutOfRangeException("count");
        }
    }
}
#endif
