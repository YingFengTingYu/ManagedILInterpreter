#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Half = ManagedILInterpreter.PortableHalf;
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal interface IVmPointerAlias { object Owner { get; } }

    // An offset into VM-owned storage. No operation obtains a CLR or process address.
    internal sealed record VmPointer(object Owner, long Offset, int Length, Action<int, byte[], bool> Transfer)
    {
        private int LowerBound { get; init; }
        internal bool ReadOnly { get; init; }

        public VmPointer Add(long bytes) => this with { Offset = checked(Offset + bytes) };
        private object Region => Owner is IVmPointerAlias alias ? alias.Owner : Owner;
        public bool SameRegion(VmPointer other) => ReferenceEquals(Region, other.Region) ||
            Region is VmReference a && other.Region is VmReference b && a.SameLocation(b);

        internal VmPointer Restrict(long length)
        {
            CheckBounds(length);
            return this with { LowerBound = (int)Offset, Length = (int)(Offset + length) };
        }

        internal bool CanAccess(long length) =>
            Offset >= LowerBound && Offset <= Length && length >= 0 && length <= Length - Offset;

        internal void CheckAddress()
        {
            CheckBounds(0);
            if (Region is VmMemoryBlock block)
            {
                block.CheckAlive();
            }
        }

        private void CheckBounds(long length)
        {
            if (!CanAccess(length))
            {
                throw new VmFaultException("Access outside the guest memory region.");
            }
        }

        public void Access(byte[] bytes, bool write)
        {
            CheckBounds(bytes.Length);
            if (write && ReadOnly)
            {
                throw new VmFaultException("Cannot write through a read-only guest address.");
            }

            Transfer((int)Offset, bytes, write);
        }
    }

    internal sealed class VmMemoryBlock(int size, string expired)
    {
        private byte[]? storage = new byte[size];
        public VmPointer Pointer => new(this, 0, size, Access);
        public void Release() => storage = null;
        internal void CheckAlive() => _ = storage ?? throw new VmFaultException(expired);

        private void Access(int offset, byte[] bytes, bool write)
        {
            var data = storage ?? throw new VmFaultException(expired);
            if (write)
            {
                bytes.CopyTo(data, offset);
            }
            else
            {
                data.AsSpan(offset, bytes.Length).CopyTo(bytes);
            }
        }
    }

    internal partial class ManagedVm
    {
        internal const int MaxBlockBytes = 1_048_576;
        private int stackBytes;
        private readonly record struct MemoryField(FieldDefinition Field, TypeReference Type, int Offset);
        private readonly record struct DecimalBits(int Flags, int High, ulong Low);
        private readonly AssemblyTypeCache<string, (int Size, List<MemoryField> Fields)> memoryLayouts = new();
        private readonly Dictionary<string, int> explicitByteSizes = [];

        // Overlapping numeric fields share their actual storage, including before boxing or marshalling.
        // Other shapes keep their typed VM slots, which can hold guest references and symbolic addresses.
        private GuestObject NewStructStorage(TypeReference type)
        {
            CheckMaterializedLayout(type);
            var value = new GuestObject(type, true);
            if (FindGuestType(type)?.IsExplicitLayout != true)
            {
                return value;
            }

            string key = TypeKey(type);
            if (!explicitByteSizes.TryGetValue(key, out int size))
            {
                explicitByteSizes.Add(key, size = HasNumericStorage(type, 0) ? MemorySize(type) : 0);
            }

            if (size > 0)
            {
                ChargeBlock(size);
                value.Bytes = new byte[size];
            }
            return value;
        }

        private bool HasNumericStorage(TypeReference type, int depth)
        {
            Tick();
            if (depth > 64)
            {
                throw new VmFaultException("Invalid nested explicit layout.");
            }

            if (type.MetadataType is MetadataType.Boolean or MetadataType.Char or MetadataType.SByte or MetadataType.Byte or
                            MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Int64 or
                            MetadataType.UInt64 or MetadataType.Single or MetadataType.Double || FrameworkStorageLayout(type).Size != 0)
            {
                return true;
            }

            if (ManagedBcl.TupleFields(type) is { } items)
            {
                return items.All(item => HasNumericStorage(item, depth + 1));
            }
            if (NullableElement(type) is { } nullable)
            {
                return HasNumericStorage(nullable, depth + 1);
            }

            if (FindGuestType(type) is not { IsValueType: true } definition)
            {
                return false;
            }

            if (definition.IsEnum)
            {
                return true;
            }

            var context = GenericContext.For(type);
            return definition.Fields.All(field => field.IsStatic || HasNumericStorage(ResolveType(field.FieldType, context), depth + 1));
        }

        internal void ReserveBlock(long count)
        {
            if (count < 0 || count > MaxBlockBytes || stackBytes > 4 * MaxBlockBytes - count)
            {
                throw new VmLimitException("Guest stack allocation exceeds the byte budget.");
            }

            stackBytes += (int)count;
        }

        internal void ChargeBlock(int length)
        {
            if (length < 0 || length > MaxBlockBytes)
            {
                throw new VmLimitException("Guest block operation exceeds the byte budget.");
            }

            for (int i = 0; i < length; i += 256)
            {
                Tick();
            }
        }

        internal static VmPointer MetadataPointer(byte[] storage) =>
            new(storage, 0, storage.Length, (offset, bytes, write) =>
            {
                if (write)
                {
                    throw new VmFaultException("The metadata buffer is read-only.");
                }

                storage.AsSpan(offset, bytes.Length).CopyTo(bytes);
            });

        private (int Size, List<MemoryField> Fields) MemoryLayout(TypeReference type)
        {
            string key = TypeKey(type);
            var layouts = memoryLayouts.For(type);
            if (layouts.TryGetValue(key, out var layout))
            {
                return layout;
            }

            var fields = new List<MemoryField>();
            int size = Layout(type, 0, fieldAt: (field, member, offset, _, _) => fields.Add(new(field, member, offset))).Size;
            if (size > MaxBlockBytes)
            {
                throw new VmLimitException("Guest value exceeds the byte budget.");
            }

            return layouts[key] = (size, fields);
        }

        internal int MemoryFieldOffset(TypeReference owner, string name)
        {
            if (ManagedTupleLayout(owner, transferable: true) is { } tuple)
            {
                int index = ManagedBcl.TupleFieldIndex(name);
                if ((uint)index >= (uint)tuple.Fields.Length)
                {
                    throw new MissingFieldException(owner.FullName, name);
                }

                return tuple.Fields[index].Offset;
            }

            return MemoryLayout(owner).Fields.First(field => field.Field.Name == name).Offset;
        }

        internal object? ReadTupleStorageField(TypeReference type, int index, ReadOnlySpan<byte> bytes)
        {
            var field = ManagedTupleLayout(type, transferable: true)!.Fields[index];
            return Decode(bytes.Slice(field.Offset, field.Size), field.Type);
        }

        internal void WriteTupleStorageField(TypeReference type, int index, Span<byte> bytes, object? value)
        {
            var field = ManagedTupleLayout(type, transferable: true)!.Fields[index];
            Encode(value, field.Type).CopyTo(bytes.Slice(field.Offset, field.Size));
        }

        internal object? ReadTupleNullablePayload(TypeReference type, int index, ReadOnlySpan<byte> bytes)
        {
            var field = ManagedTupleLayout(type, transferable: true)!.Fields[index];
            var nullable = NullableStorageLayout(field.Type, transferable: true)!.Value;
            return DecodeNullablePayload(bytes.Slice(field.Offset, field.Size), nullable);
        }

        internal int MemorySize(TypeReference type)
        {
            if (!type.IsValueType || type is ByReferenceType or PointerType or FunctionPointerType ||
                type.MetadataType == MetadataType.TypedByReference)
            {
                throw new VmFaultException($"'{type}' has no transferable managed bytes.");
            }

            return MemoryLayout(type).Size;
        }

        internal VmPointer AsPointer(object? value)
        {
            if (value is VmPointer pointer)
            {
                return pointer;
            }

            if (value is not VmReference { ElementType: { } type } slot)
            {
                throw new VmFaultException("Expected a bounded guest address.");
            }

            if (slot.Pointer is { } backing)
            {
                return slot.IsReadOnly && !backing.ReadOnly ? backing with { ReadOnly = true } : backing;
            }
            if (NullableElement(type) != null)
            {
                throw new VmFaultException("A nullable value slot requires byte-backed storage for a byte address.");
            }
            // A variable-argument alias must still check the lifetime of its frame on byte access.
            if (slot is not GuestArgumentList.Address && slot.Owner is VmInlineBuffer inline && slot.Location is int element)
            {
                return inline.Pointer(element, slot.IsReadOnly);
            }

            if (slot is not GuestArgumentList.Address && slot.Owner is Array array && slot.Location is int index)
            {
                return ArrayPointer(array, ArrayElementType(array) ?? type, index, slot.IsReadOnly);
            }
            int size = MemorySize(type);
            return new VmPointer(slot, 0, size, (offset, bytes, write) =>
            {
                ChargeBlock(size);
                var raw = Encode(slot.Value, type);
                if (write)
                {
                    bytes.CopyTo(raw, offset);
                    slot.Value = Decode(raw, type);
                }
                else
                {
                    raw.AsSpan(offset, bytes.Length).CopyTo(bytes);
                }
            }) { ReadOnly = slot.IsReadOnly };
        }

        internal VmPointer ArrayPointer(Array array, TypeReference actual, int index, bool readOnly = false)
        {
            if (NullableElement(actual) != null)
            {
                throw new VmFaultException("Nullable array slots have no transferable bytes.");
            }

            int unit = MemorySize(actual);
            return new VmPointer(array, checked(index * unit), checked(unit * array.Length), (offset, bytes, write) =>
            {
                if (actual.IsPrimitive && array.GetType() != typeof(object[]))
                {
                    if (write)
                    {
                        Buffer.BlockCopy(bytes, 0, array, offset, bytes.Length);
                    }
                    else
                    {
                        Buffer.BlockCopy(array, offset, bytes, 0, bytes.Length);
                    }

                    return;
                }
                int used = 0;
                while (used < bytes.Length)
                {
                    int i = offset / unit, within = offset % unit, count = Math.Min(unit - within, bytes.Length - used);
                    ChargeBlock(unit);
                    var raw = Encode(array.GetValue(i), actual);
                    if (write)
                    {
                        bytes.AsSpan(used, count).CopyTo(raw.AsSpan(within));
                        array.SetValue(Decode(raw, actual), i);
                    }
                    else
                    {
                        raw.AsSpan(within, count).CopyTo(bytes.AsSpan(used));
                    }

                    offset += count;
                    used += count;
                }
            }) { ReadOnly = readOnly };
        }

        internal bool SameByteAddress(VmReference left, VmReference right)
        {
            VmPointer first, second;
            try
            {
                first = AsPointer(left);
                second = AsPointer(right);
            }
            catch (VmFaultException)
            {
                // Reference-bearing and other typed-only slots have no byte address.
                return false;
            }

            first.CheckAddress();
            second.CheckAddress();
            return first.SameRegion(second) && first.Offset == second.Offset;
        }

        internal nint ByteOffset(VmReference origin, VmReference target)
        {
            var first = AsPointer(origin);
            var second = AsPointer(target);
            first.CheckAddress();
            second.CheckAddress();
            if (!first.SameRegion(second))
            {
                throw new VmFaultException("Cannot measure an offset between unrelated guest addresses.");
            }

            return checked((nint)(second.Offset - first.Offset));
        }

        internal VmReference OnePast(VmReference address, TypeReference element)
        {
            // A one-element span can be made from a managed slot, which can carry
            // references even when it has no transferable byte representation.
            var next = address switch
            {
                ArrayDataReference data => data.Data.Advance(data, element, 1),
                { Owner: Array array, Location: int index } when ArrayElementType(array) is { } actual &&
                    (TypeKey(actual) == TypeKey(element) || !actual.IsValueType && !element.IsValueType && IsGuestAssignable(actual, element)) =>
                    new ArrayData(this, array, actual).Address(element, checked(index + 1), 0),
                { Owner: VmInlineBuffer buffer, Location: int index } => buffer.Address(checked(index + 1), allowEnd: true),
                _ => null
            };
            VmPointer Pointer() => (next != null ? AsPointer(next) : AsPointer(address).Add(MemorySize(element))).Restrict(0);
            return new(() => throw new IndexOutOfRangeException(), _ => throw new IndexOutOfRangeException(), element,
                next?.Owner ?? address, next?.Location ?? 1, Pointer, readOnly: address.IsReadOnly);
        }

        internal VmReference MemoryAddress(VmPointer pointer, TypeReference type, bool readOnly = false)
        {
            int size = MemorySize(type);
            if (readOnly && !pointer.ReadOnly)
            {
                pointer = pointer with { ReadOnly = true };
            }

            object location = pointer.Offset;
            if (pointer.Owner is Array array && ArrayElementType(array) is { } element)
            {
                int stride = MemorySize(element);
                if (pointer.Offset >= 0 && pointer.Offset <= pointer.Length && pointer.Offset % stride == 0)
                    location = (int)(pointer.Offset / stride);
            }

            Func<object?>? readNullablePayload = NullableStorageLayout(type, transferable: true) is { } nullable
                ? () => MemoryAddress(pointer.Add(nullable.ValueOffset), nullable.Element).Value : null;

            return new(() =>
            {
                if (size > 256) ChargeBlock(size);
                var bytes = new byte[size];
                pointer.Access(bytes, false);
                return Decode(bytes, type);
            }, value =>
            {
                if (size > 256) ChargeBlock(size);
                pointer.Access(Encode(value, type), true);
            }, type, pointer.Owner, location, () => pointer, readOnly: pointer.ReadOnly, readNullablePayload: readNullablePayload);
        }

        private static bool IsFrameworkStorage(TypeReference type, string name) =>
            type.MetadataType == MetadataType.ValueType && type.FullName == name && ManagedBcl.ScalarPlatformType(type);

        private static bool IsDecimalStorage(TypeReference type) => IsFrameworkStorage(type, "System.Decimal");

        private static (int Size, int Alignment) FrameworkStorageLayout(TypeReference type)
        {
            if (type.MetadataType != MetadataType.ValueType || !ManagedBcl.ScalarPlatformType(type))
            {
                return default;
            }

            return type.FullName switch
            {
                "System.Decimal" => (16, 8),
                "System.Half" => (sizeof(ushort), sizeof(ushort)),
                "System.Int128" or "System.UInt128" => (Unsafe.SizeOf<Int128>(), Int128Alignment),
                "System.Guid" => (16, 4),
                "System.DateTime" => (Unsafe.SizeOf<DateTime>(), DateTimeAlignment),
                "System.TimeSpan" => (8, 8),
                "System.DateTimeOffset" => (Unsafe.SizeOf<DateTimeOffset>(), DateOffsetAlignment),
                "System.Range" => (8, 4),
                "System.Index" or "System.Text.Rune" => (4, 4),
                _ => default
            };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AlignedDateTime { public byte Prefix; public DateTime Value; }

        [StructLayout(LayoutKind.Sequential)]
        private struct AlignedDateOffset { public byte Prefix; public DateTimeOffset Value; }

        [StructLayout(LayoutKind.Sequential)]
        private struct AlignedInt128 { public byte Prefix; public Int128 Value; }

        private static readonly int DateTimeAlignment = Unsafe.SizeOf<AlignedDateTime>() - Unsafe.SizeOf<DateTime>();
        private static readonly int DateOffsetAlignment = Unsafe.SizeOf<AlignedDateOffset>() - Unsafe.SizeOf<DateTimeOffset>();
        private static readonly int Int128Alignment = Unsafe.SizeOf<AlignedInt128>() - Unsafe.SizeOf<Int128>();

        internal byte[] Encode(object? value, TypeReference type)
        {
            var bytes = new byte[MemorySize(type)];
            if (value == null)
            {
                return bytes;
            }

            if (NullableStorageLayout(type, transferable: true) is { } nullable)
            {
                bytes[nullable.HasValueOffset] = 1;
                Encode(value, nullable.Element).CopyTo(bytes, nullable.ValueOffset);
                return bytes;
            }

            if (value is GuestEnum item)
            {
                value = item.Value;
            }

            if (value is ManagedBcl.GuestTuple tuple && TypeKey(tuple.Type) == TypeKey(type))
            {
                if (!tuple.CopyBytesTo(bytes))
                {
                    var fields = ManagedTupleLayout(type, transferable: true)!.Fields;
                    for (int i = 0; i < fields.Length; i++)
                    {
                        Encode(tuple.GetItem(i), fields[i].Type).CopyTo(bytes, fields[i].Offset);
                    }
                }

                return bytes;
            }

            if (value is GuestObject guest)
            {
                if (InlineShape(type) is { } inline && guest.InlineElements is { } entries)
                {
                    int unit = MemorySize(inline.Element);
                    ChargeBlock(bytes.Length);
                    for (int i = 0; i < entries.Length; i++)
                    {
                        Encode(entries.GetValue(i), inline.Element).CopyTo(bytes, i * unit);
                    }

                    return bytes;
                }
                if (guest.Bytes != null)
                {
                    return guest.Bytes.ToArray();
                }

                foreach (var member in MemoryLayout(type).Fields)
                {
                    if (guest.Fields.TryGetValue(member.Field, out var field))
                    {
                        Encode(field, member.Type).CopyTo(bytes, member.Offset);
                    }
                }
                return bytes;
            }
            if (value is Half half && IsFrameworkStorage(type, "System.Half"))
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, half.Bits);
#else
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, BitConverter.HalfToUInt16Bits(half));
#endif
                return bytes;
            }
            if (value is Int128 signed && IsFrameworkStorage(type, "System.Int128"))
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, signed.Low);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), signed.High);
#else
                BinaryPrimitives.WriteInt128LittleEndian(bytes, signed);
