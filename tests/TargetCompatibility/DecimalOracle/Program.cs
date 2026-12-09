using System.Globalization;
using System.Numerics;
using System.Text;
using ManagedILInterpreter;
using P = ManagedILInterpreter.PortableDecimalNumber;

int compared = 0, failures = 0;
var random = new Random(1547);
decimal zero = new decimal(0, 0, 0, true, 0);
decimal scaledZero = new decimal(0, 0, 0, true, 13);
decimal[] corpus = [0m, zero, scaledZero, 1m, 1.00m, 10.000m, -1m, -1.00m, decimal.MinValue, decimal.MaxValue,
    0.5m, 1.5m, -0.5m, -1.5m, 0.1m, -0.1m, 65535.8500m, -65535.8500m];
foreach (decimal x in corpus.Concat(Enumerable.Range(0, 18_000).Select(_ => Next())))
{
    decimal y = (compared % 5) switch { 0 => x, 1 => -x, 2 => scaledZero, _ => Next() };
    decimal z = Next();
    Slot("IAdditionOperators`3", "op_Addition", () => x + y, x, y);
    Slot("IAdditionOperators`3", "op_CheckedAddition", () => checked(x + y), x, y);
    Slot("ISubtractionOperators`3", "op_Subtraction", () => x - y, x, y);
    Slot("IMultiplyOperators`3", "op_Multiply", () => x * y, x, y);
    Slot("IDivisionOperators`3", "op_Division", () => x / y, x, y);
    Slot("IModulusOperators`3", "op_Modulus", () => x % y, x, y);
    Slot("IUnaryPlusOperators`2", "op_UnaryPlus", () => +x, x);
    Slot("IUnaryNegationOperators`2", "op_UnaryNegation", () => -x, x);
    Slot("IIncrementOperators`1", "op_Increment", () => { var n = x; return ++n; }, x);
    Slot("IDecrementOperators`1", "op_Decrement", () => { var n = x; return --n; }, x);
    Slot("IEqualityOperators`3", "op_Equality", () => x == y, x, y);
    Slot("IComparisonOperators`3", "op_LessThan", () => x < y, x, y);
    Slot("INumber`1", "Clamp", () => decimal.Clamp(x, y, z), x, y, z);
    Slot("INumber`1", "ClampNative", () => ClampNative(x, y, z), x, y, z);
    Slot("INumber`1", "CopySign", () => decimal.CopySign(x, y), x, y);
    Slot("INumber`1", "Max", () => decimal.Max(x, y), x, y);
    Slot("INumber`1", "Min", () => decimal.Min(x, y), x, y);
    Slot("INumber`1", "MaxNative", () => MaxNative(x, y), x, y);
    Slot("INumber`1", "MinNative", () => MinNative(x, y), x, y);
    Slot("INumber`1", "Sign", () => decimal.Sign(x), x);
    Slot("INumberBase`1", "Abs", () => decimal.Abs(x), x);
    Slot("INumberBase`1", "IsCanonical", () => decimal.IsCanonical(x), x);
    Slot("INumberBase`1", "IsEvenInteger", () => decimal.IsEvenInteger(x), x);
    Slot("INumberBase`1", "IsOddInteger", () => decimal.IsOddInteger(x), x);
    Slot("INumberBase`1", "IsNegative", () => decimal.IsNegative(x), x);
    Slot("INumberBase`1", "IsPositive", () => decimal.IsPositive(x), x);
    Slot("INumberBase`1", "IsInteger", () => decimal.IsInteger(x), x);
    Slot("INumberBase`1", "IsZero", () => x == 0, x);
    Slot("INumberBase`1", "MaxMagnitude", () => decimal.MaxMagnitude(x, y), x, y);
    Slot("INumberBase`1", "MinMagnitude", () => decimal.MinMagnitude(x, y), x, y);
    Slot("INumberBase`1", "MultiplyAddEstimate", () => Estimate(x, y, z), x, y, z);
    Slot("IFloatingPoint`1", "Ceiling", () => decimal.Ceiling(x), x);
    Slot("IFloatingPoint`1", "Floor", () => decimal.Floor(x), x);
    Slot("IFloatingPoint`1", "Truncate", () => decimal.Truncate(x), x);
    foreach (int digits in new[] { -1, 0, 1, 2, 7, 15, 27, 28, 29 })
        foreach (MidpointRounding mode in Enum.GetValues<MidpointRounding>().Append((MidpointRounding)5))
            Same("Round", () => decimal.Round(x, digits, mode), () => P.Round(x, digits, mode));

    long bits = random.NextInt64();
    Create((sbyte)bits);
    Create((byte)bits);
    Create((short)bits);
    Create((ushort)bits);
    Create((char)bits);
    Create((int)bits);
    Create((uint)bits);
    Create(bits);
    Create((ulong)bits);
    Create((nint)bits);
    Create((nuint)bits);
    Create(x);
    Create(BitConverter.Int32BitsToSingle((int)bits));
    Create(BitConverter.Int64BitsToDouble(bits));
    Create(BitConverter.UInt16BitsToHalf((ushort)bits), PortableHalf.FromBits((ushort)bits));
    var si = new Int128((ulong)random.NextInt64(), unchecked((ulong)bits));
    Create(si, new PortableInt128(unchecked((ulong)(si >> 64)), unchecked((ulong)si)));
    var ui = new UInt128((ulong)random.NextInt64(), unchecked((ulong)bits));
    Create(ui, new PortableUInt128((ulong)(ui >> 64), unchecked((ulong)ui)));
    Create(new BigInteger(bits) << (int)(bits & 127));
}
foreach (double n in new[] { 0.0, -0.0, double.NaN, double.NegativeInfinity, double.PositiveInfinity,
    Math.Pow(2, 96), Math.BitDecrement(Math.Pow(2, 96)), -Math.Pow(2, 96), Math.BitIncrement(-Math.Pow(2, 96)) })
    Create(n);
