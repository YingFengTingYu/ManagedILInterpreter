using System.Buffers.Binary;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed class GuestEnum(TypeReference type, TypeDefinition definition, object value)
    {
        public TypeReference Type { get; } = type;
        public TypeDefinition Definition { get; } = definition;
        public object Value { get; internal set; } = value;
        public override bool Equals(object? other) => other is GuestEnum item &&
            ManagedVm.TypeKey(Type) == ManagedVm.TypeKey(item.Type) && Value.Equals(item.Value);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => ManagedBcl.EnumText(Definition, Value, null);
    }

    internal partial class ManagedVm
    {
        // isinst preserves enum identity. The CLR's unbox additionally accepts a
        // non-nullable enum or primitive with exactly the same underlying type.
        internal bool CanUnbox(object value, TypeReference type)
        {
            if (IsInstance(value, type, GenericContext.Empty))
            {
                return true;
            }
            if (NullableElement(type) is not null)
            {
                return false;
            }
            var enumTarget = FindGuestType(type);
            if (enumTarget?.IsEnum != true && value is not GuestEnum)
            {
                return false;
            }
            var storage = enumTarget?.IsEnum == true ? EnumStorage(enumTarget) : type;
            return ManagedBcl.IsInstance(value is GuestEnum item ? item.Value : value, storage);
        }

        internal int IntegerArrayElementSize(TypeReference element)
        {
            var storage = FindGuestType(element) is { IsEnum: true } definition ? EnumStorage(definition) : element;
            return IntegerStorageSize(storage);
        }

        private static int IntegerStorageSize(TypeReference storage) => storage.MetadataType switch
        {
            MetadataType.Byte or MetadataType.SByte => 1,
            MetadataType.Int16 or MetadataType.UInt16 => 2,
            MetadataType.Int32 or MetadataType.UInt32 => 4,
            MetadataType.Int64 or MetadataType.UInt64 => 8,
            _ => 0
        };

        internal bool CopyEnumArray(Array src, int start, TypeReference? srcType, Array dst, int end,
            TypeReference? dstType, int length)
        {
            if (srcType is null || dstType is null)
            {
                return false;
            }

            var srcEnum = FindGuestType(srcType);
            var dstEnum = FindGuestType(dstType);
            if (srcEnum?.IsEnum != true && dstEnum?.IsEnum != true)
            {
                return false;
            }

            // Array.Copy widens primitive elements, including an enum's underlying
            // type. Use actual primitive vectors for that conversion on every CLR.
            var srcNumber = srcEnum?.IsEnum == true ? EnumStorage(srcEnum) : srcType;
            var dstNumber = dstEnum?.IsEnum == true ? EnumStorage(dstEnum) : dstType;
            if (!srcNumber.IsPrimitive || !dstNumber.IsPrimitive)
            {
                return false;
            }

            var from = NewArray(srcNumber, GenericContext.Empty, 1);
            var to = NewArray(dstNumber, GenericContext.Empty, 1);
            Array.Copy(from, to, 0);
            for (int i = 0; i < length; i++)
            {
                Tick();
                int offset = ReferenceEquals(src, dst) && start < end ? length - 1 - i : i;
                var value = src.GetValue(start + offset);
                from.SetValue(value is GuestEnum item ? item.Value : value, 0);
                Array.Copy(from, to, 1);
                dst.SetValue(ConvertValue(to.GetValue(0), dstType, GenericContext.Empty), end + offset);
            }
            return true;
        }

        internal bool InitializeEnumArray(Array array, byte[] bytes)
        {
            if (ArrayElementType(array) is not { } element)
            {
                return false;
            }

            var guest = FindGuestType(element);
            if ((guest ?? ManagedBcl.FrameworkTypeDefinition(element)) is not { IsEnum: true } definition)
            {
                return false;
            }

            var storage = EnumStorage(definition);
            int size = IntegerStorageSize(storage);
            if (size == 0 || array.Length > bytes.Length / size)
            {
                throw new ArgumentException("Invalid enum array initialization data.");
            }
            for (int i = 0; i < array.Length; i++)
            {
                Tick();
                var data = bytes.AsSpan(i * size, size);
                long bits = size switch
                {
                    1 => data[0],
                    2 => BinaryPrimitives.ReadInt16LittleEndian(data),
                    4 => BinaryPrimitives.ReadInt32LittleEndian(data),
                    _ => BinaryPrimitives.ReadInt64LittleEndian(data)
                };
                array.SetValue(ConvertValue(bits, guest == null ? storage : element, GenericContext.Empty), i);
            }
            return true;
        }
    }
}