#endif
                return bytes;
            }
            if (value is UInt128 unsigned && IsFrameworkStorage(type, "System.UInt128"))
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, unsigned.Low);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), unsigned.High);
#else
                BinaryPrimitives.WriteUInt128LittleEndian(bytes, unsigned);
#endif
                return bytes;
            }
            if (IsDecimalStorage(type) && value is decimal number)
            {
                var raw = PortableHostBits.BitCast<decimal, DecimalBits>(number);
                BinaryPrimitives.WriteInt32LittleEndian(bytes, raw.Flags);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), raw.High);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), raw.Low);
                return bytes;
            }
            if (value is Guid guid && IsFrameworkStorage(type, "System.Guid"))
            {
                guid.TryWriteBytes(bytes);
                return bytes;
            }
            if (value is DateTime date && IsFrameworkStorage(type, "System.DateTime"))
            {
                // The high bits encode DateTimeKind and the ambiguous local time flag.
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, PortableHostBits.BitCast<DateTime, ulong>(date));
                return bytes;
            }
            if (value is DateTimeOffset && IsFrameworkStorage(type, "System.DateTimeOffset"))
            {
                // A by-value struct copy can discard padding under NativeAOT. Read the bytes
                // of the boxed VM slot in place, including padding modified by an aliased span.
                ref var dateOffset = ref Unsafe.Unbox<DateTimeOffset>(value);
                PortableHostBits.CopyInstanceBytes(ref dateOffset, bytes);
                return bytes;
            }
            if (value is TimeSpan duration && IsFrameworkStorage(type, "System.TimeSpan"))
            {
                BinaryPrimitives.WriteInt64LittleEndian(bytes, duration.Ticks);
                return bytes;
            }
            if (value is Index index && IsFrameworkStorage(type, "System.Index"))
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes, PortableHostBits.BitCast<Index, int>(index));
                return bytes;
            }
            if (value is Range range && IsFrameworkStorage(type, "System.Range"))
            {
                WriteIndex(bytes, range.Start);
                WriteIndex(bytes.AsSpan(4), range.End);
                return bytes;
            }
            if (value is Rune rune && IsFrameworkStorage(type, "System.Text.Rune"))
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes, rune.Value);
                return bytes;
            }
            long bits = value switch
            {
                float f => PortableBitConverter.SingleToInt32Bits(f),
                GuestArgumentHandle handle when ManagedBcl.IsArgumentHandle(type) => (long)handle.Cookie,
                double d => BitConverter.DoubleToInt64Bits(d),
                VmFunction or VmReference or VmPointer => throw new VmFaultException("Cannot serialize a managed address."),
                _ => Integral(value)
            };
            switch (bytes.Length)
            {
                case 1: bytes[0] = (byte)bits; break;
                case 2: BinaryPrimitives.WriteInt16LittleEndian(bytes, (short)bits); break;
                case 4: BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)bits); break;
                case 8: BinaryPrimitives.WriteInt64LittleEndian(bytes, bits); break;
                default: throw new VmFaultException($"Unmapped memory representation '{type}'.");
            }
            return bytes;

            static void WriteIndex(Span<byte> target, Index index) =>
                BinaryPrimitives.WriteInt32LittleEndian(target, PortableHostBits.BitCast<Index, int>(index));
        }

        internal object? Decode(ReadOnlySpan<byte> bytes, TypeReference type)
        {
            if (ManagedBcl.TupleFields(type) is { } tuple)
            {
                var layout = ManagedTupleLayout(type, transferable: true)!;
                return new ManagedBcl.GuestTuple(this, type, tuple, null, bytes[..layout.Size].ToArray());
            }
            if (NullableStorageLayout(type, transferable: true) is { } nullable)
            {
                return bytes[nullable.HasValueOffset] != 0 ? DecodeNullablePayload(bytes, nullable) : null;
            }
            if (IsFrameworkStorage(type, "System.Half"))
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                return Half.FromBits(BinaryPrimitives.ReadUInt16LittleEndian(bytes));
#else
                return BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(bytes));
