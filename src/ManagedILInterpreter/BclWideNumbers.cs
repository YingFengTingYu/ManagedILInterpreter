using System.Numerics;
using System.Globalization;
using ManagedILInterpreter.PortableScalar;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool IsWideNumericName(string name) => name is "System.Half" or "System.Int128" or "System.UInt128";

        private static bool TryMathDivRem(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.HasThis || !ValidScalarSignature(method) ||
                method.Parameters is not [var dividend, var divisor] || !Matches(dividend.ParameterType, divisor.ParameterType) ||
                !(CapabilityType(method.DeclaringType, "System.Math") || Matches(method.DeclaringType, dividend.ParameterType)) ||
                TupleFields(method.ReturnType) is not [var quotient, var remainder] ||
                !Matches(dividend.ParameterType, quotient) || !Matches(quotient, remainder)) return false;
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_PRIMITIVE
            if (dividend.ParameterType.MetadataType == MetadataType.Char ||
                !PortablePrimitiveInteger.TryGet(NumericScalar(dividend.ParameterType), out var integer))
                return false;
            if (integer.Invoke("IBinaryInteger`1", "DivRem", args) is not PortablePrimitiveInteger.Pair pair)
                return false;
            result = new GuestTuple(vm, method.ReturnType, TupleFields(method.ReturnType)!, [pair.Quotient, pair.Remainder]);
            return true;
