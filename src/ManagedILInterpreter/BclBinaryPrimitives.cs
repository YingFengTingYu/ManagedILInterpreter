using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryBinarySpan(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.DeclaringType.FullName is not ("System.Buffers.Binary.BinaryPrimitives" or "System.BitConverter") ||
                method.HasThis || !ValidScalarSignature(method) || args.Length is < 1 or > 2 ||
                args[0] is not BclSpan span || !Matches(method.Parameters[0].ParameterType, span.Type))
            {
                return false;
            }
            if (method.DeclaringType.FullName == "System.BitConverter")
            {
                return TryBitConverterSpan(vm, method, args, span, out result);
            }
            if (method.Name == "ReverseEndianness")
            {
                return TryReverseEndianness(vm, method, args, span);
            }
            if (span.Element.MetadataType != MetadataType.Byte)
            {
                return false;
            }

            var name = method.Name.AsSpan();
            bool attempt = name.StartsWith("Try", StringComparison.Ordinal);
            if (attempt)
            {
                name = name[3..];
            }

            bool write = name.StartsWith("Write", StringComparison.Ordinal);
            if (!write && !name.StartsWith("Read", StringComparison.Ordinal))
            {
                return false;
            }

            name = name[(write ? 5 : 4)..];
            bool big = name.EndsWith("BigEndian", StringComparison.Ordinal);
            if (!big && !name.EndsWith("LittleEndian", StringComparison.Ordinal))
            {
                return false;
            }

            name = name[..^(big ? 9 : 12)];
            if (span.ReadOnly == write || args.Length != (write || attempt ? 2 : 1) ||
                attempt && method.ReturnType.MetadataType != MetadataType.Boolean ||
                write && !attempt && method.ReturnType.MetadataType != MetadataType.Void)
            {
                return false;
            }

            TypeReference scalar;
            if (attempt && !write)
            {
                if (method.Parameters[1].ParameterType is not ByReferenceType output)
                {
                    return false;
                }

                scalar = output.ElementType;
            }
            else
            {
                scalar = write ? method.Parameters[1].ParameterType : method.ReturnType;
            }
            if (!(IsEndianInteger(scalar) || scalar.MetadataType is MetadataType.Single or MetadataType.Double ||
                scalar.FullName == "System.Half") || !name.SequenceEqual(scalar.Name) || !ScalarPlatformType(scalar))
            {
                return false;
            }

            VmReference? destination = null;
            if (!write && attempt)
            {
                if (args[1] is not VmReference { ElementType: { } type } slot || !Matches(type, scalar))
                {
                    throw new VmFaultException("Expected a typed guest output reference for BinaryPrimitives.");
                }
                destination = slot;
            }

            if (span.Length < vm.MemorySize(scalar))
            {
                if (!attempt) throw new ArgumentOutOfRangeException("length");
                if (destination != null) destination.Value = vm.Default(scalar, GenericContext.Empty);
                result = false;
                return true;
            }
            result = TransferScalarBytes(vm, span, scalar, write, write ? args[1] : null, big);
            if (destination != null) destination.Value = result;
            if (attempt) result = true;
            return true;
        }

        private static bool TryBitConverterSpan(ManagedVm vm, MethodReference method, object?[] args, BclSpan span, out object? result)
        {
            result = null;
            if (span.Element.MetadataType != MetadataType.Byte) return false;

            bool write = method.Name == "TryWriteBytes";
            if (write ? span.ReadOnly || args.Length != 2 || method.ReturnType.MetadataType != MetadataType.Boolean :
                !span.ReadOnly || args.Length != 1 || !method.Name.StartsWith("To", StringComparison.Ordinal))
            {
                return false;
            }
            var scalar = write ? method.Parameters[1].ParameterType : method.ReturnType;
            if ((!write && !method.Name.AsSpan(2).SequenceEqual(scalar.Name)) || !ScalarPlatformType(scalar) ||
                scalar.MetadataType is not (MetadataType.Boolean or MetadataType.Char or MetadataType.Int16 or MetadataType.UInt16 or
                    MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Single or MetadataType.Double)
                    && scalar.FullName is not ("System.Half" or "System.Int128" or "System.UInt128"))
            {
                return false;
            }
            if (span.Length < vm.MemorySize(scalar))
            {
                if (!write) throw new ArgumentOutOfRangeException("value");
                result = false;
                return true;
            }
            result = TransferScalarBytes(vm, span, scalar, write, write ? args[1] : null, big: !BitConverter.IsLittleEndian);
            if (write) result = true;
            return true;
        }

        private static object? TransferScalarBytes(ManagedVm vm, BclSpan span, TypeReference scalar, bool write, object? value, bool big)
        {
            // Encode and Decode use the VM's fixed little-endian scalar representation.
            var bytes = write ? vm.Encode(value, scalar) : new byte[vm.MemorySize(scalar)];
            int width = bytes.Length;
            for (int i = 0; i < width; i++)
            {
                var address = span.Address(vm, i);
                int position = big ? width - i - 1 : i;
                if (write)
                {
                    address.Value = bytes[position];
                }
                else
                {
                    bytes[position] = (byte)address.Value!;
                }
            }
            return write ? null : vm.Decode(bytes, scalar);
        }

        private static bool IsEndianInteger(TypeReference type) => type.MetadataType is
            MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32 or
            MetadataType.Int64 or MetadataType.UInt64 or MetadataType.IntPtr or MetadataType.UIntPtr ||
            type.FullName is "System.Int128" or "System.UInt128";

        private static bool TryReverseEndianness(ManagedVm vm, MethodReference method, object?[] args, BclSpan source)
        {
            if (!source.ReadOnly || args.Length != 2 || args[1] is not BclSpan { ReadOnly: false } destination ||
                method.ReturnType.MetadataType != MetadataType.Void || !Matches(method.Parameters[1].ParameterType, destination.Type) ||
                !Matches(source.Element, destination.Element) || !IsEndianInteger(source.Element) || !ScalarPlatformType(source.Element))
            {
                return false;
            }
            if (destination.Length < source.Length) throw new ArgumentException("Destination is too short.", "destination");
            if (source.Length == 0) return true;

            int width = vm.MemorySize(source.Element);
            var from = vm.AsPointer(source.Address(vm, 0));
            var to = vm.AsPointer(destination.Address(vm, 0));
            long offset = to.Offset - from.Offset;
            bool overlaps = from.SameRegion(to) && offset < (long)source.Length * width && -offset < (long)destination.Length * width;
            if (overlaps && offset % width != 0) throw new ArgumentException("Overlapping spans have mismatching alignment.");

            for (int n = 0; n < source.Length; n++)
            {
                vm.Tick();
                int index = overlaps && offset > 0 ? source.Length - 1 - n : n;
                var bytes = vm.Encode(source.Address(vm, index).Value, source.Element);
                Array.Reverse(bytes);
                destination.Address(vm, index).Value = vm.Decode(bytes, source.Element);
            }
            return true;
        }
    }
}
