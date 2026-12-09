#if !NETSTANDARD2_0
using System.Globalization;
using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static object ParseNumberInterface<T>(ManagedVm vm, string contract, MethodReference method, object?[] args)
            where T : struct, INumberBase<T>
        {
            bool hasStyles = contract == "INumberBase`1";
            NumberStyles? styles = hasStyles ? (NumberStyles)(int)args[1]! : null;
            bool attempt = method.Name == "TryParse";
            var provider = NumberFormatProvider(vm, method.Module, args[hasStyles ? 2 : 1]);
            var source = method.Parameters[0].ParameterType;
            var destination = attempt ? (VmReference?)args[^1] : null;
            return typeof(T) == typeof(BigInteger) ?
                BigIntegerParseValue(vm, source, args[0], styles, provider, attempt, destination) :
                ParseNumberValue<T>(vm, source, args[0], styles, provider, attempt, destination);
        }

        private static object ParseNumberValue<T>(ManagedVm vm, TypeReference source, object? input, NumberStyles? styles,
            IFormatProvider provider, bool attempt, VmReference? destination)
            where T : struct, INumberBase<T>
        {
            T number;
            bool success;
            switch (input)
            {
                case string or null when source.MetadataType == MetadataType.String:
                    var text = (string?)input;
                    if (text != null)
                    {
                        vm.ChargeBlock(text.Length);
                        text = (string)vm.PublishString(text)!;
                        if (typeof(T) == typeof(BigInteger)) provider = CheckBigIntegerText(vm, text, styles, provider);
                    }
                    if (!attempt)
                    {
                        return styles is { } style ? T.Parse(text!, style, provider) : ParseNumberString<T>(text!, provider);
                    }

                    success = styles is { } textStyle ? T.TryParse(text, textStyle, provider, out number) :
                        TryParseNumberString(text, provider, out number);
                    break;
                case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Char } chars
                    when Matches(chars.Type, source):
                    var span = SpanInput<char>(vm, chars).AsSpan();
                    if (typeof(T) == typeof(BigInteger)) provider = CheckBigIntegerText(vm, span, styles, provider);
                    if (!attempt)
                    {
                        return styles is { } style ? T.Parse(span, style, provider) : T.Parse(span, provider);
                    }

                    success = styles is { } charStyle ? T.TryParse(span, charStyle, provider, out number) :
                        T.TryParse(span, provider, out number);
                    break;
                case BclSpan { ReadOnly: true, Element.MetadataType: MetadataType.Byte } bytes
                    when Matches(bytes.Type, source):
                    var utf8 = SpanInput<byte>(vm, bytes).AsSpan();
                    if (typeof(T) == typeof(BigInteger))
                    {
                        provider = CheckBigIntegerText(vm, System.Text.Encoding.UTF8.GetString(utf8), styles, provider);
                    }
                    if (!attempt)
                    {
                        return styles is { } style ? T.Parse(utf8, style, provider) : T.Parse(utf8, provider);
                    }

                    success = styles is { } byteStyle ? T.TryParse(utf8, byteStyle, provider, out number) :
                        T.TryParse(utf8, provider, out number);
                    break;
                default:
                    throw new VmFaultException("Expected text matching the numeric parse interface.");
            }

            (destination ?? throw new NullReferenceException()).Value = number;
            return success;
        }

        // ISpanParsable<T> hides the inherited IParsable<T> overloads in constrained C# calls.
        // Bind the string slot directly so null retains the CLR's string overload semantics.
        private static T ParseNumberString<T>(string text, IFormatProvider format) where T : struct, IParsable<T> =>
            T.Parse(text, format);

        private static bool TryParseNumberString<T>(string? text, IFormatProvider format, out T value)
            where T : struct, IParsable<T> => T.TryParse(text, format, out value);
    }
}
#endif
