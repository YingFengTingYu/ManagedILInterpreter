using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
#if !NETSTANDARD2_0
        private static object? BinaryInterface<T>(string contract, string name, object?[] args)
            where T : struct, IBinaryNumber<T>
        {
            T Arg(int index) => NumberArgument<T>(args[index]);

            return (contract, name) switch
            {
                ("IBinaryNumber`1", "get_AllBitsSet") => T.AllBitsSet,
                ("IBinaryNumber`1", "IsPow2") => T.IsPow2(Arg(0)),
                ("IBinaryNumber`1", "Log2") => T.Log2(Arg(0)),
                ("IBitwiseOperators`3", "op_BitwiseAnd") => Arg(0) & Arg(1),
                ("IBitwiseOperators`3", "op_BitwiseOr") => Arg(0) | Arg(1),
                ("IBitwiseOperators`3", "op_ExclusiveOr") => Arg(0) ^ Arg(1),
                ("IBitwiseOperators`3", "op_OnesComplement") => ~Arg(0),
                _ => null
            };
        }

        private static object? BinaryIntegerInterface<T>(ManagedVm vm, string contract, MethodReference method, object?[] args)
            where T : struct, IBinaryInteger<T>, IMinMaxValue<T> => contract == "IMinMaxValue`1" ?
                MinMaxValue<T>(method.Name) : BinaryIntegerInterfaceCore<T>(vm, contract, method, args);

        private static object? BinaryIntegerInterfaceCore<T>(ManagedVm vm, string contract, MethodReference method, object?[] args)
            where T : struct, IBinaryInteger<T>
        {
            T Arg(int index) => NumberArgument<T>(args[index]);
            object Tuple((T Quotient, T Remainder) pair) => NumericPair(vm, method.ReturnType, pair);

            return (contract, method.Name) switch
            {
                ("IBinaryInteger`1", "DivRem") => Tuple(T.DivRem(Arg(0), Arg(1))),
                ("IBinaryInteger`1", "LeadingZeroCount") => T.LeadingZeroCount(Arg(0)),
                ("IBinaryInteger`1", "TrailingZeroCount") => T.TrailingZeroCount(Arg(0)),
                ("IBinaryInteger`1", "PopCount") => T.PopCount(Arg(0)),
                ("IBinaryInteger`1", "RotateLeft") => T.RotateLeft(Arg(0), (int)args[1]!),
                ("IBinaryInteger`1", "RotateRight") => T.RotateRight(Arg(0), (int)args[1]!),
                ("IBinaryInteger`1", "ReadBigEndian" or "ReadLittleEndian" or "TryReadBigEndian" or "TryReadLittleEndian") =>
                    ReadBinaryInteger<T>(vm, method, args),
                ("IShiftOperators`3", "op_LeftShift") => Arg(0) << (int)args[1]!,
                ("IShiftOperators`3", "op_RightShift") => Arg(0) >> (int)args[1]!,
                ("IShiftOperators`3", "op_UnsignedRightShift") => Arg(0) >>> (int)args[1]!,
                ("IBinaryNumber`1" or "IBitwiseOperators`3", var name) => BinaryInterface<T>(contract, name, args),
                _ => NumberInterface<T>(vm, contract, method, args)
            };
        }

        private static object ReadBinaryInteger<T>(ManagedVm vm, MethodReference method, object?[] args)
            where T : struct, IBinaryInteger<T>
        {
            bool big = method.Name is "ReadBigEndian" or "TryReadBigEndian";
            var source = method.Parameters[0].ParameterType;
            if (source is ArrayType)
            {
                var bytes = (byte[]?)args[0];
                if (args.Length == 3)
                {
                    int index = (int)args[1]!;
                    if (bytes != null && (uint)index <= (uint)bytes.Length)
                    {
                        ChargeReadBinaryInteger<T>(vm, bytes.Length - index, fromArray: true);
                    }
                    return big ? T.ReadBigEndian(bytes!, index, (bool)args[2]!) :
                                 T.ReadLittleEndian(bytes!, index, (bool)args[2]!);
                }

                if (bytes != null) ChargeReadBinaryInteger<T>(vm, bytes.Length, fromArray: true);
                return big ? T.ReadBigEndian(bytes!, (bool)args[1]!) : T.ReadLittleEndian(bytes!, (bool)args[1]!);
            }

            if (args[0] is not BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } span || !Matches(span.Type, source))
            {
                throw new VmFaultException("Expected a matching byte span for a binary integer interface call.");
            }

            ChargeReadBinaryInteger<T>(vm, span.Length, fromArray: false);
            var input = SpanInput<byte>(vm, span).AsSpan();
            bool unsigned = (bool)args[1]!;
            if (args.Length == 2)
            {
                return big ? T.ReadBigEndian(input, unsigned) : T.ReadLittleEndian(input, unsigned);
            }

            bool success = big ? T.TryReadBigEndian(input, unsigned, out T number) : T.TryReadLittleEndian(input, unsigned, out number);
            (args[2] as VmReference ?? throw new NullReferenceException()).Value = number;
            return success;
        }

        private static void ChargeReadBinaryInteger<T>(ManagedVm vm, int bytes, bool fromArray) where T : struct, IBinaryInteger<T>
        {
            if (typeof(T) == typeof(BigInteger)) ChargeBigInteger(vm, 8L * bytes, bytes);
            else if (fromArray) vm.ChargeBlock(bytes);
        }

