using System.Numerics;
using ManagedILInterpreter.PortableScalar;

namespace ManagedILInterpreter;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_MATH
// Closed scalar dispatch for hosts which cannot represent static generic-math
// constraints. A boxed result still has the guest's original scalar width.
internal readonly struct PortableFloatingContracts(int width)
{
    public static PortableFloatingContracts For(string scalar) => scalar switch
    {
        "System.Half" => new(16),
        "System.Single" => new(32),
        "System.Double" => new(64),
        _ => throw new ArgumentException("Not a floating-point scalar.", nameof(scalar))
    };

    private int Fraction => width == 16 ? 10 : width == 32 ? 23 : 52;
    private ulong SignBit => 1UL << (width - 1);
    private ulong InfinityBits => width == 16 ? 0x7c00UL : width == 32 ? 0x7f800000UL : 0x7ff0000000000000UL;
    private ulong Magnitude(ulong bits) => bits & (SignBit - 1);
    private ulong FractionMask => (1UL << Fraction) - 1;

    public object Box(double value) => width switch { 16 => (object)(PortableHalf)value, 32 => (float)value, _ => value };
    private object Unbits(ulong value) => width switch
    {
        16 => (object)PortableHalf.FromBits((ushort)value),
        32 => PortableBitConverter.UInt32BitsToSingle((uint)value),
        _ => PortableBitConverter.UInt64BitsToDouble(value)
    };

    public double Number(object? value) => (width, value) switch
    {
        (16, PortableHalf h) => (double)h,
        (32, float f) => f,
        (64, double d) => d,
        _ => throw new InvalidCastException("Expected a matching IEEE scalar.")
    };

    private ulong Raw(object? value) => (width, value) switch
    {
        (16, PortableHalf h) => h.Bits,
        (32, float f) => PortableBitConverter.SingleToUInt32Bits(f),
        (64, double d) => PortableBitConverter.DoubleToUInt64Bits(d),
        _ => throw new InvalidCastException("Expected a matching IEEE scalar.")
    };

    public object? Create(object? value) => width switch
    {
        16 => CreateHalf(value),
        32 => CreateSingle(value),
        _ => CreateDouble(value)
    };

    private static object? CreateHalf(object? value) => value switch
    {
        PortableHalf x => x, float x => (PortableHalf)x, double x => (PortableHalf)x, decimal x => (PortableHalf)x,
        PortableInt128 x => (PortableHalf)x, PortableUInt128 x => (PortableHalf)x, BigInteger x => (PortableHalf)(double)x,
        byte x => (PortableHalf)x, sbyte x => (PortableHalf)x, short x => (PortableHalf)x, ushort x => (PortableHalf)x,
        int x => (PortableHalf)x, uint x => (PortableHalf)x, long x => (PortableHalf)x, ulong x => (PortableHalf)x,
        char x => (PortableHalf)x, nint x => (PortableHalf)x, nuint x => (PortableHalf)x,
        _ => null
    };

    private static object? CreateSingle(object? value) => value switch
    {
        PortableHalf x => (float)x, float x => x, double x => (float)x, decimal x => (float)x,
        PortableInt128 x => (float)(double)x, PortableUInt128 x => (float)(double)x, BigInteger x => (float)x,
        byte x => (float)x, sbyte x => (float)x, short x => (float)x, ushort x => (float)x,
        int x => (float)x, uint x => (float)x, long x => (float)x, ulong x => (float)x,
        char x => (float)x, nint x => (float)x, nuint x => (float)x,
        _ => null
    };

    private static object? CreateDouble(object? value) => value switch
    {
        PortableHalf x => (double)x, float x => (double)x, double x => x, decimal x => (double)x,
        PortableInt128 x => (double)x, PortableUInt128 x => (double)x, BigInteger x => (double)x,
        byte x => (double)x, sbyte x => (double)x, short x => (double)x, ushort x => (double)x,
        int x => (double)x, uint x => (double)x, long x => (double)x, ulong x => (double)x,
        char x => (double)x, nint x => (double)x, nuint x => (double)x,
        _ => null
    };

    public object? Invoke(string contract, string method, object?[] args, bool roundUsesDigits = false)
    {
        var self = this;
        double A(int i) => self.Number(args[i]);
        ulong B(int i) => self.Raw(args[i]);

        return (contract, method) switch
        {
            ("IAdditionOperators`3", "op_Addition" or "op_CheckedAddition") => Arithmetic(A(0), A(1), '+'),
            ("ISubtractionOperators`3", "op_Subtraction" or "op_CheckedSubtraction") => Arithmetic(A(0), A(1), '-'),
            ("IMultiplyOperators`3", "op_Multiply" or "op_CheckedMultiply") => Arithmetic(A(0), A(1), '*'),
            ("IDivisionOperators`3", "op_Division" or "op_CheckedDivision") => Arithmetic(A(0), A(1), '/'),
            ("IModulusOperators`3", "op_Modulus") => Arithmetic(A(0), A(1), '%'),
            ("IUnaryPlusOperators`2", "op_UnaryPlus") => args[0],
            ("IUnaryNegationOperators`2", "op_UnaryNegation" or "op_CheckedUnaryNegation") => Unbits(B(0) ^ SignBit),
            ("IIncrementOperators`1", "op_Increment" or "op_CheckedIncrement") => Arithmetic(A(0), 1d, '+'),
            ("IDecrementOperators`1", "op_Decrement" or "op_CheckedDecrement") => Arithmetic(A(0), 1d, '-'),
            ("IEqualityOperators`3", "op_Equality") => A(0) == A(1),
            ("IEqualityOperators`3", "op_Inequality") => A(0) != A(1),
            ("IComparisonOperators`3", "op_LessThan") => A(0) < A(1),
            ("IComparisonOperators`3", "op_LessThanOrEqual") => A(0) <= A(1),
            ("IComparisonOperators`3", "op_GreaterThan") => A(0) > A(1),
            ("IComparisonOperators`3", "op_GreaterThanOrEqual") => A(0) >= A(1),
            ("IAdditiveIdentity`2", "get_AdditiveIdentity") or ("INumberBase`1", "get_Zero") => Box(0d),
            ("IMultiplicativeIdentity`2", "get_MultiplicativeIdentity") or ("INumberBase`1", "get_One") => Box(1d),
            ("ISignedNumber`1", "get_NegativeOne") => Box(-1d),
            ("IMinMaxValue`1", "get_MaxValue") => Unbits(InfinityBits - 1),
            ("IMinMaxValue`1", "get_MinValue") => Unbits((InfinityBits - 1) | SignBit),
            ("INumber`1", "Clamp") => Clamp(args, native: false),
            ("INumber`1", "ClampNative") => Clamp(args, native: true),
            ("INumber`1", "CopySign") => Unbits(Magnitude(B(0)) | (B(1) & SignBit)),
            ("INumber`1", "Max" or "MaxNative" or "MaxNumber" or "Min" or "MinNative" or "MinNumber") =>
                Extremum(method, args[0]!, args[1]!, byMagnitude: false),
            ("INumber`1", "Sign") => Math.Sign(A(0)),
            ("INumberBase`1", "get_Radix") => 2,
            ("INumberBase`1", "Abs") => Unbits(Magnitude(B(0))),
            ("INumberBase`1", "IsCanonical") => true,
            ("INumberBase`1", "IsComplexNumber" or "IsImaginaryNumber") => false,
            ("INumberBase`1", "IsEvenInteger") => Integer(A(0)) && (A(0) % 2d == 0d),
            ("INumberBase`1", "IsOddInteger") => Integer(A(0)) && (A(0) % 2d != 0d),
            ("INumberBase`1", "IsFinite") => Magnitude(B(0)) < InfinityBits,
            ("INumberBase`1", "IsInfinity") => Magnitude(B(0)) == InfinityBits,
            ("INumberBase`1", "IsInteger") => Integer(A(0)),
            ("INumberBase`1", "IsNaN") => Magnitude(B(0)) > InfinityBits,
            ("INumberBase`1", "IsNegative") => (B(0) & SignBit) != 0,
            ("INumberBase`1", "IsNegativeInfinity") => B(0) == (SignBit | InfinityBits),
            ("INumberBase`1", "IsPositive") => (B(0) & SignBit) == 0,
            ("INumberBase`1", "IsPositiveInfinity") => B(0) == InfinityBits,
            ("INumberBase`1", "IsNormal") => Magnitude(B(0)) > FractionMask && Magnitude(B(0)) < InfinityBits,
            ("INumberBase`1", "IsSubnormal") => Magnitude(B(0)) > 0 && Magnitude(B(0)) <= FractionMask,
            ("INumberBase`1", "IsRealNumber") => Magnitude(B(0)) <= InfinityBits,
            ("INumberBase`1", "IsZero") => Magnitude(B(0)) == 0,
            ("INumberBase`1", "MaxMagnitude" or "MaxMagnitudeNumber" or "MinMagnitude" or "MinMagnitudeNumber") =>
                Extremum(method, args[0]!, args[1]!, byMagnitude: true),
            ("INumberBase`1", "MultiplyAddEstimate") => MultiplyAdd(args[0]!, args[1]!, args[2]!, estimate: true),
            ("IFloatingPointConstants`1", "get_E") => Box(Math.E),
            ("IFloatingPointConstants`1", "get_Pi") => Box(Math.PI),
            ("IFloatingPointConstants`1", "get_Tau") => Box(2d * Math.PI),
            ("IFloatingPoint`1", "Round") => Round(A(0),
                args.Length >= 3 || args.Length == 2 && roundUsesDigits ? (int)args[1]! : 0,
                args.Length >= 3 ? (MidpointRounding)(int)args[2]! : args.Length == 2 && !roundUsesDigits ?
                    (MidpointRounding)(int)args[1]! : MidpointRounding.ToEven),
            ("IFloatingPoint`1", "Ceiling" or "Floor" or "Truncate") => Unary(method, A(0)),
            ("IFloatingPointIeee754`1", "get_Epsilon") => Unbits(1),
            ("IFloatingPointIeee754`1", "get_NaN") => Unbits(SignBit | InfinityBits | (1UL << (Fraction - 1))),
            ("IFloatingPointIeee754`1", "get_PositiveInfinity") => Unbits(InfinityBits),
            ("IFloatingPointIeee754`1", "get_NegativeInfinity") => Unbits(SignBit | InfinityBits),
            ("IFloatingPointIeee754`1", "get_NegativeZero") => Unbits(SignBit),
            ("IFloatingPointIeee754`1", "BitDecrement" or "BitIncrement" or "ReciprocalEstimate" or "ReciprocalSqrtEstimate") => Unary(method, A(0)),
            ("IFloatingPointIeee754`1", "ILogB") => width switch
            {
                16 => PortableHalf.ILogB((PortableHalf)args[0]!),
                32 => MathFBits.ILogB((float)args[0]!),
                _ => MathBits.ILogB(A(0))
            },
            ("IFloatingPointIeee754`1", "FusedMultiplyAdd") => MultiplyAdd(args[0]!, args[1]!, args[2]!, estimate: false),
            ("IFloatingPointIeee754`1", "Lerp") => Lerp(A(0), A(1), A(2)),
            ("IFloatingPointIeee754`1", "Atan2" or "Atan2Pi" or "Ieee754Remainder") => Binary(method, A(0), A(1)),
            ("IFloatingPointIeee754`1", "ScaleB") => width switch
            {
                16 => (object)PortableHalf.ScaleB((PortableHalf)args[0]!, (int)args[1]!),
                32 => MathFBits.ScaleB((float)args[0]!, (int)args[1]!),
                _ => MathBits.ScaleB(A(0), (int)args[1]!)
            },
            ("IBinaryNumber`1", "get_AllBitsSet") => Unbits((SignBit - 1) | SignBit),
            ("IBinaryNumber`1", "IsPow2") => IsPowerOfTwo(B(0)),
            ("IBinaryNumber`1", "Log2") => Unary(method, A(0)),
            ("IBitwiseOperators`3", "op_BitwiseAnd") => Unbits(B(0) & B(1)),
            ("IBitwiseOperators`3", "op_BitwiseOr") => Unbits(B(0) | B(1)),
            ("IBitwiseOperators`3", "op_ExclusiveOr") => Unbits(B(0) ^ B(1)),
            ("IBitwiseOperators`3", "op_OnesComplement") => Unbits(~B(0)),
            ("IRootFunctions`1", "RootN") => Root(A(0), (int)args[1]!),
            ("IRootFunctions`1", "Hypot") => Binary(method, A(0), A(1)),
            ("IPowerFunctions`1", "Pow") => Binary(method, A(0), A(1)),
            ("ILogarithmicFunctions`1", "Log") when args.Length == 2 => Binary(method, A(0), A(1)),
            ("ITrigonometricFunctions`1", "SinCos") => new Pair(Unary("Sin", A(0)), Unary("Cos", A(0))),
            ("ITrigonometricFunctions`1", "SinCosPi") => new Pair(Unary("SinPi", A(0)), Unary("CosPi", A(0))),
            ("IExponentialFunctions`1" or "IHyperbolicFunctions`1" or "ILogarithmicFunctions`1" or
                "IRootFunctions`1" or "ITrigonometricFunctions`1", _) => Unary(method, A(0)),
            _ => null
        };
    }

    internal readonly record struct Pair(object? First, object? Second);

    private static bool Integer(double value) => !double.IsInfinity(value) && value == Math.Truncate(value);

    private bool IsPowerOfTwo(ulong bit)
    {
        if (bit == 0 || bit >= InfinityBits) return false;
        return bit <= FractionMask ? (bit & (bit - 1)) == 0 : (bit & FractionMask) == 0;
    }

    private object Clamp(object?[] args, bool native)
    {
        double value = Number(args[0]), min = Number(args[1]), max = Number(args[2]);
        if (min > max) throw new ArgumentException($"{min} cannot be greater than {max}.");
        if (!native)
        {
            object lowerBound = Extremum("Max", args[0]!, args[1]!, byMagnitude: false);
            return Extremum("Min", lowerBound, args[2]!, byMagnitude: false);
        }
        var lower = value > min ? args[0]! : args[1]!;
        return Number(lower) < max ? lower : args[2]!;
    }

    private object Extremum(string method, object left, object right, bool byMagnitude)
    {
        bool maximum = method.StartsWith("Max", StringComparison.Ordinal);
        bool number = method.EndsWith("Number", StringComparison.Ordinal);
        double a = Number(left), b = Number(right);
        if (method.EndsWith("Native", StringComparison.Ordinal))
            return (maximum ? a > b : a < b) ? left : right;

        if (double.IsNaN(a)) return number && !double.IsNaN(b) ? right : left;
        if (double.IsNaN(b)) return number ? left : right;
        double orderA = byMagnitude ? Math.Abs(a) : a, orderB = byMagnitude ? Math.Abs(b) : b;
        if (orderA == orderB)
        {
            bool leftNegative = (Raw(left) & SignBit) != 0;
            return maximum ? (leftNegative ? right : left) : (leftNegative ? left : right);
        }
        return (maximum ? orderA > orderB : orderA < orderB) ? left : right;
    }

    private object Arithmetic(double a, double b, char operation)
    {
        if (width == 64)
            return operation switch { '+' => a + b, '-' => a - b, '*' => a * b, '/' => a / b, _ => a % b };
        float x = (float)a, y = (float)b;
        float result = operation switch { '+' => x + y, '-' => x - y, '*' => x * y, '/' => x / y, _ => x % y };
        return width == 32 ? (object)result : (PortableHalf)result;
    }

    private object Round(double value, int digits, MidpointRounding mode)
    {
        if (width == 16) return PortableHalf.Round((PortableHalf)value, digits, mode);
        if (width == 32) return MathFBits.Round((float)value, digits, mode);
        if ((uint)digits > 15) throw new ArgumentOutOfRangeException(nameof(digits));
        if (Math.Abs(value) >= 1e16 || double.IsNaN(value)) return value;
        if ((uint)mode > 4) throw new ArgumentException("Invalid rounding mode.", nameof(mode));
        if ((int)mode <= 1) return Math.Round(value, digits, mode);
        double scale = Math.Pow(10d, digits), x = value * scale;
        double r = (int)mode == 2 ? Math.Truncate(x) : (int)mode == 3 ? Math.Floor(x) : Math.Ceiling(x);
        return MathBits.CopySign(Math.Abs(r), value) / scale;
    }

    private object MultiplyAdd(object a, object b, object c, bool estimate)
    {
        if (width == 16)
        {
            var x = (PortableHalf)a; var y = (PortableHalf)b; var z = (PortableHalf)c;
            return estimate ? PortableHalf.MultiplyAddEstimate(x, y, z) : PortableHalf.FusedMultiplyAdd(x, y, z);
        }
        if (width == 32)
        {
            float x = (float)a, y = (float)b, z = (float)c;
            return estimate ? (SingleNative.Estimate?.Invoke(x, y, z) ?? (x * y + z)) : MathFBits.FusedMultiplyAdd(x, y, z);
        }
        double d = (double)a, e = (double)b, f = (double)c;
        return estimate ? (DoubleNative.Estimate?.Invoke(d, e, f) ?? (d * e + f)) : MathBits.FusedMultiplyAdd(d, e, f);
    }

    private object? Unary(string name, double x)
    {
        if (width == 16)
        {
            PortableHalf h = (PortableHalf)x;
            return name switch
            {
                "Ceiling" => PortableHalf.Ceiling(h), "Floor" => PortableHalf.Floor(h), "Truncate" => PortableHalf.Truncate(h),
                "BitDecrement" => PortableHalf.BitDecrement(h), "BitIncrement" => PortableHalf.BitIncrement(h),
                "ReciprocalEstimate" => PortableHalf.ReciprocalEstimate(h), "ReciprocalSqrtEstimate" => PortableHalf.ReciprocalSqrtEstimate(h),
                "Exp" => PortableHalf.Exp(h), "ExpM1" => PortableHalf.ExpM1(h), "Exp2" => PortableHalf.Exp2(h),
                "Exp2M1" => PortableHalf.Exp2M1(h), "Exp10" => PortableHalf.Exp10(h), "Exp10M1" => PortableHalf.Exp10M1(h),
                "Acosh" => PortableHalf.Acosh(h), "Asinh" => PortableHalf.Asinh(h), "Atanh" => PortableHalf.Atanh(h),
                "Cosh" => PortableHalf.Cosh(h), "Sinh" => PortableHalf.Sinh(h), "Tanh" => PortableHalf.Tanh(h),
                "Log" => PortableHalf.Log(h), "LogP1" => PortableHalf.LogP1(h), "Log2" => PortableHalf.Log2(h),
                "Log2P1" => PortableHalf.Log2P1(h), "Log10" => PortableHalf.Log10(h), "Log10P1" => PortableHalf.Log10P1(h),
                "Cbrt" => PortableHalf.Cbrt(h), "Sqrt" => PortableHalf.Sqrt(h),
                "Acos" => PortableHalf.Acos(h), "AcosPi" => PortableHalf.AcosPi(h), "Asin" => PortableHalf.Asin(h),
                "AsinPi" => PortableHalf.AsinPi(h), "Atan" => PortableHalf.Atan(h), "AtanPi" => PortableHalf.AtanPi(h),
                "Cos" => PortableHalf.Cos(h), "CosPi" => PortableHalf.CosPi(h),
                "DegreesToRadians" => PortableHalf.DegreesToRadians(h), "RadiansToDegrees" => PortableHalf.RadiansToDegrees(h),
                "Sin" => PortableHalf.Sin(h), "SinPi" => PortableHalf.SinPi(h),
                "Tan" => PortableHalf.Tan(h), "TanPi" => PortableHalf.TanPi(h), _ => null
            };
        }
        if (width == 32)
        {
            float f = (float)x;
            if (SingleNative.Unary.TryGetValue(name, out var kernel)) return kernel(f);
            return SingleFallback(name, f);
        }
        if (DoubleNative.Unary.TryGetValue(name, out var wide)) return wide(x);
        return DoubleFallback(name, x);
    }

    private static object? SingleFallback(string name, float x) => name switch
    {
        "Ceiling" => MathFBits.Ceiling(x), "Floor" => MathFBits.Floor(x), "Truncate" => MathFBits.Truncate(x),
        "BitDecrement" => MathFBits.BitDecrement(x), "BitIncrement" => MathFBits.BitIncrement(x),
        "ReciprocalEstimate" => MathFBits.ReciprocalEstimate(x), "ReciprocalSqrtEstimate" => MathFBits.ReciprocalSqrtEstimate(x),
        "Exp" => MathFBits.Exp(x), "ExpM1" => MathFBits.Exp(x) - 1f,
        "Exp2" => (float)Math.Pow(2, x), "Exp2M1" => (float)Math.Pow(2, x) - 1f,
        "Exp10" => (float)Math.Pow(10, x), "Exp10M1" => (float)Math.Pow(10, x) - 1f,
        "Acosh" => MathFBits.Acosh(x), "Asinh" => MathFBits.Asinh(x), "Atanh" => MathFBits.Atanh(x),
        "Cosh" => MathFBits.Cosh(x), "Sinh" => MathFBits.Sinh(x), "Tanh" => MathFBits.Tanh(x),
        "Log" => MathFBits.Log(x), "LogP1" => MathFBits.Log(x + 1f),
        "Log2" => MathFBits.Log2(x), "Log2P1" => MathFBits.Log2(x + 1f),
        "Log10" => MathFBits.Log10(x), "Log10P1" => MathFBits.Log10(x + 1f),
        "Cbrt" => MathFBits.Cbrt(x), "Sqrt" => MathFBits.Sqrt(x),
        "Acos" => MathFBits.Acos(x), "AcosPi" => MathFBits.Acos(x) / (float)Math.PI,
        "Asin" => MathFBits.Asin(x), "AsinPi" => MathFBits.Asin(x) / (float)Math.PI,
        "Atan" => MathFBits.Atan(x), "AtanPi" => MathFBits.Atan(x) / (float)Math.PI,
        "Cos" => MathFBits.Cos(x), "CosPi" => (float)TrigPi(x, 'c'),
        "DegreesToRadians" => (x * (float)Math.PI) / 180f,
        "RadiansToDegrees" => (x * 180f) / (float)Math.PI,
        "Sin" => MathFBits.Sin(x), "SinPi" => (float)TrigPi(x, 's'),
        "Tan" => MathFBits.Tan(x), "TanPi" => (float)TrigPi(x, 't'), _ => null
    };

    private static object? DoubleFallback(string name, double x) => name switch
    {
        "Ceiling" => Math.Ceiling(x), "Floor" => Math.Floor(x), "Truncate" => Math.Truncate(x),
        "BitDecrement" => MathBits.BitDecrement(x), "BitIncrement" => MathBits.BitIncrement(x),
        "ReciprocalEstimate" => MathBits.ReciprocalEstimate(x), "ReciprocalSqrtEstimate" => MathBits.ReciprocalSqrtEstimate(x),
        "Exp" => Math.Exp(x), "ExpM1" => Math.Exp(x) - 1d,
        "Exp2" => Math.Pow(2, x), "Exp2M1" => Math.Pow(2, x) - 1d,
        "Exp10" => Math.Pow(10, x), "Exp10M1" => Math.Pow(10, x) - 1d,
        "Acosh" => MathBits.Acosh(x), "Asinh" => MathBits.Asinh(x), "Atanh" => MathBits.Atanh(x),
        "Cosh" => Math.Cosh(x), "Sinh" => Math.Sinh(x), "Tanh" => Math.Tanh(x),
        "Log" => Math.Log(x), "LogP1" => Math.Log(x + 1d),
        "Log2" => MathBits.Log2(x), "Log2P1" => MathBits.Log2(x + 1d),
        "Log10" => Math.Log10(x), "Log10P1" => Math.Log10(x + 1d),
        "Cbrt" => MathBits.Cbrt(x), "Sqrt" => Math.Sqrt(x),
        "Acos" => Math.Acos(x), "AcosPi" => Math.Acos(x) / Math.PI,
        "Asin" => Math.Asin(x), "AsinPi" => Math.Asin(x) / Math.PI,
        "Atan" => Math.Atan(x), "AtanPi" => Math.Atan(x) / Math.PI,
        "Cos" => Math.Cos(x), "CosPi" => TrigPi(x, 'c'),
        "DegreesToRadians" => (x * Math.PI) / 180d,
        "RadiansToDegrees" => (x * 180d) / Math.PI,
        "Sin" => Math.Sin(x), "SinPi" => TrigPi(x, 's'),
        "Tan" => Math.Tan(x), "TanPi" => TrigPi(x, 't'), _ => null
    };

    private object? Binary(string name, double x, double y)
    {
        if (width == 16)
        {
            var a = (PortableHalf)x; var b = (PortableHalf)y;
            return name switch
            {
                "Atan2" => PortableHalf.Atan2(a, b), "Atan2Pi" => PortableHalf.Atan2Pi(a, b),
                "Ieee754Remainder" => PortableHalf.Ieee754Remainder(a, b),
                "Hypot" => PortableHalf.Hypot(a, b), "Pow" => PortableHalf.Pow(a, b), "Log" => PortableHalf.Log(a, b),
                _ => null
            };
        }
        if (width == 32)
        {
            float a = (float)x, b = (float)y;
            if (SingleNative.Binary.TryGetValue(name, out var kernel)) return kernel(a, b);
            return name switch
            {
                "Atan2" => MathFBits.Atan2(a, b), "Atan2Pi" => MathFBits.Atan2(a, b) / (float)Math.PI,
                "Ieee754Remainder" => MathFBits.IEEERemainder(a, b),
                "Hypot" => (float)Hypot(x, y), "Pow" => MathFBits.Pow(a, b), "Log" => MathFBits.Log(a, b),
                _ => null
            };
        }
        if (DoubleNative.Binary.TryGetValue(name, out var wide)) return wide(x, y);
        return name switch
        {
            "Atan2" => Math.Atan2(x, y), "Atan2Pi" => Math.Atan2(x, y) / Math.PI,
            "Ieee754Remainder" => Math.IEEERemainder(x, y),
            "Hypot" => Hypot(x, y), "Pow" => Math.Pow(x, y), "Log" => Math.Log(x, y),
            _ => null
        };
    }

    private object Root(double value, int n)
    {
        if (width == 16) return PortableHalf.RootN((PortableHalf)value, n);
        if (width == 32 && SingleNative.Root is { } narrow) return narrow((float)value, n);
        if (width == 64 && DoubleNative.Root is { } wide) return wide(value, n);
        if (n == 0 || double.IsNaN(value)) return Box(double.NaN);
        if (n == 2) return value == 0 ? Box(0) : Unary("Sqrt", value)!;
        if (n == 3) return Unary("Cbrt", value)!;
        long parity = width == 32 && !double.IsInfinity(value) ? (long)(float)n : n;
        bool odd = (parity & 1) != 0;
        if (value == 0) return Box(MathBits.CopySign(n > 0 ? 0 : double.PositiveInfinity, odd ? value : 1));
        if (value < 0 && !odd) return Box(double.NaN);
        if (double.IsInfinity(value)) return Box(MathBits.CopySign(n > 0 ? double.PositiveInfinity : 0, value));
        return Box(MathBits.CopySign(Math.Pow(Math.Abs(value), 1d / n), value));
    }

    private object Lerp(double x, double y, double t)
    {
        if (width == 16) return PortableHalf.Lerp((PortableHalf)x, (PortableHalf)y, (PortableHalf)t);
        if (width == 32)
        {
            if (SingleNative.Lerp is { } narrow) return narrow((float)x, (float)y, (float)t);
            return MathFBits.FusedMultiplyAdd((float)x, 1f - (float)t, (float)y * (float)t);
        }
        if (DoubleNative.Lerp is { } wide) return wide(x, y, t);
        return MathBits.FusedMultiplyAdd(x, 1d - t, y * t);
    }

    private static double Hypot(double x, double y)
    {
        double a = Math.Abs(x), b = Math.Abs(y);
        if (double.IsInfinity(a) || double.IsInfinity(b)) return double.PositiveInfinity;
        if (double.IsNaN(a) || double.IsNaN(b)) return double.NaN;
        double max = Math.Max(a, b), min = Math.Min(a, b);
        if (min == 0) return max;
        double ratio = min / max;
        return max * Math.Sqrt(1d + ratio * ratio);
    }

    private static double TrigPi(double x, char kind)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return double.NaN;
        double abs = Math.Abs(x);
        double whole = Math.Floor(abs);
        double part = abs - whole;
        bool odd = whole % 2d != 0;
        double sign = MathBits.CopySign(1d, x);
        if (part == 0)
            return kind == 'c' ? (odd ? -1d : 1d) : kind == 's' ? x * 0d : MathBits.CopySign(0d, odd ? -sign : sign);
        if (part == 0.5d)
            return kind == 'c' ? 0d : (kind == 's' ? 1d : double.PositiveInfinity) * (odd ? -sign : sign);

        double generalSign = odd ? -1d : 1d;
        double near = part <= 0.5 ? part : 1d - part;
        return kind switch
        {
            'c' => generalSign * (part <= 0.5 ? 1d : -1d) *
                (near <= 0.25 ? Math.Cos(Math.PI * near) : Math.Sin(Math.PI * (0.5 - near))),
            's' => sign * generalSign *
                (near <= 0.25 ? Math.Sin(Math.PI * near) : Math.Cos(Math.PI * (0.5 - near))),
            _ => sign * (part <= 0.5 ? 1d : -1d) *
                (near <= 0.25 ? Math.Tan(Math.PI * near) : 1d / Math.Tan(Math.PI * (0.5 - near)))
        };
    }

    private static readonly HostFloating<float> SingleNative = new();
    private static readonly HostFloating<double> DoubleNative = new();

    private sealed class HostFloating<T> where T : struct
    {
        internal readonly Dictionary<string, Func<T, T>> Unary = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, Func<T, T, T>> Binary = new(StringComparer.Ordinal);
        internal readonly Func<T, T, T, T>? Estimate, Lerp;
        internal readonly Func<T, int, T>? Root;

        internal HostFloating()
        {
            // Only map interpreter-owned method names; a guest cannot select
            // unrelated host members through this path.
            var type = typeof(T);
            string[] unary = ["Ceiling", "Floor", "Truncate", "BitDecrement", "BitIncrement", "ReciprocalEstimate", "ReciprocalSqrtEstimate",
                "Exp", "ExpM1", "Exp2", "Exp2M1", "Exp10", "Exp10M1", "Acosh", "Asinh", "Atanh", "Cosh", "Sinh", "Tanh",
                "Log", "LogP1", "Log2", "Log2P1", "Log10", "Log10P1", "Cbrt", "Sqrt", "Acos", "AcosPi", "Asin", "AsinPi",
                "Atan", "AtanPi", "Cos", "CosPi", "DegreesToRadians", "RadiansToDegrees", "Sin", "SinPi", "Tan", "TanPi"];
            foreach (string name in unary)
                if (PortableTranscendental.Find<Func<T, T>>(type, name, type) is { } f) Unary.Add(name, f);
            string[] binary = ["Atan2", "Atan2Pi", "Ieee754Remainder", "Hypot", "Pow", "Log"];
            foreach (string name in binary)
                if (PortableTranscendental.Find<Func<T, T, T>>(type, name, type, type) is { } f) Binary.Add(name, f);
            Estimate = PortableTranscendental.Find<Func<T, T, T, T>>(type, "MultiplyAddEstimate", type, type, type);
            Lerp = PortableTranscendental.Find<Func<T, T, T, T>>(type, "Lerp", type, type, type);
            Root = PortableTranscendental.Find<Func<T, int, T>>(type, "RootN", type, typeof(int));
        }
    }
}
#endif