#else
            result = (dividend.ParameterType.MetadataType, args) switch
            {
                (MetadataType.Byte, [byte x, byte y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.SByte, [sbyte x, sbyte y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.Int16, [short x, short y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.UInt16, [ushort x, ushort y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.Int32, [int x, int y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.UInt32, [uint x, uint y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.Int64, [long x, long y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.UInt64, [ulong x, ulong y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.IntPtr, [nint x, nint y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                (MetadataType.UIntPtr, [nuint x, nuint y]) => NumericPair(vm, method.ReturnType, Math.DivRem(x, y)),
                _ => null
            };
            return result != null;
#endif
        }

        private static bool TryDirectNumberCreation(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1, HasThis: false, ExplicitThis: false } closed ||
                closed.CallingConvention != MethodCallingConvention.Generic || closed.ElementMethod.GenericParameters.Count != 1 ||
                method.Name is not ("CreateChecked" or "CreateSaturating" or "CreateTruncating") ||
                args.Length != 1 || method.Parameters is not [{ ParameterType: var input }] ||
                !Matches(input, closed.GenericArguments[0]) || !Matches(method.ReturnType, method.DeclaringType))
            {
                return false;
            }

            var owner = NumericScalar(method.DeclaringType);
            if (owner == null || FrameworkTypeDefinition(method.DeclaringType) is not { } definition ||
                !definition.Methods.Any(m => m.Name == method.Name && m.IsPublic && m.IsStatic && m.GenericParameters.Count == 1 &&
                    m.Parameters is [{ ParameterType: GenericParameter { Type: GenericParameterType.Method, Position: 0 } }] &&
                    Matches(m.ReturnType, method.ReturnType)))
            {
                return false;
            }

            result = NumericInterfaceOperation(vm, owner, "INumberBase`1", method, args);
            return result != null;
        }

        private static bool TryWideNumericCall(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method is GenericInstanceMethod { GenericArguments.Count: 1, HasThis: false, ExplicitThis: false } conversion &&
                conversion.CallingConvention == MethodCallingConvention.Generic && conversion.ElementMethod.GenericParameters.Count == 1 &&
                method.Name is "ConvertToInteger" or "ConvertToIntegerNative" && NumericScalar(method.DeclaringType) == "System.Half" &&
                method.Parameters is [{ ParameterType: var input }] && Matches(input, method.DeclaringType) &&
                Matches(method.ReturnType, conversion.GenericArguments[0]) && args is [Half half])
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_IEEE
                result = ConvertPortableFloatToInteger("System.Half", method, PortableScalarInput("System.Half", half)!);
#else
                result = ConvertFloatingPointToInteger(method, half);
#endif
                return result != null;
            }

            if (method.HasThis && method.DeclaringType is GenericInstanceType)
            {
                return TryWideComparisonInterface(method, target, args, out result);
            }
            if (!ValidScalarSignature(method) || method.Parameters.Count != args.Length)
            {
                return false;
            }

            if (method.HasThis)
            {
                var owner = method.DeclaringType.FullName;
                bool direct = IsWideNumericName(owner);
                bool formattable = (owner, method.Name, args.Length) is
                    ("System.IComparable", "CompareTo", 1) or ("System.IFormattable", "ToString", 2) or
                    ("System.ISpanFormattable" or "System.IUtf8SpanFormattable", "TryFormat", 4);
                if ((!direct && !formattable) || method.Name is not ("CompareTo" or "Equals" or "ToString" or "TryFormat"))
                {
                    return false;
                }
                if (target is null)
                {
                    throw new NullReferenceException();
                }

                return target switch
                {
#if !NETSTANDARD2_0 && MANAGEDIL_PORTABLE_WIDE_STORAGE
                    PortableHalf value when !direct || owner == "System.Half" =>
                        TryWideNumericInstance(vm, method, value, args, out result),
                    PortableInt128 value when !direct || owner == "System.Int128" =>
                        TryWideNumericInstance(vm, method, value, args, out result),
                    PortableUInt128 value when !direct || owner == "System.UInt128" =>
                        TryWideNumericInstance(vm, method, value, args, out result),
#endif
                    Half value when !direct || owner == "System.Half" =>
                        TryWideNumericInstance(vm, method, value, args, out result),
                    Int128 value when !direct || owner == "System.Int128" =>
                        TryWideNumericInstance(vm, method, value, args, out result),
                    UInt128 value when !direct || owner == "System.UInt128" =>
                        TryWideNumericInstance(vm, method, value, args, out result),
                    _ => false
                };
            }

            if (TupleFields(method.ReturnType) is not [var first, var second] ||
                !Matches(first, method.DeclaringType) || !Matches(second, method.DeclaringType) ||
                method.Parameters.Any(p => !Matches(p.ParameterType, method.DeclaringType)))
            {
                return false;
            }

            result = (method.DeclaringType.FullName, method.Name, args) switch
            {
                ("System.Half", "SinCos", [Half value]) => NumericPair(vm, method.ReturnType, Half.SinCos(value)),
                ("System.Half", "SinCosPi", [Half value]) => NumericPair(vm, method.ReturnType, Half.SinCosPi(value)),
                ("System.Int128", "DivRem", [Int128 left, Int128 right]) => NumericPair(vm, method.ReturnType, Int128.DivRem(left, right)),
                ("System.UInt128", "DivRem", [UInt128 left, UInt128 right]) => NumericPair(vm, method.ReturnType, UInt128.DivRem(left, right)),
                _ => null
            };
            return result != null;
        }

        private static bool TryWideComparisonInterface(MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default || method.HasGenericParameters ||
                method is MethodSpecification || args is not [var other] || method.Parameters is not [{ ParameterType: var input }])
            {
                return false;
            }

            var scalar = (target, other) switch
            {
#if !NETSTANDARD2_0 && MANAGEDIL_PORTABLE_WIDE_STORAGE
                (PortableHalf, PortableHalf) => "System.Half",
                (PortableInt128, PortableInt128) => "System.Int128",
                (PortableUInt128, PortableUInt128) => "System.UInt128",
#endif
                (Half, Half) => "System.Half",
                (Int128, Int128) => "System.Int128",
                (UInt128, UInt128) => "System.UInt128",
                _ => null
            };
            if (scalar == null || NumericScalar(input) != scalar)
            {
                return false;
            }

            switch (method.Name)
            {
                case "CompareTo" when CapabilityType(method.ReturnType, "System.Int32") &&
                    IsFrameworkGeneric(method.DeclaringType, "System.IComparable`1", input):
                    result = ((IComparable)target!).CompareTo(other); return true;
                case "Equals" when CapabilityType(method.ReturnType, "System.Boolean") &&
                    IsFrameworkGeneric(method.DeclaringType, "System.IEquatable`1", input):
                    result = Equals(target, other); return true;
                default:
                    return false;
            }
        }

        private static bool TryWideNumericInstance<T>(ManagedVm vm, MethodReference method, T value, object?[] args, out object? result)
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FORMATTING || MANAGEDIL_PORTABLE_WIDE_STORAGE
            where T : struct, IComparable
#else
            where T : struct, IComparable, ISpanFormattable, IUtf8SpanFormattable
#endif
        {
            result = null;
            var p = method.Parameters;
            if (p is [{ ParameterType: var other }] && CapabilityType(other, "System.Object"))
            {
                if (method.Name == "CompareTo" && CapabilityType(method.ReturnType, "System.Int32"))
                {
                    result = value.CompareTo(args[0]); return true;
                }
                if (method.Name == "Equals" && CapabilityType(method.ReturnType, "System.Boolean"))
                {
                    result = value.Equals(args[0]); return true;
                }
            }
            if (method.Name == "ToString" && CapabilityType(method.ReturnType, "System.String"))
            {
                int providerIndex = p.Count > 0 && CapabilityType(p[0].ParameterType, "System.String") ? 1 : 0;
                bool hasProvider = p.Count == providerIndex + 1 && CapabilityType(p[providerIndex].ParameterType, "System.IFormatProvider");
                if ((hasProvider || p.Count == providerIndex) &&
                    (method.DeclaringType.FullName != "System.IFormattable" || hasProvider && providerIndex == 1))
                {
                    var format = providerIndex == 0 ? null : (string?)args[0];
                    if (format != null)
                    {
                        vm.ChargeBlock(format.Length);
                        CheckNumericFormatPrecision(format);
                    }
                    var provider = NumberFormatProvider(vm, method.Module, hasProvider ? args[providerIndex] : null);
                    if (value is BigInteger number)
                    {
                        result = FormatBigInteger(vm, number, format, provider);
                        return true;
                    }
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FORMATTING || MANAGEDIL_PORTABLE_WIDE_STORAGE
                    var text = FormatPortableNumeric(value, format, NumberFormatInfo.GetInstance(provider));
#else
                    var text = value.ToString(format, provider);
#endif
                    CheckLength(text.Length);
                    vm.ChargeBlock(text.Length);
                    result = text; return true;
                }
            }
            if (method.Name == "TryFormat" && CapabilityType(method.ReturnType, "System.Boolean") &&
                p is [var destination, { ParameterType: ByReferenceType written }, var formatParameter, var providerParameter] &&
                CapabilityType(written.ElementType, "System.Int32") && CapabilityType(providerParameter.ParameterType, "System.IFormatProvider") &&
                args is [BclSpan { ReadOnly: false } output, VmReference or null, BclSpan { ReadOnly: true } formatSpan, var providerArg] &&
                Matches(output.Type, destination.ParameterType) && Matches(formatSpan.Type, formatParameter.ParameterType) &&
                CapabilityType(formatSpan.Element, "System.Char"))
            {
                var format = SpanInput<char>(vm, formatSpan).AsSpan();
                CheckNumericFormatPrecision(format);
                var provider = NumberFormatProvider(vm, method.Module, providerArg);
                if (value is BigInteger number) provider = CheckBigIntegerFormat(vm, number, format, provider);
                CheckLength(output.Length);
                vm.ChargeBlock(output.Length);
                int count;
                bool success;
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FORMATTING || MANAGEDIL_PORTABLE_WIDE_STORAGE
                string text = FormatPortableNumeric(value, format.ToString(), NumberFormatInfo.GetInstance(provider));
                CheckLength(text.Length);
#endif
                if (CapabilityType(output.Element, "System.Char") && method.DeclaringType.FullName != "System.IUtf8SpanFormattable")
                {
                    var buffer = new char[output.Length];
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FORMATTING || MANAGEDIL_PORTABLE_WIDE_STORAGE
                    success = PortableNumericFormatting.TryCopyChars(text, buffer, out count);
#else
                    success = value.TryFormat(buffer, out count, format, provider);
#endif
                    if (success) WriteFormattedNumber(vm, output, buffer, count);
                }
                else if (CapabilityType(output.Element, "System.Byte") && method.DeclaringType.FullName != "System.ISpanFormattable")
                {
                    bool preservePrefix = value is BigInteger && method.DeclaringType.FullName == "System.IUtf8SpanFormattable";
                    var buffer = preservePrefix ? SpanInput<byte>(vm, output) : new byte[output.Length];
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FORMATTING || MANAGEDIL_PORTABLE_WIDE_STORAGE
                    success = PortableNumericFormatting.TryCopyUtf8(text, buffer, preservePrefix, out count);
#else
                    success = value.TryFormat(buffer, out count, format, provider);
#endif
                    if (success) WriteFormattedNumber(vm, output, buffer, count);
                    else if (preservePrefix)
                    {
                        for (int i = 0; i < buffer.Length; i++)
                        {
                            vm.Tick();
                            var address = output.Address(vm, i);
                            if ((byte)address.Value! != buffer[i]) address.Value = buffer[i];
                        }
                    }
                }
                else
                {
                    return false;
                }
                ((VmReference?)args[1] ?? throw new NullReferenceException()).Value = count;
                result = success; return true;
            }
            return false;
        }

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FORMATTING || MANAGEDIL_PORTABLE_WIDE_STORAGE
        private static string FormatPortableNumeric(object value, string? format, NumberFormatInfo info) => value switch
        {
            PortableHalf half => PortableNumericFormatting.FormatHalf(half, format, info),
            PortableInt128 signed => PortableNumericFormatting.FormatWide(signed.Value, format, info),
            PortableUInt128 unsigned => PortableNumericFormatting.FormatWide(unsigned.Value, format, info),
#if !NETSTANDARD2_0
            Half half => PortableNumericFormatting.FormatHalf(PortableHalf.FromBits(BitConverter.HalfToUInt16Bits(half)), format, info),
            Int128 signed => PortableNumericFormatting.FormatWide((BigInteger)signed, format, info),
            UInt128 unsigned => PortableNumericFormatting.FormatWide((BigInteger)unsigned, format, info),
#endif
            BigInteger big => PortableNumericFormatting.FormatBigInteger(big, format, info),
            _ => throw new VmFaultException("Unexpected scalar for portable formatting.")
        };
#endif

        private static void WriteFormattedNumber<T>(ManagedVm vm, BclSpan destination, T[] buffer, int count)
        {
            for (int i = 0; i < count; i++)
            {
                vm.Tick();
                destination.Address(vm, i).Value = buffer[i];
            }
        }

        private static void CheckNumericFormatPrecision(ReadOnlySpan<char> format)
        {
            if (format.Length < 2 || !CharBits.IsAsciiLetter(format[0]))
            {
                return;
            }

            int precision = 0;
            for (int i = 1; i < format.Length && CharBits.IsAsciiDigit(format[i]); i++)
            {
                precision = precision * 10 + format[i] - '0';
                if (precision > MaxCollectionLength)
                {
                    throw new VmLimitException("Numeric format precision exceeds the mod size limit.");
                }
            }
        }
    }
}
