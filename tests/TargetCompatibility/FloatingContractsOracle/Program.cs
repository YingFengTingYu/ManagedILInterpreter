using System.Numerics;
using ManagedILInterpreter;
int total = 0, failures = 0;
var observed = new Dictionary<string, (int Count, string Example)>();
var random = new Random(2245);
Check<Half>();
Check<float>();
Check<double>();
Console.WriteLine($"Closed IEEE oracle: {total} comparisons, {failures} differences.");
foreach (var (name, (count, example)) in observed.OrderBy(x => x.Key))
    Console.Error.WriteLine($"{name}: {count} differences, first {example}");
return failures == 0 ? 0 : 1;

void Check<T>() where T : struct, IFloatingPointIeee754<T>, IBinaryNumber<T>, IMinMaxValue<T>
{
    var port = PortableFloatingContracts.For(typeof(T).FullName!);
    T[] seeds = [T.Zero, T.NegativeZero, T.One, -T.One, T.Epsilon, -T.Epsilon, T.MaxValue, T.MinValue, T.PositiveInfinity,
        T.NegativeInfinity, T.NaN, T.CreateChecked(0.125), T.CreateChecked(-0.5), T.CreateChecked(2.75), T.CreateChecked(-9.25),
        T.CreateChecked(15.999), T.CreateChecked(0.999), T.CreateChecked(1.001)];

    for (int i = 0; i < 2400; i++)
    {
        T a = Sample(i);
        T b = Sample(i < seeds.Length * seeds.Length ? i / seeds.Length : i);
        T c = Sample(i + 7);
        int intArgument = i < 70 ? i - 35 : random.Next(-1200, 1200);
        Slot("IAdditionOperators`3", "op_Addition", () => a + b, a, b);
        Slot("ISubtractionOperators`3", "op_Subtraction", () => a - b, a, b);
        Slot("IMultiplyOperators`3", "op_Multiply", () => a * b, a, b);
        Slot("IDivisionOperators`3", "op_Division", () => a / b, a, b);
        Slot("IModulusOperators`3", "op_Modulus", () => a % b, a, b);
        Slot("IUnaryPlusOperators`2", "op_UnaryPlus", () => +a, a);
        Slot("IUnaryNegationOperators`2", "op_UnaryNegation", () => -a, a);
        Slot("IIncrementOperators`1", "op_Increment", () => { var n = a; return ++n; }, a);
        Slot("IDecrementOperators`1", "op_Decrement", () => { var n = a; return --n; }, a);
        Slot("IEqualityOperators`3", "op_Equality", () => a == b, a, b);
        Slot("IEqualityOperators`3", "op_Inequality", () => a != b, a, b);
        Slot("IComparisonOperators`3", "op_LessThan", () => a < b, a, b);
        Slot("IComparisonOperators`3", "op_LessThanOrEqual", () => a <= b, a, b);
        Slot("IComparisonOperators`3", "op_GreaterThan", () => a > b, a, b);
        Slot("IComparisonOperators`3", "op_GreaterThanOrEqual", () => a >= b, a, b);
        Slot("IAdditiveIdentity`2", "get_AdditiveIdentity", () => T.AdditiveIdentity);
        Slot("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity", () => T.MultiplicativeIdentity);
        Slot("ISignedNumber`1", "get_NegativeOne", () => T.NegativeOne);
        Slot("IMinMaxValue`1", "get_MaxValue", () => T.MaxValue);
        Slot("IMinMaxValue`1", "get_MinValue", () => T.MinValue);
        Slot("INumber`1", "Clamp", () => T.Clamp(a, b, c), a, b, c);
        Slot("INumber`1", "ClampNative", () => T.ClampNative(a, b, c), a, b, c);
        Slot("INumber`1", "CopySign", () => T.CopySign(a, b), a, b);
        Slot("INumber`1", "Max", () => T.Max(a, b), a, b);
        Slot("INumber`1", "MaxNative", () => T.MaxNative(a, b), a, b);
        Slot("INumber`1", "MaxNumber", () => T.MaxNumber(a, b), a, b);
        Slot("INumber`1", "Min", () => T.Min(a, b), a, b);
        Slot("INumber`1", "MinNative", () => T.MinNative(a, b), a, b);
        Slot("INumber`1", "MinNumber", () => T.MinNumber(a, b), a, b);
        Slot("INumber`1", "Sign", () => T.Sign(a), a);
        Base("get_Radix", () => T.Radix);
        Base("get_Zero", () => T.Zero);
        Base("get_One", () => T.One);
        Base("Abs", () => T.Abs(a), a);
        Base("IsCanonical", () => T.IsCanonical(a), a);
        Base("IsComplexNumber", () => T.IsComplexNumber(a), a);
        Base("IsImaginaryNumber", () => T.IsImaginaryNumber(a), a);
        Base("IsEvenInteger", () => T.IsEvenInteger(a), a);
        Base("IsOddInteger", () => T.IsOddInteger(a), a);
        Base("IsFinite", () => T.IsFinite(a), a);
        Base("IsInfinity", () => T.IsInfinity(a), a);
        Base("IsInteger", () => T.IsInteger(a), a);
        Base("IsNaN", () => T.IsNaN(a), a);
        Base("IsNegative", () => T.IsNegative(a), a);
        Base("IsNegativeInfinity", () => T.IsNegativeInfinity(a), a);
        Base("IsPositive", () => T.IsPositive(a), a);
        Base("IsPositiveInfinity", () => T.IsPositiveInfinity(a), a);
        Base("IsNormal", () => T.IsNormal(a), a);
        Base("IsSubnormal", () => T.IsSubnormal(a), a);
        Base("IsRealNumber", () => T.IsRealNumber(a), a);
        Base("IsZero", () => T.IsZero(a), a);
        Base("MaxMagnitude", () => T.MaxMagnitude(a, b), a, b);
        Base("MaxMagnitudeNumber", () => T.MaxMagnitudeNumber(a, b), a, b);
        Base("MinMagnitude", () => T.MinMagnitude(a, b), a, b);
        Base("MinMagnitudeNumber", () => T.MinMagnitudeNumber(a, b), a, b);
        Base("MultiplyAddEstimate", () => T.MultiplyAddEstimate(a, b, c), a, b, c);
        Slot("IFloatingPointConstants`1", "get_E", () => T.E);
        Slot("IFloatingPointConstants`1", "get_Pi", () => T.Pi);
        Slot("IFloatingPointConstants`1", "get_Tau", () => T.Tau);
        Slot("IFloatingPoint`1", "Ceiling", () => T.Ceiling(a), a);
        Slot("IFloatingPoint`1", "Floor", () => T.Floor(a), a);
        Slot("IFloatingPoint`1", "Truncate", () => T.Truncate(a), a);
        foreach (int digits in new[] { 0, 2, 5, 7, 15, -1 })
        foreach (var mode in Enum.GetValues<MidpointRounding>().Append((MidpointRounding)5))
            Slot("IFloatingPoint`1", "Round", () => T.Round(a, digits, mode), a, digits, (int)mode);
        Ieee("get_Epsilon", () => T.Epsilon);
        Ieee("get_NaN", () => T.NaN);
        Ieee("get_PositiveInfinity", () => T.PositiveInfinity);
        Ieee("get_NegativeInfinity", () => T.NegativeInfinity);
        Ieee("get_NegativeZero", () => T.NegativeZero);
        Ieee("BitDecrement", () => T.BitDecrement(a), a);
        Ieee("BitIncrement", () => T.BitIncrement(a), a);
        Ieee("ReciprocalEstimate", () => T.ReciprocalEstimate(a), a);
        Ieee("ReciprocalSqrtEstimate", () => T.ReciprocalSqrtEstimate(a), a);
        Ieee("ILogB", () => T.ILogB(a), a);
        Ieee("FusedMultiplyAdd", () => T.FusedMultiplyAdd(a, b, c), a, b, c);
        Ieee("Lerp", () => T.Lerp(a, b, c), a, b, c);
        Ieee("Atan2", () => T.Atan2(a, b), a, b);
        Ieee("Atan2Pi", () => T.Atan2Pi(a, b), a, b);
        Ieee("Ieee754Remainder", () => T.Ieee754Remainder(a, b), a, b);
        Ieee("ScaleB", () => T.ScaleB(a, intArgument), a, intArgument);
        Slot("IBinaryNumber`1", "get_AllBitsSet", () => T.AllBitsSet);
        Slot("IBinaryNumber`1", "IsPow2", () => T.IsPow2(a), a);
        Slot("IBinaryNumber`1", "Log2", () => BinaryLog(a), a);
        Slot("IBitwiseOperators`3", "op_BitwiseAnd", () => a & b, a, b);
        Slot("IBitwiseOperators`3", "op_BitwiseOr", () => a | b, a, b);
        Slot("IBitwiseOperators`3", "op_ExclusiveOr", () => a ^ b, a, b);
        Slot("IBitwiseOperators`3", "op_OnesComplement", () => ~a, a);
        Slot("IRootFunctions`1", "RootN", () => T.RootN(a, intArgument), a, intArgument);
        Slot("IRootFunctions`1", "Hypot", () => T.Hypot(a, b), a, b);
        Slot("IRootFunctions`1", "Cbrt", () => T.Cbrt(a), a);
        Slot("IRootFunctions`1", "Sqrt", () => T.Sqrt(a), a);
        Slot("IPowerFunctions`1", "Pow", () => T.Pow(a, b), a, b);
        Slot("ILogarithmicFunctions`1", "Log", () => T.Log(a, b), a, b);
        Slot("ILogarithmicFunctions`1", "Log", () => T.Log(a), a);
        Slot("ILogarithmicFunctions`1", "LogP1", () => T.LogP1(a), a);
        Slot("ILogarithmicFunctions`1", "Log2", () => Log(a), a);
        Slot("ILogarithmicFunctions`1", "Log2P1", () => T.Log2P1(a), a);
        Slot("ILogarithmicFunctions`1", "Log10", () => T.Log10(a), a);
        Slot("ILogarithmicFunctions`1", "Log10P1", () => T.Log10P1(a), a);
        Slot("IExponentialFunctions`1", "Exp", () => T.Exp(a), a);
        Slot("IExponentialFunctions`1", "Exp2", () => T.Exp2(a), a);
        Slot("IExponentialFunctions`1", "Exp10", () => T.Exp10(a), a);
        Slot("IExponentialFunctions`1", "ExpM1", () => T.ExpM1(a), a);
        Slot("IExponentialFunctions`1", "Exp2M1", () => T.Exp2M1(a), a);
        Slot("IExponentialFunctions`1", "Exp10M1", () => T.Exp10M1(a), a);
        Slot("IHyperbolicFunctions`1", "Acosh", () => T.Acosh(a), a);
        Slot("IHyperbolicFunctions`1", "Asinh", () => T.Asinh(a), a);
        Slot("IHyperbolicFunctions`1", "Atanh", () => T.Atanh(a), a);
        Slot("IHyperbolicFunctions`1", "Cosh", () => T.Cosh(a), a);
        Slot("IHyperbolicFunctions`1", "Sinh", () => T.Sinh(a), a);
        Slot("IHyperbolicFunctions`1", "Tanh", () => T.Tanh(a), a);
        Trig("Sin", () => T.Sin(a), a); Trig("SinPi", () => T.SinPi(a), a);
        Trig("Cos", () => T.Cos(a), a); Trig("CosPi", () => T.CosPi(a), a);
        Trig("Tan", () => T.Tan(a), a); Trig("TanPi", () => T.TanPi(a), a);
        Trig("Asin", () => T.Asin(a), a); Trig("AsinPi", () => T.AsinPi(a), a);
        Trig("Acos", () => T.Acos(a), a); Trig("AcosPi", () => T.AcosPi(a), a);
        Trig("Atan", () => T.Atan(a), a); Trig("AtanPi", () => T.AtanPi(a), a);
        Trig("DegreesToRadians", () => T.DegreesToRadians(a), a);
        Trig("RadiansToDegrees", () => T.RadiansToDegrees(a), a);
        Trig("SinCos", () => T.SinCos(a), a);
        Trig("SinCosPi", () => T.SinCosPi(a), a);
        long bits = random.NextInt64();
        Create((sbyte)bits); Create((byte)bits); Create((short)bits); Create((ushort)bits);
        Create((char)bits); Create((int)bits); Create((uint)bits); Create(bits); Create((ulong)bits);
        Create((nint)bits); Create((nuint)bits);
        Create(BitConverter.Int32BitsToSingle((int)bits)); Create(BitConverter.Int64BitsToDouble(bits));
        Create(BitConverter.UInt16BitsToHalf((ushort)bits));
        Create(new decimal((int)bits, (int)(bits >> 32), (int)random.NextInt64(), (bits & 1) != 0, (byte)(bits % 29)));
        var si = new Int128((ulong)random.NextInt64() | (i % 2 == 0 ? 1UL << 63 : 0), (ulong)bits);
        Create(si);
        var ui = new UInt128((ulong)random.NextInt64() | (i % 2 == 0 ? 1UL << 63 : 0), (ulong)bits);
        Create(ui);
        Create(new BigInteger(bits) << (int)(bits & 127));
    }

    T Sample(int index)
    {
        if (index < seeds.Length * seeds.Length) return seeds[index % seeds.Length];
        long bits = random.NextInt64();
        return typeof(T) == typeof(Half) ? (T)(object)BitConverter.UInt16BitsToHalf((ushort)bits) :
            typeof(T) == typeof(float) ? (T)(object)BitConverter.Int32BitsToSingle((int)bits) :
            (T)(object)BitConverter.Int64BitsToDouble(bits ^ ((bits & 1) == 0 ? 0 : long.MinValue));
    }

    void Base(string name, Func<object?> native, params object?[] args) => Slot("INumberBase`1", name, native, args);
    void Ieee(string name, Func<object?> native, params object?[] args) => Slot("IFloatingPointIeee754`1", name, native, args);
    void Trig(string name, Func<object?> native, params object?[] args) => Slot("ITrigonometricFunctions`1", name, native, args);
    void Slot(string owner, string name, Func<object?> native, params object?[] args)
    {
        Same(typeof(T).Name + "." + owner + "." + name, args, native, () => port.Invoke(owner, name, args.Select(Adapt).ToArray()));
    }

    void Create<U>(U value) where U : INumberBase<U>
    {
        string key = typeof(T).Name + ".Create from " + typeof(U).Name;
        Same(key, [value], () => T.CreateChecked(value), () => port.Create(Adapt(value)));
        Same(key, [value], () => T.CreateSaturating(value), () => port.Create(Adapt(value)));
        Same(key, [value], () => T.CreateTruncating(value), () => port.Create(Adapt(value)));
    }

    static object? Adapt(object? value) => value switch
    {
        Half h => PortableHalf.FromBits(BitConverter.HalfToUInt16Bits(h)),
        Int128 n => new PortableInt128(unchecked((ulong)(n >> 64)), unchecked((ulong)n)),
        UInt128 n => new PortableUInt128((ulong)(n >> 64), (ulong)n), _ => value
    };
}
static T Log<T>(T value) where T : ILogarithmicFunctions<T> => T.Log2(value);
static T BinaryLog<T>(T value) where T : IBinaryNumber<T> => T.Log2(value);
void Same(string name, object?[] arguments, Func<object?> expected, Func<object?> actual)
{
    total++;
    object? a = Outcome(expected), b = Outcome(actual);
    if (Equals(a, b)) return;
    failures++;
    observed[name] = observed.TryGetValue(name, out var old) ? (old.Count + 1, old.Example) :
        (1, $"{string.Join(", ", arguments)}: {a} != {b}");
}
static object? Outcome(Func<object?> run)
{
    try { return Normalize(run()); } catch (Exception ex) { return (ex.GetType(), (ex as ArgumentException)?.ParamName); }
}
static object? Normalize(object? value) => value switch
{
    Half h => Half.IsNaN(h) ? "<NaN>" : BitConverter.HalfToUInt16Bits(h),
    PortableHalf h => PortableHalf.IsNaN(h) ? "<NaN>" : h.Bits,
    float f => float.IsNaN(f) ? "<NaN>" : BitConverter.SingleToUInt32Bits(f),
    double d => double.IsNaN(d) ? "<NaN>" : BitConverter.DoubleToUInt64Bits(d),
    ValueTuple<Half, Half> pair => (Normalize(pair.Item1), Normalize(pair.Item2)),
    ValueTuple<float, float> pair => (Normalize(pair.Item1), Normalize(pair.Item2)),
    ValueTuple<double, double> pair => (Normalize(pair.Item1), Normalize(pair.Item2)),
    PortableFloatingContracts.Pair pair => (Normalize(pair.First), Normalize(pair.Second)),
    _ => value
};