foreach (var culture in new[] { CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("fr-FR") })
foreach (string? value in new[] { null, "", "-0.0", "٠", "-1,234.567", "1 234,50", "1 234,50", "9.9999999999999999999999999999", "1e-40",
    "79228162514264337593543950336", "-0", "3\0", "8.000000", "+0,0230", "(-0)", "É" })
foreach (var style in new[] { NumberStyles.Any, NumberStyles.Number, NumberStyles.Float, NumberStyles.AllowHexSpecifier,
    NumberStyles.BinaryNumber, NumberStyles.None, NumberStyles.Currency })
{
    Same("Parse string", () => decimal.Parse(value!, style, culture), () => { P.Parse(value, style, culture, false, out var n); return n; });
    Same("TryParse string", () => Tuple(decimal.TryParse(value, style, culture, out var n), n),
        () => Tuple(P.Parse(value, style, culture, true, out var n), n));
    if (value == null) continue;
    var data = Encoding.UTF8.GetBytes(value);
    Same("Parse UTF-8", () => decimal.Parse(data, style, culture), () => { P.ParseUtf8(data, style, culture, false, out var n); return n; });
    Same("TryParse UTF-8", () => Tuple(decimal.TryParse(data, style, culture, out var n), n),
        () => Tuple(P.ParseUtf8(data, style, culture, true, out var n), n));
}

Console.WriteLine($"Portable decimal oracle: {compared} comparisons, {failures} failures (exact decimal bits).");
return failures == 0 ? 0 : 1;

static T ClampNative<T>(T v, T a, T b) where T : INumber<T> => T.ClampNative(v, a, b);
static T MaxNative<T>(T a, T b) where T : INumber<T> => T.MaxNative(a, b);
static T MinNative<T>(T a, T b) where T : INumber<T> => T.MinNative(a, b);
static T Estimate<T>(T a, T b, T c) where T : INumberBase<T> => T.MultiplyAddEstimate(a, b, c);
decimal Next() => new(unchecked((int)random.NextInt64()), unchecked((int)random.NextInt64()), unchecked((int)random.NextInt64()),
    random.Next(0, 2) == 0, (byte)random.Next(0, 29));
static (bool, string) Tuple(bool success, decimal value) => (success, string.Join(",", decimal.GetBits(value)));
void Create<T>(T value, object? wrapped = null) where T : INumberBase<T>
{
    wrapped ??= value;
    Same("CreateChecked " + typeof(T).Name, () => decimal.CreateChecked(value), () => P.Create("CreateChecked", wrapped));
    Same("CreateSaturating " + typeof(T).Name, () => decimal.CreateSaturating(value), () => P.Create("CreateSaturating", wrapped));
    Same("CreateTruncating " + typeof(T).Name, () => decimal.CreateTruncating(value), () => P.Create("CreateTruncating", wrapped));
}
void Slot(string owner, string name, Func<object?> expected, params object?[] arguments) =>
    Same(name, expected, () => P.Invoke(owner, name, arguments));
void Same(string description, Func<object?> framework, Func<object?> portable)
{
    compared++;
    object? a = Outcome(framework), b = Outcome(portable);
    if (!Equals(a, b) && ++failures <= 50)
        Console.Error.WriteLine($"{description}: {a} != {b}");
}
static object? Outcome(Func<object?> run)
{
    try
    {
        object? value = run();
        return value is decimal d ? $"{d.ToString(CultureInfo.InvariantCulture)} [{string.Join(",", decimal.GetBits(d))}]" : value;
    }
    catch (Exception e) { return (e.GetType(), (e as ArgumentException)?.ParamName); }
}
