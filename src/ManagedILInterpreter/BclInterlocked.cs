using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsInterlocked(MethodReference method)
        {
            if (method.HasThis || method.DeclaringType.FullName != "System.Threading.Interlocked")
            {
                return false;
            }

            if (method.Name == "MemoryBarrier")
            {
                return method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.Void;
            }

            if (method.Parameters.Count == 0 || method.Parameters[0].ParameterType is not ByReferenceType location ||
                            !Matches(location.ElementType, method.ReturnType) ||
                            method.Parameters.Skip(1).Any(p => !Matches(p.ParameterType, location.ElementType)))
            {
                return false;
            }

            var kind = location.ElementType.MetadataType;
            var wideInteger = kind is MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Int64 or MetadataType.UInt64;
            var exchange = method is GenericInstanceMethod { GenericArguments.Count: 1 } || wideInteger ||
                kind is MetadataType.Byte or MetadataType.SByte or MetadataType.Int16 or MetadataType.UInt16 or
                    MetadataType.Single or MetadataType.Double or MetadataType.IntPtr or MetadataType.UIntPtr or MetadataType.Object;
            return (method.Name, method.Parameters.Count) switch
            {
                ("Exchange", 2) or ("CompareExchange", 3) => exchange,
                ("Read", 1) => kind is MetadataType.Int64 or MetadataType.UInt64,
                ("Add" or "And" or "Or", 2) or ("Increment" or "Decrement", 1) => wideInteger,
                _ => false
            };
        }

        // The host serializes calls into its VM. Managed addresses cannot cross the game boundary.
        private static object? InterlockedCall(ManagedVm vm, MethodReference method, object?[] args)
        {
            if (method.Name == "MemoryBarrier") { Thread.MemoryBarrier(); return null; }
            if (args[0] is not VmReference location)
            {
                throw new NullReferenceException();
            }

            var old = location.Value;
            var type = ((ByReferenceType)method.Parameters[0].ParameterType).ElementType;
            if (method.Name is "Exchange" or "CompareExchange")
            {
                if (type.IsValueType && type.MetadataType == MetadataType.ValueType && old is not GuestEnum)
                {
                    throw new NotSupportedException($"Interlocked cannot exchange '{type.FullName}'.");
                }

                if (method.Name == "Exchange" || AtomicEquals(old, args[2], type))
                {
                    location.Value = args[1];
                }

                return old;
            }
            if (method.Name == "Read")
            {
                return old;
            }

            ulong current = AtomicBits(old);
            ulong operand = method.Name switch { "Increment" => 1, "Decrement" => ulong.MaxValue, _ => AtomicBits(args[1]) };
            ulong updated = method.Name switch { "And" => current & operand, "Or" => current | operand, _ => unchecked(current + operand) };
            var value = vm.ConvertValue(updated, type, GenericContext.Empty);
            location.Value = value;
            return method.Name is "And" or "Or" ? old : value;
        }

        private static ulong AtomicBits(object? value) => value switch
        {
            uint u => u,
            ulong u => u,
            int i => unchecked((ulong)i),
            long l => unchecked((ulong)l),
            _ => throw new VmFaultException("Expected an integral interlocked operand.")
        };

        private static bool AtomicEquals(object? left, object? right, TypeReference type) => (left, right) switch
        {
            (float a, float b) => PortableBitConverter.SingleToInt32Bits(a) == PortableBitConverter.SingleToInt32Bits(b),
            (double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b),
            _ => type.IsValueType ? Equals(left, right) : ReferenceEquals(left, right)
        };
    }
}