#endif

        private static GuestTuple NumericPair<T>(ManagedVm vm, TypeReference type, (T, T) pair) where T : struct =>
            new(vm, type, TupleFields(type)!, [pair.Item1, pair.Item2]);

        private static bool TryWideBinaryIntegerInstance(ManagedVm vm, MethodReference method, object? target,
            object?[] args, out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method.HasGenericParameters || method is MethodSpecification || method.Parameters.Count != args.Length ||
                method.DeclaringType is not GenericInstanceType { GenericArguments.Count: 1 } contract ||
                OpenName(contract) != "System.Numerics.IBinaryInteger`1" || !IsNumericInterface(contract))
            {
                return false;
            }

            result = (NumericScalar(contract.GenericArguments[0]), target) switch
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                ("System.Int128", PortableInt128 value) =>
                    PortableWideIntegerInstance(vm, method, value.High, value.Low, signed: true, args),
                ("System.UInt128", PortableUInt128 value) =>
                    PortableWideIntegerInstance(vm, method, value.High, value.Low, signed: false, args),
#else
                ("System.Int128", Int128 value) => BinaryIntegerInstance(vm, method, value, args),
                ("System.UInt128", UInt128 value) => BinaryIntegerInstance(vm, method, value, args),
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BIGINT
                (BigIntegerName, BigInteger value) => PortableBigIntegerInstance(vm, method, value, args),
#else
                (BigIntegerName, BigInteger value) => BinaryIntegerInstance(vm, method, value, args),
#endif
                _ => null
            };
            return result != null;
        }

#if !NETSTANDARD2_0
        private static object? BinaryIntegerInstance<T>(ManagedVm vm, MethodReference method, T value, object?[] args)
            where T : struct, IBinaryInteger<T>
        {
            if (value is BigInteger bigNumber) ChargeBigIntegerValue(vm, bigNumber);
            bool intResult = CapabilityType(method.ReturnType, "System.Int32");
            if (intResult && args.Length == 0)
            {
                return method.Name switch
                {
                    "GetByteCount" => value.GetByteCount(),
                    "GetShortestBitLength" => value.GetShortestBitLength(),
                    _ => null
                };
            }

            bool tryWrite = method.Name is "TryWriteBigEndian" or "TryWriteLittleEndian";
            bool big = method.Name is "TryWriteBigEndian" or "WriteBigEndian";
            if (!tryWrite && (!intResult || method.Name is not ("WriteBigEndian" or "WriteLittleEndian")) ||
                tryWrite && !CapabilityType(method.ReturnType, "System.Boolean") || args.Length is < 1 or > 2)
            {
                return null;
            }

            var destination = method.Parameters[0].ParameterType;
            if (!tryWrite && destination is ArrayType { IsVector: true } bytes && CapabilityType(bytes.ElementType, "System.Byte"))
            {
                var array = (byte[]?)args[0];
                if (args.Length == 1)
                {
                    return big ? value.WriteBigEndian(array!) : value.WriteLittleEndian(array!);
                }
                return CapabilityType(method.Parameters[1].ParameterType, "System.Int32") ? big ?
                    value.WriteBigEndian(array!, (int)args[1]!) : value.WriteLittleEndian(array!, (int)args[1]!) : null;
            }

            if (args[0] is not BclSpan { ReadOnly: false } span || !CapabilityType(span.Element, "System.Byte") ||
                !Matches(span.Type, destination) || tryWrite != (args.Length == 2) ||
                tryWrite && (method.Parameters[1].ParameterType is not ByReferenceType countType ||
                    !CapabilityType(countType.ElementType, "System.Int32") || args[1] is not (VmReference or null)))
            {
                return null;
            }

            // Limit temporary storage to the value's encoded width and avoid large host stack allocations.
            int length = Math.Min(span.Length, value.GetByteCount());
            Span<byte> buffer = length <= 256 ? stackalloc byte[length] : new byte[length];
            int written;
            bool success = true;
            if (tryWrite)
            {
                success = big ? value.TryWriteBigEndian(buffer, out written) : value.TryWriteLittleEndian(buffer, out written);
            }
            else
            {
                written = big ? value.WriteBigEndian(buffer) : value.WriteLittleEndian(buffer);
            }
            for (int i = 0; i < written; i++)
            {
                vm.Tick();
                span.Address(vm, i).Value = buffer[i];
            }
            if (tryWrite)
            {
                ((VmReference?)args[1] ?? throw new NullReferenceException()).Value = written;
                return success;
            }
            return written;
        }
#endif
    }
}
