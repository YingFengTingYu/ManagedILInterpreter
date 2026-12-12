using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // Call sites are verified against the framework catalog before binding. Each scalar
        // closes the host's generic constraints statically, including explicit implementations.
        internal static bool TryFrameworkStaticInterface(ManagedVm vm, TypeReference implementation, MethodReference method,
            object?[] args, out object? result)
        {
            result = null;
            if (method.HasThis || method.ExplicitThis || method.Parameters.Count != args.Length ||
                method.DeclaringType is not GenericInstanceType contract || !IsNumericInterface(contract) ||
                contract.GenericArguments.Count == 0 || !Matches(implementation, contract.GenericArguments[0]))
            {
                return false;
            }

            string name = contract.ElementType.Name;
            if (!NumericInterfaceArguments(contract, implementation, name) || implementation.FullName == BigIntegerName &&
                contract.GenericArguments.Any(type => type.FullName == BigIntegerName && !IsBigIntegerType(type)))
            {
                return false;
            }

            result = NumericInterfaceOperation(vm, NumericScalar(implementation), name, method, args);
            return result != null;
        }

        private static object? NumericInterfaceOperation(ManagedVm vm, string? scalar, string name, MethodReference method, object?[] args)
        {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_PRIMITIVE
            if (PortablePrimitiveInteger.TryGet(scalar, out var integer))
            {
                if (name == "IBinaryInteger`1" && method.Name is "ReadBigEndian" or "ReadLittleEndian" or "TryReadBigEndian" or "TryReadLittleEndian")
                    return ReadPortablePrimitiveInteger(vm, method, args, integer);
                if (name == "INumberBase`1" && method.Name is "CreateChecked" or "CreateSaturating" or "CreateTruncating")
                    return CreatePortablePrimitive(vm, integer, method, args[0]);
                if (name is "IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1" &&
                    method.Name is "Parse" or "TryParse")
                    return ParsePortablePrimitive(vm, integer, name, method, args);
                object? value = integer.Invoke(name, method.Name, args);
                if (value is PortablePrimitiveInteger.Pair pair)
                    return new GuestTuple(vm, method.ReturnType, TupleFields(method.ReturnType)!, [pair.Quotient, pair.Remainder]);
                if (value != null) return value;
            }
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_DECIMAL
            if (scalar == "System.Decimal")
                return PortableDecimalInterface(vm, name, method, args);
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FLOAT_PARSING
            if (scalar is "System.Half" or "System.Single" or "System.Double" &&
                name is "IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1" &&
                method.Name is "Parse" or "TryParse")
                return ParsePortableFloatInterface(vm, scalar, name, method, args);
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_IEEE
            if (scalar is "System.Half" or "System.Single" or "System.Double")
                return PortableIeeeInterface(vm, scalar, name, method, args);
#endif
            return scalar switch
            {
#if !NETSTANDARD2_0
                "System.Byte" => BinaryIntegerInterface<byte>(vm, name, method, args),
                "System.SByte" => BinaryIntegerInterface<sbyte>(vm, name, method, args),
                "System.Char" => BinaryIntegerInterface<char>(vm, name, method, args),
                "System.Int16" => BinaryIntegerInterface<short>(vm, name, method, args),
                "System.UInt16" => BinaryIntegerInterface<ushort>(vm, name, method, args),
                "System.Int32" => BinaryIntegerInterface<int>(vm, name, method, args),
                "System.UInt32" => BinaryIntegerInterface<uint>(vm, name, method, args),
                "System.Int64" => BinaryIntegerInterface<long>(vm, name, method, args),
                "System.UInt64" => BinaryIntegerInterface<ulong>(vm, name, method, args),
                "System.IntPtr" => BinaryIntegerInterface<nint>(vm, name, method, args),
                "System.UIntPtr" => BinaryIntegerInterface<nuint>(vm, name, method, args),
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                "System.Int128" => PortableSignedIntegerInterface(vm, name, method, args),
                "System.UInt128" => PortableUnsignedIntegerInterface(vm, name, method, args),
#else
#if MANAGEDIL_PORTABLE_INT128
                "System.Int128" when name == "IAdditionOperators`3" &&
                    method.Name is "op_Addition" or "op_CheckedAddition" =>
                    AddPortableInt128(NumberArgument<Int128>(args[0]), NumberArgument<Int128>(args[1]),
                        method.Name == "op_CheckedAddition"),
#endif
                "System.Int128" => BinaryIntegerInterface<Int128>(vm, name, method, args),
                "System.UInt128" => BinaryIntegerInterface<UInt128>(vm, name, method, args),
#endif
#if !NETSTANDARD2_0
                "System.Half" => Ieee754Interface<Half>(vm, name, method, args),
                "System.Single" => Ieee754Interface<float>(vm, name, method, args),
                "System.Double" => Ieee754Interface<double>(vm, name, method, args),
                "System.Decimal" => FloatingPointInterface<decimal>(vm, name, method, args),
#endif
                BigIntegerName => BigIntegerInterface(vm, name, method, args),
                _ => null
            };
        }

        private static object ParsePortablePrimitive(ManagedVm vm, PortablePrimitiveInteger integer, string contract,
            MethodReference method, object?[] args)
        {
            bool hasStyles = contract == "INumberBase`1";
            System.Globalization.NumberStyles? styles = hasStyles ? (System.Globalization.NumberStyles)(int)args[1]! : null;
            bool attempt = method.Name == "TryParse";
            var provider = NumberFormatProvider(vm, method.Module, args[hasStyles ? 2 : 1]);
            return ParsePortablePrimitiveValue(vm, integer, method.Parameters[0].ParameterType, args[0], styles, provider, attempt,
                attempt ? (VmReference?)args[^1] : null);
        }

        private static object ParsePortablePrimitiveValue(ManagedVm vm, PortablePrimitiveInteger integer, TypeReference source, object? input,
            System.Globalization.NumberStyles? styles, IFormatProvider provider, bool attempt, VmReference? destination)
        {
            object value;
            bool success;
            switch (input)
            {
                case string or null when source.MetadataType == MetadataType.String:
                    var text = (string?)input;
                    if (text != null)
                    {
                        vm.ChargeBlock(text.Length);
                        text = (string)vm.PublishString(text)!;
                    }
                    success = integer.ParseText(text, styles, provider, attempt, out value);
                    break;
                case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Char } chars when Matches(chars.Type, source):
                    success = integer.ParseText(new string(SpanInput<char>(vm, chars)), styles, provider, attempt, out value);
                    break;
                case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } bytes when Matches(bytes.Type, source):
                    success = integer.ParseUtf8(SpanInput<byte>(vm, bytes), styles, provider, attempt, out value);
                    break;
                default: throw new VmFaultException("Expected text matching the numeric parse interface.");
            }
            if (!attempt) return value;
            (destination ?? throw new NullReferenceException()).Value = value;
            return success;
        }

        private static object? CreatePortablePrimitive(ManagedVm vm, PortablePrimitiveInteger target,
            MethodReference method, object? argument)
        {
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } generic)
                return null;
            var source = generic.GenericArguments[0];
            if (vm.FindGuestType(source) != null)
                return CreateNumberFromGuest(vm, method, source, argument);

            string? scalar = NumericScalar(source);
            if (argument is BigInteger big && scalar == BigIntegerName)
                ChargeBigIntegerValue(vm, big);
            return target.Create(scalar, method.Name, PortableScalarInput(scalar, argument));
        }

        private static object? PortableScalarInput(string? scalar, object? argument)
        {
#if !NETSTANDARD2_0
            if (scalar == "System.Int128" && argument is Int128 signed)
                argument = new PortableInt128(unchecked((ulong)(signed >> 64)), unchecked((ulong)signed));
            if (scalar == "System.UInt128" && argument is UInt128 unsigned)
                argument = new PortableUInt128((ulong)(unsigned >> 64), unchecked((ulong)unsigned));
            if (scalar == "System.Half" && argument is Half half)
                argument = PortableHalf.FromBits(BitConverter.HalfToUInt16Bits(half));
#endif
            return argument;
        }

        private static object ReadPortablePrimitiveInteger(ManagedVm vm, MethodReference method, object?[] args, PortablePrimitiveInteger integer)
        {
            bool big = method.Name is "ReadBigEndian" or "TryReadBigEndian";
            ReadOnlySpan<byte> source;
            bool sourceUnsigned;
            bool attempt = false;
            if (method.Parameters[0].ParameterType is ArrayType)
            {
                var bytes = (byte[]?)args[0];
                source = args.Length == 3 ? bytes.AsSpan((int)args[1]!) : bytes.AsSpan();
                sourceUnsigned = (bool)args[^1]!;
                vm.ChargeBlock(source.Length);
            }
            else
            {
                if (args[0] is not BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } span ||
                    !Matches(span.Type, method.Parameters[0].ParameterType))
                    throw new VmFaultException("Expected a matching byte span for a binary integer interface call.");
                source = SpanInput<byte>(vm, span);
                sourceUnsigned = (bool)args[1]!;
                attempt = args.Length == 3;
            }

            bool success = integer.TryRead(source, big, sourceUnsigned, out object value);
            if (attempt)
            {
                (args[2] as VmReference ?? throw new NullReferenceException()).Value = value;
                return success;
            }
            if (!success) throw new OverflowException();
            return value;
        }

