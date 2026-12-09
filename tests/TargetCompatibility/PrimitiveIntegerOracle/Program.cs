using System.Globalization;
using System.Numerics;
using System.Text;
using ManagedILInterpreter;

int comparisons = 0, failures = 0;
var random = new Random(94201);
Check<byte>(); Check<sbyte>(); Check<char>(); Check<short>(); Check<ushort>();
Check<int>(); Check<uint>(); Check<long>(); Check<ulong>(); Check<nint>(); Check<nuint>();
Console.WriteLine($"Primitive generic integer oracle: {comparisons} comparisons, {failures} failures.");
return failures == 0 ? 0 : 1;

static T ParseString<T>(string text, IFormatProvider info) where T : IParsable<T> => T.Parse(text, info);
static bool TryParseString<T>(string? text, IFormatProvider info, out T value) where T : struct, IParsable<T> =>
    T.TryParse(text, info, out value);

void Check<T>() where T : struct, IBinaryInteger<T>, IMinMaxValue<T>
{
    if (!PortablePrimitiveInteger.TryGet(typeof(T).FullName, out var adapter)) throw new InvalidOperationException();
    var pool = Enumerable.Range(0, 7).Select(i => T.CreateTruncating(i - 3)).Concat(
        [T.MinValue, T.MaxValue, T.MinValue + T.One, T.MaxValue - T.One]).ToArray();
    CheckCreation<byte>(); CheckCreation<sbyte>(); CheckCreation<char>(); CheckCreation<short>(); CheckCreation<ushort>();
    CheckCreation<int>(); CheckCreation<uint>(); CheckCreation<long>(); CheckCreation<ulong>(); CheckCreation<nint>(); CheckCreation<nuint>();
    CheckCreation<Int128>(); CheckCreation<UInt128>(); CheckCreation<BigInteger>();
    CheckCreation<Half>(); CheckCreation<float>(); CheckCreation<double>(); CheckCreation<decimal>();
    CheckParsing();
    byte[] memory = new byte[8];
    for (int i = 0; i < 3000; i++)
    {
        T Next(int index)
        {
            if (i < pool.Length * pool.Length)
                return pool[(index == 0 ? i / pool.Length : i % pool.Length)];
            random.NextBytes(memory);
            return T.CreateTruncating(BitConverter.ToUInt64(memory));
        }
        T a = Next(0), b = Next(1);
        int shift = i < 150 ? i - 75 : unchecked((int)random.NextInt64());
        CheckCase("IAdditionOperators`3", "op_Addition", () => a + b, a, b);
        CheckCase("IAdditionOperators`3", "op_CheckedAddition", () => checked(a + b), a, b);
        CheckCase("ISubtractionOperators`3", "op_Subtraction", () => a - b, a, b);
        CheckCase("ISubtractionOperators`3", "op_CheckedSubtraction", () => checked(a - b), a, b);
        CheckCase("IMultiplyOperators`3", "op_Multiply", () => a * b, a, b);
        CheckCase("IMultiplyOperators`3", "op_CheckedMultiply", () => checked(a * b), a, b);
        CheckCase("IDivisionOperators`3", "op_Division", () => a / b, a, b);
        CheckCase("IDivisionOperators`3", "op_CheckedDivision", () => checked(a / b), a, b);
        CheckCase("IModulusOperators`3", "op_Modulus", () => a % b, a, b);
        CheckCase("IUnaryPlusOperators`2", "op_UnaryPlus", () => +a, a);
        CheckCase("IUnaryNegationOperators`2", "op_UnaryNegation", () => -a, a);
        CheckCase("IUnaryNegationOperators`2", "op_CheckedUnaryNegation", () => checked(-a), a);
        CheckCase("IIncrementOperators`1", "op_Increment", () => { T x = a; return ++x; }, a);
        CheckCase("IIncrementOperators`1", "op_CheckedIncrement", () => { T x = a; return checked(++x); }, a);
        CheckCase("IDecrementOperators`1", "op_Decrement", () => { T x = a; return --x; }, a);
        CheckCase("IDecrementOperators`1", "op_CheckedDecrement", () => { T x = a; return checked(--x); }, a);
        CheckCase("IEqualityOperators`3", "op_Equality", () => a == b, a, b);
        CheckCase("IEqualityOperators`3", "op_Inequality", () => a != b, a, b);
        CheckCase("IComparisonOperators`3", "op_LessThan", () => a < b, a, b);
        CheckCase("IComparisonOperators`3", "op_LessThanOrEqual", () => a <= b, a, b);
        CheckCase("IComparisonOperators`3", "op_GreaterThan", () => a > b, a, b);
        CheckCase("IComparisonOperators`3", "op_GreaterThanOrEqual", () => a >= b, a, b);
        CheckCase("IAdditiveIdentity`2", "get_AdditiveIdentity", () => T.AdditiveIdentity);
        CheckCase("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity", () => T.MultiplicativeIdentity);
        CheckCase("INumber`1", "Clamp", () => T.Clamp(a, T.One, b), a, T.One, b);
        CheckCase("INumber`1", "ClampNative", () => T.ClampNative(a, T.One, b), a, T.One, b);
        CheckCase("INumber`1", "CopySign", () => T.CopySign(a, b), a, b);
        CheckCase("INumber`1", "Max", () => T.Max(a, b), a, b);
        CheckCase("INumber`1", "MaxNative", () => T.MaxNative(a, b), a, b);
        CheckCase("INumber`1", "MaxNumber", () => T.MaxNumber(a, b), a, b);
        CheckCase("INumber`1", "Min", () => T.Min(a, b), a, b);
        CheckCase("INumber`1", "MinNative", () => T.MinNative(a, b), a, b);
        CheckCase("INumber`1", "MinNumber", () => T.MinNumber(a, b), a, b);
        CheckCase("INumber`1", "Sign", () => T.Sign(a), a);
        CheckCase("INumberBase`1", "get_Zero", () => T.Zero);
        CheckCase("INumberBase`1", "get_One", () => T.One);
        CheckCase("INumberBase`1", "get_Radix", () => T.Radix);
        CheckCase("INumberBase`1", "Abs", () => T.Abs(a), a);
        CheckCase("INumberBase`1", "IsCanonical", () => T.IsCanonical(a), a);
        CheckCase("INumberBase`1", "IsComplexNumber", () => T.IsComplexNumber(a), a);
        CheckCase("INumberBase`1", "IsEvenInteger", () => T.IsEvenInteger(a), a);
        CheckCase("INumberBase`1", "IsFinite", () => T.IsFinite(a), a);
        CheckCase("INumberBase`1", "IsImaginaryNumber", () => T.IsImaginaryNumber(a), a);
        CheckCase("INumberBase`1", "IsInfinity", () => T.IsInfinity(a), a);
        CheckCase("INumberBase`1", "IsInteger", () => T.IsInteger(a), a);
        CheckCase("INumberBase`1", "IsNaN", () => T.IsNaN(a), a);
        CheckCase("INumberBase`1", "IsNegative", () => T.IsNegative(a), a);
        CheckCase("INumberBase`1", "IsNegativeInfinity", () => T.IsNegativeInfinity(a), a);
        CheckCase("INumberBase`1", "IsNormal", () => T.IsNormal(a), a);
        CheckCase("INumberBase`1", "IsOddInteger", () => T.IsOddInteger(a), a);
        CheckCase("INumberBase`1", "IsPositive", () => T.IsPositive(a), a);
        CheckCase("INumberBase`1", "IsPositiveInfinity", () => T.IsPositiveInfinity(a), a);
        CheckCase("INumberBase`1", "IsRealNumber", () => T.IsRealNumber(a), a);
        CheckCase("INumberBase`1", "IsSubnormal", () => T.IsSubnormal(a), a);
        CheckCase("INumberBase`1", "IsZero", () => T.IsZero(a), a);
        CheckCase("INumberBase`1", "MaxMagnitude", () => T.MaxMagnitude(a, b), a, b);
        CheckCase("INumberBase`1", "MaxMagnitudeNumber", () => T.MaxMagnitudeNumber(a, b), a, b);
        CheckCase("INumberBase`1", "MinMagnitude", () => T.MinMagnitude(a, b), a, b);
        CheckCase("INumberBase`1", "MinMagnitudeNumber", () => T.MinMagnitudeNumber(a, b), a, b);
        CheckCase("INumberBase`1", "MultiplyAddEstimate", () => T.MultiplyAddEstimate(a, b, a), a, b, a);
        CheckCase("IMinMaxValue`1", "get_MinValue", () => T.MinValue);
        CheckCase("IMinMaxValue`1", "get_MaxValue", () => T.MaxValue);
        CheckCase("IBinaryNumber`1", "get_AllBitsSet", () => T.AllBitsSet);
        CheckCase("IBinaryNumber`1", "IsPow2", () => T.IsPow2(a), a);
        CheckCase("IBinaryNumber`1", "Log2", () => T.Log2(a), a);
        CheckCase("IBitwiseOperators`3", "op_BitwiseAnd", () => a & b, a, b);
        CheckCase("IBitwiseOperators`3", "op_BitwiseOr", () => a | b, a, b);
        CheckCase("IBitwiseOperators`3", "op_ExclusiveOr", () => a ^ b, a, b);
        CheckCase("IBitwiseOperators`3", "op_OnesComplement", () => ~a, a);
        CheckCase("IShiftOperators`3", "op_LeftShift", () => a << shift, a, shift);
        CheckCase("IShiftOperators`3", "op_RightShift", () => a >> shift, a, shift);
        CheckCase("IShiftOperators`3", "op_UnsignedRightShift", () => a >>> shift, a, shift);
        CheckCase("IBinaryInteger`1", "DivRem", () => { var p = T.DivRem(a, b); return new PortablePrimitiveInteger.Pair(p.Quotient, p.Remainder); }, a, b);
        CheckCase("IBinaryInteger`1", "LeadingZeroCount", () => T.LeadingZeroCount(a), a);
        CheckCase("IBinaryInteger`1", "TrailingZeroCount", () => T.TrailingZeroCount(a), a);
        CheckCase("IBinaryInteger`1", "PopCount", () => T.PopCount(a), a);
        CheckCase("IBinaryInteger`1", "RotateLeft", () => T.RotateLeft(a, shift), a, shift);
        CheckCase("IBinaryInteger`1", "RotateRight", () => T.RotateRight(a, shift), a, shift);
        byte[] data = new byte[random.Next(0, 25)];
        random.NextBytes(data);
        foreach (bool big in new bool[] { false, true })
        foreach (bool unsigned in new bool[] { false, true })
        {
            bool success = big ? T.TryReadBigEndian(data, unsigned, out var number) : T.TryReadLittleEndian(data, unsigned, out number);
            bool portable = adapter.TryRead(data, big, unsigned, out object other);
            Compare($"endian {big}/{unsigned} [{Convert.ToHexString(data)}]", (success, (object)number), (portable, other));
        }
    }

    void CheckParsing()
    {
        string?[] fixtures = [null, "", "1", "-", "  ", "  ", "-0", "-11", "+42", " +42 ", "42 ",
            "+0001", "++1", "255", "256", "32767", "32768", "65535", "65536", "2147483647", "2147483648",
            "4294967295", "4294967296", "9223372036854775807", "9223372036854775808", "18446744073709551615", "18446744073709551616",
            "-9223372036854775808", "1,234", "1.00", "1E3", "1E-3", "$4", "4¤", "(3)", "A", "À", "🙂", "\0",
            "1111111111111111111111111111111111111111111111111111111111111111", "1" + new string('0', 64),
            "000100", "01  ", "0b100", "0B0101", " 1011", "\0"+"1", "1"+"\0", "1"+"\0"+" ", "1"+"\0"+"\0",
            new string('1', 100) + "f", "Ff", "ffff", "F00D", "000000FFFFFFFFFFFFFFFF", "FFFFFFFFFFFFFFFFF",
            "123456789012345678901234567890", "١٢٣", "\ud800", "\udc00"];
        NumberStyles?[] styles = [null, NumberStyles.None, NumberStyles.Integer, NumberStyles.Number, NumberStyles.Any,
            NumberStyles.BinaryNumber, NumberStyles.HexNumber, NumberStyles.AllowBinarySpecifier, NumberStyles.Currency,
            NumberStyles.HexNumber | NumberStyles.AllowLeadingSign, NumberStyles.BinaryNumber | NumberStyles.AllowLeadingSign,
            (NumberStyles)int.MaxValue];
        var custom = new NumberFormatInfo { NegativeSign = "−", PositiveSign = "＋", NumberGroupSeparator = "·",
            NumberDecimalSeparator = "٫", CurrencySymbol = "¤" };
        foreach (var info in new[] { CultureInfo.InvariantCulture.NumberFormat, custom })
        foreach (var text in fixtures.Concat(["−12", "＋12", "1·2", "40٫0", "1٫2"]))
        foreach (NumberStyles? style in styles)
        {
            string label = "parse /" + style + "/ " + text;
            Compare(label + " string", Outcome(() => style is { } st ? T.Parse(text!, st, info) : ParseString<T>(text!, info)),
                Outcome(() => { adapter.ParseText(text, style, info, false, out var result); return result; }));
            Compare(label + " try string", Outcome(() =>
            {
                bool ok = style is { } st ? T.TryParse(text, st, info, out var value) : TryParseString<T>(text, info, out value);
                return (ok, (object)value);
            }), Outcome(() => (adapter.ParseText(text, style, info, true, out var result), result)));
            if (text != null)
            {
                Compare(label + " char span", Outcome(() => style is { } st ? T.Parse(text.AsSpan(), st, info) : T.Parse(text.AsSpan(), info)),
                    Outcome(() => { adapter.ParseText(text, style, info, false, out var result); return result; }));
                Compare(label + " try char span", Outcome(() =>
                {
                    bool ok = style is { } st ? T.TryParse(text.AsSpan(), st, info, out var value) : T.TryParse(text.AsSpan(), info, out value);
                    return (ok, (object)value);
                }), Outcome(() => (adapter.ParseText(text, style, info, true, out var result), result)));
                CheckUtf8(Encoding.UTF8.GetBytes(text), style, info);
            }
        }
        byte[][] invalid = [[0xc0], [0xf0, 0x80, 0x80, 0x80], [0xc2], [0xff], [49, 0, 0xff], [0xed, 0xa0, 0x80],
            [0xf4, 0x90, 0x80, 0x80], [0xef, 0xbb, 0xbf, 52], [0x80, 51]];
        foreach (var utf in invalid) foreach (var style in styles) CheckUtf8(utf, style, CultureInfo.InvariantCulture);

        void CheckUtf8(byte[] utf8, NumberStyles? style, IFormatProvider info)
        {
            string label = "utf8 /" + style + "/ " + Convert.ToHexString(utf8);
            Compare(label, Outcome(() => style is { } st ? T.Parse(utf8, st, info) : T.Parse(utf8, info)),
                Outcome(() => { adapter.ParseUtf8(utf8, style, info, false, out var result); return result; }));
            Compare(label + " try", Outcome(() =>
            {
                bool ok = style is { } st ? T.TryParse(utf8, st, info, out var value) : T.TryParse(utf8, info, out value);
                return (ok, (object)value);
            }), Outcome(() => (adapter.ParseUtf8(utf8, style, info, true, out var result), result)));
        }
    }

    void CheckCreation<TSource>() where TSource : struct, INumberBase<TSource>
    {
        var values = new List<TSource>();
        foreach (var n in new Int128[] { -1, -2, 0, 1, 2, 255, 256, short.MinValue, ushort.MaxValue, int.MinValue,
            int.MaxValue, uint.MaxValue, long.MinValue, long.MaxValue, ulong.MaxValue, Int128.MinValue, Int128.MaxValue })
            values.Add(TSource.CreateTruncating(n));
        foreach (double d in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0.5, -1.5, 1.5,
            127.99, 128.01, -128.9, 255.99, 256.01, 2147483647.9, -2147483648.9, 18446744073709549568.0,
            Math.BitDecrement(Math.Pow(2, 63)), Math.Pow(2, 64), Math.Pow(2, 128) })
        {
            try { values.Add(TSource.CreateSaturating(d)); } catch (OverflowException) { }
        }

        byte[] bytes = new byte[8];
        for (int i = 0; i < 125; i++)
        {
            random.NextBytes(bytes);
            ulong bits = BitConverter.ToUInt64(bytes);
            if (typeof(TSource) == typeof(double)) values.Add((TSource)(object)BitConverter.UInt64BitsToDouble(bits));
            else if (typeof(TSource) == typeof(float)) values.Add((TSource)(object)BitConverter.UInt32BitsToSingle((uint)bits));
            else if (typeof(TSource) == typeof(Half)) values.Add((TSource)(object)BitConverter.UInt16BitsToHalf((ushort)bits));
            else if (typeof(TSource) == typeof(decimal)) values.Add((TSource)(object)new decimal((int)bits, (int)(bits >> 32), i, (bits & 1) != 0, (byte)(i % 29)));
            else if (typeof(TSource) == typeof(BigInteger)) values.Add((TSource)(object)(new BigInteger(unchecked((long)bits)) << i));
            else values.Add(TSource.CreateTruncating(((Int128)unchecked((long)bits) << 43) | (bits >> 8)));
        }
        foreach (var x in values)
        {
            object input = x;
            object portable = input switch
            {
                Int128 n => new PortableInt128(unchecked((ulong)(n >> 64)), unchecked((ulong)n)),
                UInt128 n => new PortableUInt128((ulong)(n >> 64), unchecked((ulong)n)),
                Half n => PortableHalf.FromBits(BitConverter.HalfToUInt16Bits(n)),
                _ => input
            };
            foreach (string method in new[] { "CreateChecked", "CreateSaturating", "CreateTruncating" })
            {
                Compare($"{method}<{typeof(TSource).Name}>({x})", Outcome(() => method switch
                {
                    "CreateChecked" => T.CreateChecked(x),
                    "CreateSaturating" => T.CreateSaturating(x),
                    _ => T.CreateTruncating(x)
                }), Outcome(() => adapter.Create(typeof(TSource).FullName, method, portable)));
            }
        }
    }

    void CheckCase(string contract, string name, Func<object?> framework, params object?[] input) =>
        Compare($"{name} ({string.Join(",", input)})", Outcome(framework), Outcome(() => adapter.Invoke(contract, name, input)));

    void Compare(string label, object? framework, object? portable)
    {
        comparisons++;
        if (!Equals(framework, portable) && ++failures <= 45)
            Console.Error.WriteLine($"{typeof(T).Name} {label}: {framework} ({framework?.GetType().Name}) != {portable} ({portable?.GetType().Name})");
    }

    static object? Outcome(Func<object?> run)
    {
        try { return run(); }
        catch (Exception e) { return (e.GetType(), (e as ArgumentException)?.ParamName); }
    }
}
