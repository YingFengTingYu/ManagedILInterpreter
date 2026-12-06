using System.Globalization;
using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryBigIntegerData(ManagedVm vm, MethodReference method, object? target,
            object?[] args, bool construct, out object? result)
        {
            result = null;
            bool direct = IsBigIntegerPublicCall(method);
            if (target is BigInteger formatted && method.HasThis && method.Name is "ToString" or "TryFormat" &&
                (direct || ValidScalarSignature(method) && (method.DeclaringType.FullName, method.Name) is
                    ("System.Object" or "System.IFormattable", "ToString") or
                    ("System.ISpanFormattable" or "System.IUtf8SpanFormattable", "TryFormat")))
            {
                return TryWideNumericInstance(vm, method, formatted, args, out result);
            }
            if (!direct) return false;

            if (method.Name == ".ctor")
            {
                BigInteger number;
                switch (args)
                {
                    case [byte[] bytes]:
                        ChargeBigInteger(vm, 8L * bytes.Length, bytes.Length);
                        number = new BigInteger(bytes);
                        break;
                    case [null] when method.Parameters[0].ParameterType is ArrayType:
                        throw new ArgumentNullException("value");
                    case [BclSpan { ReadOnly: true } bytes, bool unsigned, bool bigEndian]
                        when Matches(bytes.Type, method.Parameters[0].ParameterType):
                        ChargeBigInteger(vm, 8L * bytes.Length, bytes.Length);
                        number = new BigInteger(SpanInput<byte>(vm, bytes), unsigned, bigEndian);
                        break;
                    default: return false;
                }
                if (construct) result = number;
                else ((VmReference?)target ?? throw new NullReferenceException()).Value = number;
                return true;
            }
            if (target is not BigInteger value) return false;
            switch (method.Name, args)
            {
                case ("GetByteCount", [bool unsigned]):
                    result = value.GetByteCount(unsigned);
                    return true;
                case ("ToByteArray", []):
                case ("ToByteArray", [bool, bool]):
                    bool isUnsigned = args.Length != 0 && (bool)args[0]!;
                    int length = value.GetByteCount(isUnsigned);
                    CheckLength(length);
                    vm.ChargeBlock(length);
                    result = vm.TrackScalarArray((ArrayType)method.ReturnType,
                        value.ToByteArray(isUnsigned, args.Length != 0 && (bool)args[1]!));
                    return true;
                case ("TryWriteBytes", [BclSpan { ReadOnly: false } bytes, VmReference or null, bool unsigned, bool bigEndian])
                    when Matches(bytes.Type, method.Parameters[0].ParameterType):
                    int required = value.GetByteCount(unsigned);
                    int written = 0;
                    bool success = bytes.Length >= required;
                    if (success)
                    {
                        CheckLength(required);
                        vm.ChargeBlock(required);
                        var buffer = new byte[required];
                        success = value.TryWriteBytes(buffer, out written, unsigned, bigEndian);
                        WriteFormattedNumber(vm, bytes, buffer, written);
                    }
                    ((VmReference?)args[1] ?? throw new NullReferenceException()).Value = written;
                    result = success;
                    return true;
            }
            return false;
        }

        private static object BigIntegerParseValue(ManagedVm vm, TypeReference source, object? input, NumberStyles? styles,
            IFormatProvider provider, bool attempt, VmReference? destination) =>
            ParseNumberValue<BigInteger>(vm, source, input, styles, provider, attempt, destination);

        private static NumberFormatInfo CheckBigIntegerText(ManagedVm vm, ReadOnlySpan<char> text, NumberStyles? styles,
            IFormatProvider provider)
        {
            var info = NumberFormatInfo.GetInstance(provider);
            var style = styles ?? NumberStyles.Integer;
            long digits = text.Length;
            bool hex = (style & NumberStyles.AllowHexSpecifier) != 0;
            bool binary = (style & NumberStyles.AllowBinarySpecifier) != 0;
            if (!hex && !binary && (style & NumberStyles.AllowExponent) != 0)
            {
                // An exponent can request a large decimal buffer even when the input is short.
                // The runtime accepts either an unsigned exponent or the provider's positive sign.
                digits += MaximumDecimalExponent(text, info.PositiveSign);
            }
            long bits = binary ? digits : hex ? 4 * digits : (digits * 3322 + 999) / 1000;
            CheckBigIntegerSize(bits);
            long limbs = BigIntegerLimbs(bits);
            ChargeBigInteger(vm, bits, text.Length + (binary || hex ? limbs : limbs * limbs));
            return info;
        }

        private static long MaximumDecimalExponent(ReadOnlySpan<char> text, string positiveSign)
        {
            long maximum = 0, value = 0, place = 1;
            // Scanning backwards also bounds the cost of overlapping candidates with long culture signs.
            for (int i = text.Length - 1; i > 0; i--)
            {
                if (!char.IsAsciiDigit(text[i]))
                {
                    value = 0;
                    place = 1;
                    continue;
                }
                value = Math.Min(MaxBigIntegerBits, (text[i] - '0') * place + value);
                place = Math.Min(MaxBigIntegerBits, 10 * place);
                int beforeSign = i - positiveSign.Length - 1;
                if (text[i - 1] is 'e' or 'E' || positiveSign.Length != 0 && beforeSign >= 0 &&
                    text[beforeSign] is 'e' or 'E' && (text[beforeSign + 1] == positiveSign[0] ||
                    text[beforeSign + 1] == ' ' && positiveSign[0] is '\u00a0' or '\u202f'))
                    maximum = Math.Max(maximum, value);
            }
            return maximum;
        }

        private static long DecimalExponent(ReadOnlySpan<char> digits)
        {
            long exponent = 0;
            foreach (char digit in digits)
            {
                if (!char.IsAsciiDigit(digit)) break;
                exponent = 10 * exponent + digit - '0';
                if (exponent >= MaxBigIntegerBits) break;
            }
            return exponent;
        }

        private static string FormatBigInteger(ManagedVm vm, BigInteger value, string? format, IFormatProvider provider)
        {
            var info = CheckBigIntegerFormat(vm, value, format.AsSpan(), provider);
            var result = value.ToString(format, info);
            CheckLength(result.Length);
            vm.ChargeBlock(result.Length);
            return result;
        }

        private static NumberFormatInfo CheckBigIntegerFormat(ManagedVm vm, BigInteger value, ReadOnlySpan<char> format,
            IFormatProvider provider)
        {
            var info = NumberFormatInfo.GetInstance(provider);
            CheckNumericFormatPrecision(format);
            long bits = BigIntegerBits(value);
            long limbs = BigIntegerLimbs(bits);
            char specifier = format.IsEmpty ? 'G' : char.ToUpperInvariant(format[0]);
            bool standard = format.IsEmpty || char.IsAsciiLetter(format[0]) && !format[1..].ContainsAnyExceptInRange('0', '9');
            bool hex = standard && specifier == 'X', binary = standard && specifier == 'B';
            long digits = binary ? bits + 1 : hex ? (bits + 4) / 4 : (bits * 302 + 999) / 1000 + 1;
            long size = digits;
            if (standard)
            {
                long precision = format.Length > 1 ? DecimalExponent(format[1..]) : 0;
                if (specifier is 'C' or 'N' or 'P' or 'F' or 'E')
                {
                    long separators = specifier switch
                    {
                        'C' => info.CurrencyGroupSeparator.Length,
                        'N' => info.NumberGroupSeparator.Length,
                        'P' => info.PercentGroupSeparator.Length,
                        _ => 0
                    };
                    size += (digits + 2) * separators + Math.Max(precision, 99) +
                        Math.Max(info.CurrencyDecimalSeparator.Length, Math.Max(info.PercentDecimalSeparator.Length, info.NumberDecimalSeparator.Length)) +
                        Math.Max(info.CurrencySymbol.Length, info.PercentSymbol.Length) + 8;
                }
                else size = Math.Max(size, precision);
            }
            else
            {
                // Each percent or per-mille also shifts the decimal position. A custom format may
                // repeat a multi-character culture symbol or insert group separators between digits.
                long scaledDigits = digits, symbols = format.Length;
                bool grouping = false;
                foreach (char ch in format)
                {
                    switch (ch)
                    {
                        case '%': scaledDigits += 2; symbols += info.PercentSymbol.Length; break;
                        case '‰': scaledDigits += 3; symbols += info.PerMilleSymbol.Length; break;
                        case ',': grouping = true; break;
                    }
                }
                size = scaledDigits + symbols + info.NumberDecimalSeparator.Length +
                    (grouping ? (scaledDigits + format.Length) * info.NumberGroupSeparator.Length : 0);
            }
            if (!binary && !hex) size += Math.Max(info.PositiveSign.Length, info.NegativeSign.Length);
            if (size > MaxCollectionLength) throw new VmLimitException("BigInteger formatted text exceeds the mod size limit.");
            ChargeBigInteger(vm, bits, format.Length + size + (binary || hex ? limbs : limbs * limbs));
            return info;
        }
    }
}