#if MANAGEDIL_PORTABLE_INT128 && !NETSTANDARD2_0 && !MANAGEDIL_PORTABLE_WIDE_STORAGE
        // This prototype retains the modern VM's existing scalar representation at
        // the boundary. Only the operation runs on the portable representation.
        private static Int128 AddPortableInt128(Int128 left, Int128 right, bool checkOverflow)
        {
            var sum = PortableInt128.Add(Split(left), Split(right), checkOverflow);
            return unchecked((Int128)(((UInt128)sum.High << 64) | sum.Low));

            static PortableInt128 Split(Int128 value) =>
                new(unchecked((ulong)(value >> 64)), unchecked((ulong)value));
        }
#endif

        private static bool NumericInterfaceArguments(GenericInstanceType contract, TypeReference scalar, string name) =>
            contract.GenericArguments switch
            {
                [_] => true,
                [_, var result] => Matches(result, scalar),
                [_, var operand, var result] => name switch
                {
                    "IShiftOperators`3" => CapabilityType(operand, "System.Int32") && Matches(result, scalar),
                    "IEqualityOperators`3" or "IComparisonOperators`3" =>
                        Matches(operand, scalar) && CapabilityType(result, "System.Boolean"),
                    _ => Matches(operand, scalar) && Matches(result, scalar)
                },
                _ => false
            };

        private static string? NumericScalar(TypeReference type) => type.FullName == BigIntegerName ?
            (IsBigIntegerType(type) ? BigIntegerName : null) :
            type is not (TypeSpecification or GenericParameter) && ScalarPlatformType(type) ? type.FullName : null;

        private static T NumberArgument<T>(object? value) where T : struct =>
            value is T number ? number : throw new VmFaultException("Expected a matching scalar for a numeric interface call.");