#endif
            }
            if (IsFrameworkStorage(type, "System.Int128"))
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                return new Int128(BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes));
#else
                return BinaryPrimitives.ReadInt128LittleEndian(bytes);
#endif
            }
            if (IsFrameworkStorage(type, "System.UInt128"))
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                return new UInt128(BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes));
#else
                return BinaryPrimitives.ReadUInt128LittleEndian(bytes);
#endif
            }
            if (IsDecimalStorage(type))
            {
                // Byte writes may temporarily set reserved flag bits. Preserve those bits in the view.
                var raw = new DecimalBits(BinaryPrimitives.ReadInt32LittleEndian(bytes),
                    BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]));
                return PortableHostBits.BitCast<DecimalBits, decimal>(raw);
            }
            if (IsFrameworkStorage(type, "System.Guid"))
            {
                return PortableHostTextIO.NewGuid(bytes);
            }
            if (IsFrameworkStorage(type, "System.DateTimeOffset"))
            {
                object boxed = default(DateTimeOffset);
                ref var dateOffset = ref Unsafe.Unbox<DateTimeOffset>(boxed);
                PortableHostBits.ReplaceInstanceBytes(ref dateOffset, bytes);
                return boxed;
            }
            if (IsFrameworkStorage(type, "System.DateTime"))
            {
                return PortableHostBits.BitCast<ulong, DateTime>(BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            }
            if (IsFrameworkStorage(type, "System.TimeSpan"))
            {
                return new TimeSpan(BinaryPrimitives.ReadInt64LittleEndian(bytes));
            }
            if (IsFrameworkStorage(type, "System.Index"))
            {
                return ReadIndex(bytes);
            }
            if (IsFrameworkStorage(type, "System.Range"))
            {
                return new Range(ReadIndex(bytes), ReadIndex(bytes[4..]));
            }
            if (IsFrameworkStorage(type, "System.Text.Rune"))
            {
                int rawRune = BinaryPrimitives.ReadInt32LittleEndian(bytes);
#if NETSTANDARD2_0
                // Memory reads preserve all raw bits, even a guest-written invalid scalar.
                return Unsafe.As<int, Rune>(ref rawRune);
#else
                return PortableHostBits.BitCast<int, Rune>(rawRune);
#endif
            }
            if (InlineShape(type) is { } inline)
            {
                int unit = MemorySize(inline.Element);
                ChargeBlock(bytes.Length);
                var value = new GuestObject(type, true);
                var entries = InlineStorage(value, inline);
                for (int i = 0; i < entries.Length; i++)
                {
                    entries.SetValue(Decode(bytes.Slice(i * unit, unit), inline.Element), i);
                }

                return value;
            }
            if (FindGuestType(type) is { IsEnum: false, IsValueType: true })
            {
                return new GuestObject(type, true) { Bytes = bytes.ToArray() };
            }

            long bits = bytes.Length switch
            {
                1 => bytes[0],
                2 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
                4 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
                8 => BinaryPrimitives.ReadInt64LittleEndian(bytes),
                _ => throw new VmFaultException($"Unmapped memory representation '{type}'.")
            };
            return type.MetadataType switch
            {
                MetadataType.ValueType when ManagedBcl.IsArgumentHandle(type) => new GuestArgumentHandle((nint)bits),
                MetadataType.Single => PortableBitConverter.Int32BitsToSingle((int)bits),
                MetadataType.Double => BitConverter.Int64BitsToDouble(bits),
                _ => ConvertValue(bits, type, GenericContext.Empty)
            };

            static Index ReadIndex(ReadOnlySpan<byte> raw) => PortableHostBits.BitCast<int, Index>(BinaryPrimitives.ReadInt32LittleEndian(raw));
        }

        private object? DecodeNullablePayload(ReadOnlySpan<byte> bytes, NullableLayout nullable) =>
            Decode(bytes.Slice(nullable.ValueOffset, MemorySize(nullable.Element)), nullable.Element);
    }
}
