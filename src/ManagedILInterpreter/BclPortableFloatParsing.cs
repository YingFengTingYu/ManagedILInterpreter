using System.Globalization;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal static partial class ManagedBcl
{
    private static object ParsePortableFloatInterface(ManagedVm vm, string scalar, string contract,
        MethodReference method, object?[] args)
    {
        bool hasStyles = contract == "INumberBase`1";
        NumberStyles? styles = hasStyles ? (NumberStyles)(int)args[1]! : null;
        bool attempt = method.Name == "TryParse";
        var provider = NumberFormatProvider(vm, method.Module, args[hasStyles ? 2 : 1]);
        return ParsePortableFloatValue(vm, scalar, method.Parameters[0].ParameterType, args[0], styles, provider, attempt,
            attempt ? (VmReference?)args[^1] : null);
    }

    private static object ParsePortableFloatValue(ManagedVm vm, string scalar, TypeReference source, object? input,
        NumberStyles? styles, IFormatProvider provider, bool attempt, VmReference? destination)
    {
        ulong bits;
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
                success = PortableFloatParsing.Parse(scalar, text, styles, provider, attempt, out bits);
                break;
            case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Char } chars when Matches(chars.Type, source):
                success = PortableFloatParsing.Parse(scalar, new string(SpanInput<char>(vm, chars)), styles, provider, attempt, out bits);
                break;
            case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } bytes when Matches(bytes.Type, source):
                success = PortableFloatParsing.ParseUtf8(scalar, SpanInput<byte>(vm, bytes), styles, provider, attempt, out bits);
                break;
            default:
                throw new VmFaultException("Expected text matching the numeric parse interface.");
        }
        object value = scalar switch
        {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
            "System.Half" => PortableHalf.FromBits((ushort)bits),
#else
            "System.Half" => BitConverter.UInt16BitsToHalf((ushort)bits),
#endif
            "System.Single" => PortableBitConverter.UInt32BitsToSingle((uint)bits),
            "System.Double" => PortableBitConverter.UInt64BitsToDouble(bits),
            _ => throw new InvalidOperationException()
        };
        if (!attempt) return value;
        (destination ?? throw new NullReferenceException()).Value = value;
        return success;
    }
}
