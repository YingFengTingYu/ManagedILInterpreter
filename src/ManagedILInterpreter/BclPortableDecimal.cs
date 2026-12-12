using System.Globalization;
using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal static partial class ManagedBcl
{
    private static object? PortableDecimalInterface(ManagedVm vm, string contract, MethodReference method, object?[] args)
    {
        if (contract == "INumberBase`1" && method.Name is "CreateChecked" or "CreateSaturating" or "CreateTruncating")
        {
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } closed) return null;
            var source = closed.GenericArguments[0];
            if (vm.FindGuestType(source) != null)
                return CreateNumberFromGuest(vm, method, source, args[0]);

            string? scalar = NumericScalar(source);
            if (scalar == null) return null;
            if (args[0] is BigInteger number) ChargeBigIntegerValue(vm, number);
            return PortableDecimalNumber.Create(method.Name, PortableScalarInput(scalar, args[0]));
        }

        if (contract == "IFloatingPoint`1" && method.Name is "ConvertToInteger" or "ConvertToIntegerNative")
        {
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } closed) return null;
            string? target = NumericScalar(closed.GenericArguments[0]);
            decimal value = NumberArgument<decimal>(args[0]);
            if (PortablePrimitiveInteger.TryGet(target, out var destination))
                return destination.Create("System.Decimal", "CreateSaturating", value);
            return target switch
            {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
                "System.Int128" => (PortableInt128)value,
                "System.UInt128" => value < 0 ? PortableUInt128.Zero : (PortableUInt128)value,
#else
                "System.Int128" => (Int128)value,
                "System.UInt128" => value < 0 ? UInt128.Zero : (UInt128)value,
#endif
                BigIntegerName => new BigInteger(value),
                _ => null
            };
        }

        if (contract is "IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1" &&
            method.Name is "Parse" or "TryParse")
        {
            bool hasStyles = contract == "INumberBase`1";
            NumberStyles? styles = hasStyles ? (NumberStyles)(int)args[1]! : null;
            bool attempt = method.Name == "TryParse";
            var provider = NumberFormatProvider(vm, method.Module, args[hasStyles ? 2 : 1]);
            return ParsePortableDecimalValue(vm, method.Parameters[0].ParameterType, args[0], styles, provider, attempt,
                attempt ? (VmReference?)args[^1] : null);
        }

        bool roundUsesDigits = method.Parameters.Count > 1 && method.Parameters[1].ParameterType.MetadataType == MetadataType.Int32;
        return PortableDecimalNumber.Invoke(contract, method.Name, args, roundUsesDigits);
    }

    private static object ParsePortableDecimalValue(ManagedVm vm, TypeReference source, object? input,
        NumberStyles? styles, IFormatProvider provider, bool attempt, VmReference? destination)
    {
        decimal value;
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
                success = PortableDecimalNumber.Parse(text, styles, provider, attempt, out value);
                break;
            case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Char } chars when Matches(chars.Type, source):
                success = PortableDecimalNumber.Parse(new string(SpanInput<char>(vm, chars)), styles, provider, attempt, out value);
                break;
            case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } bytes when Matches(bytes.Type, source):
                success = PortableDecimalNumber.ParseUtf8(SpanInput<byte>(vm, bytes), styles, provider, attempt, out value);
                break;
            default:
                throw new VmFaultException("Expected text matching the numeric parse interface.");
        }
        if (!attempt) return value;
        (destination ?? throw new NullReferenceException()).Value = value;
        return success;
    }
}