#if !NETSTANDARD2_0
        private static object? NumberInterface<T>(ManagedVm vm, string contract, MethodReference method, object?[] args)
            where T : struct, INumber<T>
        {
            T Arg(int index) => NumberArgument<T>(args[index]);

            T Step(T value) => method.Name switch
            {
                "op_Increment" => unchecked(++value),
                "op_CheckedIncrement" => checked(++value),
                "op_Decrement" => unchecked(--value),
                _ => checked(--value)
            };

            return (contract, method.Name) switch
            {
                ("IAdditionOperators`3", "op_Addition") => unchecked(Arg(0) + Arg(1)),
                ("IAdditionOperators`3", "op_CheckedAddition") => checked(Arg(0) + Arg(1)),
                ("ISubtractionOperators`3", "op_Subtraction") => unchecked(Arg(0) - Arg(1)),
                ("ISubtractionOperators`3", "op_CheckedSubtraction") => checked(Arg(0) - Arg(1)),
                ("IMultiplyOperators`3", "op_Multiply") => unchecked(Arg(0) * Arg(1)),
                ("IMultiplyOperators`3", "op_CheckedMultiply") => checked(Arg(0) * Arg(1)),
                ("IDivisionOperators`3", "op_Division") => unchecked(Arg(0) / Arg(1)),
                ("IDivisionOperators`3", "op_CheckedDivision") => checked(Arg(0) / Arg(1)),
                ("IModulusOperators`3", "op_Modulus") => Arg(0) % Arg(1),
                ("IUnaryPlusOperators`2", "op_UnaryPlus") => +Arg(0),
                ("IUnaryNegationOperators`2", "op_UnaryNegation") => unchecked(-Arg(0)),
                ("IUnaryNegationOperators`2", "op_CheckedUnaryNegation") => checked(-Arg(0)),
                ("IIncrementOperators`1", "op_Increment" or "op_CheckedIncrement") => Step(Arg(0)),
                ("IDecrementOperators`1", "op_Decrement" or "op_CheckedDecrement") => Step(Arg(0)),
                ("IEqualityOperators`3", "op_Equality") => Arg(0) == Arg(1),
                ("IEqualityOperators`3", "op_Inequality") => Arg(0) != Arg(1),
                ("IComparisonOperators`3", "op_LessThan") => Arg(0) < Arg(1),
                ("IComparisonOperators`3", "op_LessThanOrEqual") => Arg(0) <= Arg(1),
                ("IComparisonOperators`3", "op_GreaterThan") => Arg(0) > Arg(1),
                ("IComparisonOperators`3", "op_GreaterThanOrEqual") => Arg(0) >= Arg(1),
                ("IAdditiveIdentity`2", "get_AdditiveIdentity") => T.AdditiveIdentity,
                ("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity") => T.MultiplicativeIdentity,
                ("INumber`1", "Clamp") => T.Clamp(Arg(0), Arg(1), Arg(2)),
                ("INumber`1", "ClampNative") => T.ClampNative(Arg(0), Arg(1), Arg(2)),
                ("INumber`1", "CopySign") => T.CopySign(Arg(0), Arg(1)),
                ("INumber`1", "Max") => T.Max(Arg(0), Arg(1)),
                ("INumber`1", "MaxNative") => T.MaxNative(Arg(0), Arg(1)),
                ("INumber`1", "MaxNumber") => T.MaxNumber(Arg(0), Arg(1)),
                ("INumber`1", "Min") => T.Min(Arg(0), Arg(1)),
                ("INumber`1", "MinNative") => T.MinNative(Arg(0), Arg(1)),
                ("INumber`1", "MinNumber") => T.MinNumber(Arg(0), Arg(1)),
                ("INumber`1", "Sign") => T.Sign(Arg(0)),
                ("INumberBase`1", "get_Zero") => T.Zero,
                ("INumberBase`1", "get_One") => T.One,
                ("INumberBase`1", "get_Radix") => T.Radix,
                ("INumberBase`1", "Abs") => T.Abs(Arg(0)),
                ("INumberBase`1", "IsCanonical") => T.IsCanonical(Arg(0)),
                ("INumberBase`1", "IsComplexNumber") => T.IsComplexNumber(Arg(0)),
                ("INumberBase`1", "IsEvenInteger") => T.IsEvenInteger(Arg(0)),
                ("INumberBase`1", "IsFinite") => T.IsFinite(Arg(0)),
                ("INumberBase`1", "IsImaginaryNumber") => T.IsImaginaryNumber(Arg(0)),
                ("INumberBase`1", "IsInfinity") => T.IsInfinity(Arg(0)),
                ("INumberBase`1", "IsInteger") => T.IsInteger(Arg(0)),
                ("INumberBase`1", "IsNaN") => T.IsNaN(Arg(0)),
                ("INumberBase`1", "IsNegative") => T.IsNegative(Arg(0)),
                ("INumberBase`1", "IsNegativeInfinity") => T.IsNegativeInfinity(Arg(0)),
                ("INumberBase`1", "IsNormal") => T.IsNormal(Arg(0)),
                ("INumberBase`1", "IsOddInteger") => T.IsOddInteger(Arg(0)),
                ("INumberBase`1", "IsPositive") => T.IsPositive(Arg(0)),
                ("INumberBase`1", "IsPositiveInfinity") => T.IsPositiveInfinity(Arg(0)),
                ("INumberBase`1", "IsRealNumber") => T.IsRealNumber(Arg(0)),
                ("INumberBase`1", "IsSubnormal") => T.IsSubnormal(Arg(0)),
                ("INumberBase`1", "IsZero") => T.IsZero(Arg(0)),
                ("INumberBase`1", "MaxMagnitude") => T.MaxMagnitude(Arg(0), Arg(1)),
                ("INumberBase`1", "MaxMagnitudeNumber") => T.MaxMagnitudeNumber(Arg(0), Arg(1)),
                ("INumberBase`1", "MinMagnitude") => T.MinMagnitude(Arg(0), Arg(1)),
                ("INumberBase`1", "MinMagnitudeNumber") => T.MinMagnitudeNumber(Arg(0), Arg(1)),
                ("INumberBase`1", "MultiplyAddEstimate") => T.MultiplyAddEstimate(Arg(0), Arg(1), Arg(2)),
                ("INumberBase`1", "CreateChecked" or "CreateSaturating" or "CreateTruncating") =>
                    CreateNumber<T>(vm, method, args[0]),
#if !NETSTANDARD2_0
                ("IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1", "Parse" or "TryParse") =>
                    ParseNumberInterface<T>(vm, contract, method, args),
#endif
                // The verified contract limits this to signed scalars, for which negating one is exact.
                ("ISignedNumber`1", "get_NegativeOne") => -T.One,
                _ => null
            };
        }

        private static object? MinMaxValue<T>(string name) where T : struct, IMinMaxValue<T> =>
            name switch { "get_MinValue" => T.MinValue, "get_MaxValue" => T.MaxValue, _ => null };

