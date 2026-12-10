using System.Buffers.Binary;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        // LPUTF8Str is present in CLI metadata but unnamed in Mono.Cecil 0.11.
        private const NativeType Utf8StringHint = (NativeType)0x30;
        private sealed record MarshalChild(VmMemoryBlock Block, int Offset);
        private sealed record MarshalRecord(string Type, int Size, List<MarshalChild> Children);
        private readonly Dictionary<object, Dictionary<long, MarshalRecord>> marshalRecords = new(ReferenceEqualityComparer.Instance);

        // Numeric values stored in guest pointer slots name bounded regions of this VM.
        // Never reuse an address when the guest frees a block and later allocates another.
        private readonly SortedList<ulong, VmMemoryBlock> marshalRegions = [];
        private readonly Dictionary<VmMemoryBlock, ulong> marshalBases = [];
        private ulong nextMarshalAddress = 0x10000;

        internal ulong ReserveVirtualAddress(int length, int alignment = 16)
        {
            ulong mask = (uint)(alignment - 1);
            ulong address = checked(nextMarshalAddress + mask) & ~mask;
            ulong next = checked((address + (uint)length + 16) & ~15UL);
            if (IntPtr.Size == 4 && next > uint.MaxValue) throw new VmLimitException("Guest virtual addresses exhausted.");
            nextMarshalAddress = next;
            return address;
        }

        internal ulong BlockAddress(VmMemoryBlock block, VmPointer pointer)
        {
            pointer.CheckAddress();
            block.VirtualBase ??= ReserveVirtualAddress(block.Pointer.Length, block.Alignment);
            return checked(block.VirtualBase.Value + (ulong)pointer.Offset);
        }

        private ulong MarshalAddress(VmPointer pointer)
        {
            if (pointer.Owner is not VmMemoryBlock block || !allocations.ContainsKey(block) ||
                pointer.Offset < 0 || pointer.Offset > pointer.Length)
            {
                throw new VmFaultException("Expected a pointer into a live guest heap allocation.");
            }

            if (!marshalBases.TryGetValue(block, out ulong address))
            {
                address = BlockAddress(block, block.Pointer);
                marshalBases.Add(block, address);
                marshalRegions.Add(address, block);
            }
            return address + (ulong)pointer.Offset;
        }

        private VmPointer? MarshalPointer(ulong address)
        {
            int low = 0, high = marshalRegions.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (marshalRegions.Keys[middle] <= address)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }
            if (low == 0)
            {
                return null;
            }

            var pointer = marshalRegions.Values[low - 1].Pointer;
            ulong offset = address - marshalRegions.Keys[low - 1];
            return offset <= (ulong)pointer.Length ? pointer.Add((long)offset) : null;
        }

        private ulong LoadMarshalAddress(ReadOnlySpan<byte> bytes) => GuestPointerSize == 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        private void StoreMarshalAddress(Span<byte> bytes, ulong address)
        {
            if (GuestPointerSize == 4)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, checked((uint)address));
            }
            else
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, address);
            }
        }

        private void WriteMarshalString(NativeType format, string text, Span<byte> slot, List<MarshalChild> children, int offset)
        {
            bool wide = format is NativeType.BStr or NativeType.LPWStr;
            int prefix = format == NativeType.BStr ? sizeof(int) : 0;
            var encoding = format == NativeType.LPStr ? AnsiMarshalEncoding : Encoding.UTF8;
            int bytes = wide ? checked(text.Length * 2) : encoding.GetByteCount(text);
            int size = checked(prefix + bytes + (wide ? 2 : 1));
            ChargeBlock(size);
            var block = AllocateHeap(size, coTask: true);
            children.Add(new((VmMemoryBlock)block.Owner, offset));
            var buffer = new byte[size];
            if (prefix != 0)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer, bytes);
            }

            if (wide)
            {
                // Preserve the original UTF-16 code units, including embedded nulls in BSTR.
                for (int i = 0; i < text.Length; i++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(prefix + 2 * i), text[i]);
                }
            }
            else
            {
                encoding.GetBytes(text, buffer);
            }

            block.Access(buffer, true);
            StoreMarshalAddress(slot, MarshalAddress(block.Add(prefix)));
        }

        private string? ReadMarshalString(NativeType format, ReadOnlySpan<byte> slot)
        {
            ulong address = LoadMarshalAddress(slot);
            if (address == 0)
            {
                return null;
            }

            var pointer = MarshalPointer(address) ?? throw new VmFaultException("String pointer is outside the live guest heap.");
            bool wide = format is NativeType.BStr or NativeType.LPWStr;
            int length = pointer.Length - (int)pointer.Offset;
            if (format == NativeType.BStr)
            {
                var prefix = new byte[sizeof(int)];
                pointer.Add(-sizeof(int)).Access(prefix, false);
                int count = BinaryPrimitives.ReadInt32LittleEndian(prefix);
                if ((uint)count > (uint)length || (count & 1) != 0)
                {
                    throw new VmFaultException("Invalid guest BSTR length.");
                }

                length = count;
            }
            ChargeBlock(length);
            var data = new byte[length];
            pointer.Access(data, false);
            if (!wide)
            {
                int end = Array.IndexOf(data, (byte)0);
                if (end < 0)
                {
                    throw new VmFaultException("Guest string has no terminator inside its allocation.");
                }

                return (format == NativeType.LPStr ? AnsiMarshalEncoding : Encoding.UTF8).GetString(data, 0, end);
            }
            var chars = new char[length / 2];
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i * 2));
                if (format != NativeType.BStr && chars[i] == '\0')
                {
                    return new string(chars, 0, i);
                }
            }
            if (format != NativeType.BStr)
            {
                throw new VmFaultException("Guest UTF-16 string has no terminator inside its allocation.");
            }

            return new string(chars);
        }

        internal void WriteMarshalValue(TypeReference type, VmPointer pointer, byte[] scratch, object? value, bool deleteOld)
        {
            var plan = NativeValueFor(type);
            var records = marshalRecords.GetValueOrDefault(pointer.Owner);
            var previous = records?.GetValueOrDefault(pointer.Offset);
            if (deleteOld && previous != null && previous.Type != TypeKey(type))
            {
                throw new ArgumentException("The destination contains another marshalled type.");
            }

            var pending = new List<MarshalChild>();
            try
            {
                scratch.AsSpan().Clear();
                TransferMarshalValue(plan, scratch, value, true, pending);
                pointer.Access(scratch, true);
            }
            catch
            {
                ReleaseMarshalChildren(pending);
                throw;
            }
            if (deleteOld && previous != null)
            {
                ReleaseMarshalChildren(previous.Children);
            }

            if (pending.Count != 0)
            {
                records ??= marshalRecords[pointer.Owner] = [];
                records[pointer.Offset] = new(TypeKey(type), scratch.Length, pending);
            }
            else
            {
                ForgetMarshalRecord(pointer, records);
            }
        }

        internal void DestroyMarshalValue(TypeReference type, VmPointer pointer, byte[] scratch)
        {
            _ = NativeValueFor(type);
            if (!marshalRecords.TryGetValue(pointer.Owner, out var records) || !records.TryGetValue(pointer.Offset, out var record))
            {
                return;
            }

            if (record.Type != TypeKey(type))
            {
                throw new ArgumentException("The destination contains another marshalled type.");
            }

            foreach (var child in record.Children)
            {
                var slot = scratch.AsSpan(child.Offset, GuestPointerSize);
                if (MarshalPointer(LoadMarshalAddress(slot))?.Owner == child.Block)
                {
                    slot.Clear();
                }
            }
            pointer.Access(scratch, true);
            ForgetMarshalRecord(pointer, records);
            ReleaseMarshalChildren(record.Children);
        }

        private void ForgetMarshalRecord(VmPointer pointer, Dictionary<long, MarshalRecord>? records)
        {
            records?.Remove(pointer.Offset);
            if (records?.Count == 0)
            {
                marshalRecords.Remove(pointer.Owner);
            }
        }

        private void ForgetMarshalAddress(VmMemoryBlock block)
        {
            if (marshalBases.Remove(block, out var address))
            {
                marshalRegions.Remove(address);
            }
        }

        private void ReleaseMarshalChildren(IEnumerable<MarshalChild> children)
        {
            var pending = new Stack<VmMemoryBlock>(children.Select(child => child.Block));
            while (pending.TryPop(out var block))
            {
                if (!allocations.Remove(block, out var allocated))
                {
                    continue;
                }

                if (marshalRecords.Remove(block, out var nested))
                {
                    foreach (var region in nested.Values)
                    {
                        foreach (var child in region.Children)
                        {
                            pending.Push(child.Block);
                        }
                    }
                }

                ForgetMarshalAddress(block);
                heapBytes -= allocated.Length;
                block.Release();
            }
        }

        internal void ReleaseMarshalOwner(object owner)
        {
            if (marshalRecords.Remove(owner, out var records))
            {
                ReleaseMarshalChildren(records.Values.SelectMany(r => r.Children));
            }
        }

        private void MoveMarshalOwner(VmMemoryBlock old, VmPointer replacement)
        {
            ForgetMarshalAddress(old);
            if (!marshalRecords.Remove(old, out var records))
            {
                return;
            }

            var surviving = new Dictionary<long, MarshalRecord>();
            foreach (var (offset, record) in records)
            {
                if (offset <= replacement.Length - record.Size)
                {
                    surviving.Add(offset, record);
                }
                else
                {
                    ReleaseMarshalChildren(record.Children);
                }
            }
            if (surviving.Count != 0)
            {
                marshalRecords[replacement.Owner] = surviving;
            }
        }
    }
}