#endif

        private static object? CreateNumberFromGuest(ManagedVm vm, MethodReference method, TypeReference source, object? argument)
        {
            // The framework scalar cannot convert an external numeric type in its TryConvertFrom
            // implementation. INumberBase.Create then asks the source to convert itself.
            var owner = MakeContract(source, "System.Numerics", "INumberBase`1");
            if (!vm.IsGuestAssignable(source, owner) || FrameworkInterfaceDefinition(owner) is not { } contract)
                return null;
            var member = contract.Methods.Single(m => m.Name == "TryConvertTo" + method.Name["Create".Length..] &&
                m.IsStatic && m.IsVirtual && m.GenericParameters.Count == 1 && m.Parameters.Count == 2);
            var target = method.ReturnType;
            object? converted = vm.Default(target, GenericContext.Empty);
            var output = new VmReference(() => converted, v => converted = v, target);
            var call = ReflectedSite(member, owner, [target]);
            if (vm.Call(call, GenericContext.Empty, null, [argument, output], constrained: source) is not true)
                throw new NotSupportedException();
            return converted;
        }

#if !NETSTANDARD2_0
        private static object? CreateNumber<T>(ManagedVm vm, MethodReference method, object? argument) where T : struct, INumberBase<T>
        {
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } generic)
            {
                return null;
            }
            var source = generic.GenericArguments[0];
            if (vm.FindGuestType(source) != null)
                return CreateNumberFromGuest(vm, method, source, argument);

            T Create<TOther>() where TOther : struct, INumberBase<TOther>
            {
                if (argument is BigInteger big) ChargeBigIntegerValue(vm, big);
                var value = NumberArgument<TOther>(argument);
                return method.Name switch
                {
                    "CreateChecked" => T.CreateChecked(value),
                    "CreateSaturating" => T.CreateSaturating(value),
                    _ => T.CreateTruncating(value)
                };
            }

            return NumericScalar(source) switch
            {
                "System.Byte" => Create<byte>(),
                "System.SByte" => Create<sbyte>(),
                "System.Char" => Create<char>(),
                "System.Int16" => Create<short>(),
                "System.UInt16" => Create<ushort>(),
                "System.Int32" => Create<int>(),
                "System.UInt32" => Create<uint>(),
                "System.Int64" => Create<long>(),
                "System.UInt64" => Create<ulong>(),
                "System.Int128" => Create<Int128>(),
                "System.UInt128" => Create<UInt128>(),
                "System.IntPtr" => Create<nint>(),
                "System.UIntPtr" => Create<nuint>(),
                "System.Half" => Create<Half>(),
                "System.Single" => Create<float>(),
                "System.Double" => Create<double>(),
                "System.Decimal" => Create<decimal>(),
                BigIntegerName => Create<BigInteger>(),
                _ => null
            };
        }

#endif

        private static object? BigIntegerInterface(ManagedVm vm, string contract, MethodReference method, object?[] args)
        {
            if (contract == "IShiftOperators`3" && args is [BigInteger { IsZero: true }, int])
            {
                return BigInteger.Zero;
            }

            if (method.Name is not ("Parse" or "TryParse" or "CreateChecked" or "CreateSaturating" or "CreateTruncating"))
            {
                ChargeBigIntegerOperation(vm, method.Name, args);
            }
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BIGINT
            var result = PortableBigIntegerInterface(vm, contract, method, args);
#else
            var result = BinaryIntegerInterfaceCore<BigInteger>(vm, contract, method, args);
#endif
            if (result is BigInteger number) CheckBigIntegerSize(BigIntegerBits(number));
            return result;
        }
    }
}
