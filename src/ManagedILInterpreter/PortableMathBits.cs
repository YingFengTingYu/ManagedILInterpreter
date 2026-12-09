// Compatibility behavior based on .NET Runtime v10.0.0, Math.cs/MathF.cs.
// Copyright (c) .NET Foundation and Contributors. Licensed under the MIT license.
using System;

namespace ManagedILInterpreter.PortableScalar;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_MATH
internal static class MathBits
{
    private static PortableBinaryFloat Format => PortableBinaryFloat.Double;
    private static ulong Bits(double x) => PortableBitConverter.DoubleToUInt64Bits(x);
    private static double Value(ulong bits) => PortableBitConverter.UInt64BitsToDouble(bits);
    private static bool Negative(double x) => BitConverter.DoubleToInt64Bits(x) < 0;
    private static bool Negative(float x) => PortableBitConverter.SingleToInt32Bits(x) < 0;

    private static readonly Func<double, double>? AcoshHost = PortableTranscendental.Double(nameof(Acosh));
    private static readonly Func<double, double>? AsinhHost = PortableTranscendental.Double(nameof(Asinh));
    private static readonly Func<double, double>? AtanhHost = PortableTranscendental.Double(nameof(Atanh));
    private static readonly Func<double, double>? CbrtHost = PortableTranscendental.Double(nameof(Cbrt));
    private static readonly Func<double, double>? Log2Host = PortableTranscendental.Double(nameof(Log2));
    private static readonly Func<double, double>? ReciprocalHost = PortableTranscendental.Double(nameof(ReciprocalEstimate));
    private static readonly Func<double, double>? ReciprocalSqrtHost = PortableTranscendental.Double(nameof(ReciprocalSqrtEstimate));

    public static double Acosh(double d) => AcoshHost?.Invoke(d) ?? PortableTranscendental.Acosh(d);
    public static double Asinh(double d) => AsinhHost?.Invoke(d) ?? PortableTranscendental.Asinh(d);
    public static double Atanh(double d) => AtanhHost?.Invoke(d) ?? PortableTranscendental.Atanh(d);
    public static double Cbrt(double d) => CbrtHost?.Invoke(d) ?? PortableTranscendental.Cbrt(d);
    public static double Log2(double x) => Log2Host?.Invoke(x) ?? PortableTranscendental.Log2(x);
    public static double ReciprocalEstimate(double d) => ReciprocalHost?.Invoke(d) ?? PortableTranscendental.ReciprocalEstimate(d);
    public static double ReciprocalSqrtEstimate(double d) => ReciprocalSqrtHost?.Invoke(d) ?? PortableTranscendental.ReciprocalSqrtEstimate(d);

    public static double BitIncrement(double x) => Value(Format.Next(Bits(x), increasing: true));
    public static double BitDecrement(double x) => Value(Format.Next(Bits(x), increasing: false));
    public static double CopySign(double x, double y) => Value(Format.CopySign(Bits(x), Bits(y)));
    public static int ILogB(double x) => Format.ILogB(Bits(x));
    public static double ScaleB(double x, int n) => Value(Format.ScaleB(Bits(x), n));
    public static double FusedMultiplyAdd(double x, double y, double z) => Value(Format.FusedMultiplyAdd(Bits(x), Bits(y), Bits(z)));

    public static double MaxMagnitude(double x, double y)
    {
        double a = Math.Abs(x), b = Math.Abs(y);
        if (a == b) return Negative(x) ? y : x;
        return a > b || double.IsNaN(x) ? x : y;
    }

    public static double MinMagnitude(double x, double y)
    {
        double a = Math.Abs(x), b = Math.Abs(y);
        if (a == b) return Negative(x) ? x : y;
        return a < b || double.IsNaN(x) ? x : y;
    }

    public static double Max(double val1, double val2) => val1 == val2
        ? (Negative(val1) ? val2 : val1) : (val1 > val2 || double.IsNaN(val1) ? val1 : val2);
    public static double Min(double val1, double val2) => val1 == val2
        ? (Negative(val1) ? val1 : val2) : (val1 < val2 || double.IsNaN(val1) ? val1 : val2);
    public static float Max(float val1, float val2) => val1 == val2
        ? (Negative(val1) ? val2 : val1) : (val1 > val2 || float.IsNaN(val1) ? val1 : val2);
    public static float Min(float val1, float val2) => val1 == val2
        ? (Negative(val1) ? val1 : val2) : (val1 < val2 || float.IsNaN(val1) ? val1 : val2);

    public static long BigMul(long a, long b, out long low)
    {
        var product = (PortableInt128)a * (PortableInt128)b;
        low = unchecked((long)product.Low);
        return unchecked((long)product.High);
    }
    public static ulong BigMul(ulong a, ulong b, out ulong low)
    {
        var product = (PortableUInt128)a * (PortableUInt128)b;
        low = product.Low;
        return product.High;
    }
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
    public static PortableInt128 BigMul(long a, long b) => (PortableInt128)a * (PortableInt128)b;
    public static PortableUInt128 BigMul(ulong a, ulong b) => (PortableUInt128)a * (PortableUInt128)b;
#endif
    public static ulong BigMul(uint a, uint b) => (ulong)a * b;
    public static nint Abs(nint value) => value < 0 ? checked(-value) : value;
    public static int Sign(nint value) => value < 0 ? -1 : value == 0 ? 0 : 1;
    public static nint Min(nint val1, nint val2) => val1 <= val2 ? val1 : val2;
    public static nint Max(nint val1, nint val2) => val1 >= val2 ? val1 : val2;
    public static nuint Min(nuint val1, nuint val2) => val1 <= val2 ? val1 : val2;
    public static nuint Max(nuint val1, nuint val2) => val1 >= val2 ? val1 : val2;

    public static byte Clamp(byte value, byte min, byte max) => OrderedClamp(value, min, max);
    public static sbyte Clamp(sbyte value, sbyte min, sbyte max) => OrderedClamp(value, min, max);
    public static short Clamp(short value, short min, short max) => OrderedClamp(value, min, max);
    public static ushort Clamp(ushort value, ushort min, ushort max) => OrderedClamp(value, min, max);
    public static int Clamp(int value, int min, int max) => OrderedClamp(value, min, max);
    public static uint Clamp(uint value, uint min, uint max) => OrderedClamp(value, min, max);
    public static long Clamp(long value, long min, long max) => OrderedClamp(value, min, max);
    public static ulong Clamp(ulong value, ulong min, ulong max) => OrderedClamp(value, min, max);
    public static decimal Clamp(decimal value, decimal min, decimal max) => OrderedClamp(value, min, max);

    // Floating-point comparisons don't order NaN. Old IntPtr is not IComparable<T>.
    public static double Clamp(double value, double min, double max) =>
        min > max ? throw InvalidBounds(min, max) : value < min ? min : value > max ? max : value;
    public static float Clamp(float value, float min, float max) =>
        min > max ? throw InvalidBounds(min, max) : value < min ? min : value > max ? max : value;
    public static nint Clamp(nint value, nint min, nint max) =>
        min > max ? throw InvalidBounds(min, max) : value < min ? min : value > max ? max : value;
    public static nuint Clamp(nuint value, nuint min, nuint max) =>
        min > max ? throw InvalidBounds(min, max) : value < min ? min : value > max ? max : value;
    private static T OrderedClamp<T>(T value, T min, T max) where T : struct, IComparable<T> =>
        min.CompareTo(max) > 0 ? throw InvalidBounds(min, max) :
        value.CompareTo(min) < 0 ? min : value.CompareTo(max) > 0 ? max : value;
    private static ArgumentException InvalidBounds<T>(T min, T max) =>
        new ArgumentException($"'{min}' cannot be greater than {max}.");
}

internal static class MathFBits
{
    public static float Abs(float x) => Math.Abs(x);
    private static readonly Func<float, float>? AcosHost = PortableTranscendental.Single(nameof(Acos));
    private static readonly Func<float, float>? AcoshHost = PortableTranscendental.Single(nameof(Acosh));
    private static readonly Func<float, float>? AsinHost = PortableTranscendental.Single(nameof(Asin));
    private static readonly Func<float, float>? AsinhHost = PortableTranscendental.Single(nameof(Asinh));
    private static readonly Func<float, float>? AtanHost = PortableTranscendental.Single(nameof(Atan));
    private static readonly Func<float, float>? AtanhHost = PortableTranscendental.Single(nameof(Atanh));
    private static readonly Func<float, float>? CbrtHost = PortableTranscendental.Single(nameof(Cbrt));
    private static readonly Func<float, float>? CosHost = PortableTranscendental.Single(nameof(Cos));
    private static readonly Func<float, float>? CoshHost = PortableTranscendental.Single(nameof(Cosh));
    private static readonly Func<float, float>? Log10Host = PortableTranscendental.Single(nameof(Log10));
    private static readonly Func<float, float>? ReciprocalEstimateHost = PortableTranscendental.Single(nameof(ReciprocalEstimate));
    private static readonly Func<float, float>? ReciprocalSqrtEstimateHost = PortableTranscendental.Single(nameof(ReciprocalSqrtEstimate));
    private static readonly Func<float, float>? SinHost = PortableTranscendental.Single(nameof(Sin));
    private static readonly Func<float, float>? SinhHost = PortableTranscendental.Single(nameof(Sinh));
    private static readonly Func<float, float>? SqrtHost = PortableTranscendental.Single(nameof(Sqrt));
    private static readonly Func<float, float>? TanHost = PortableTranscendental.Single(nameof(Tan));
    private static readonly Func<float, float>? TanhHost = PortableTranscendental.Single(nameof(Tanh));
    private static readonly Func<float, float, float>? Atan2Host = PortableTranscendental.SingleBinary(nameof(Atan2));
    private static readonly Func<float, float, float>? PowHost = PortableTranscendental.SingleBinary(nameof(Pow));
    private static readonly Func<float, float, float>? IEEERemainderHost = PortableTranscendental.SingleBinary(nameof(IEEERemainder));

    public static float Acos(float x) => AcosHost?.Invoke(x) ?? (float)Math.Acos(x);
    public static float Acosh(float x) => AcoshHost?.Invoke(x) ?? (float)PortableTranscendental.Acosh((double)x);
    public static float Asin(float x) => AsinHost?.Invoke(x) ?? (float)Math.Asin(x);
    public static float Asinh(float x) => AsinhHost?.Invoke(x) ?? (float)PortableTranscendental.Asinh((double)x);
    public static float Atan(float x) => AtanHost?.Invoke(x) ?? (float)Math.Atan(x);
    public static float Atanh(float x) => AtanhHost?.Invoke(x) ?? (float)PortableTranscendental.Atanh((double)x);
    public static float Cbrt(float x) => CbrtHost?.Invoke(x) ?? (float)PortableTranscendental.Cbrt((double)x);
    public static float Cos(float x) => CosHost?.Invoke(x) ?? (float)Math.Cos(x);
    public static float Cosh(float x) => CoshHost?.Invoke(x) ?? (float)Math.Cosh(x);
    public static float Log10(float x) => Log10Host?.Invoke(x) ?? (float)Math.Log10(x);
    public static float ReciprocalEstimate(float x) => ReciprocalEstimateHost?.Invoke(x) ?? PortableTranscendental.ReciprocalEstimate(x);
    public static float ReciprocalSqrtEstimate(float x) => ReciprocalSqrtEstimateHost?.Invoke(x) ?? PortableTranscendental.ReciprocalSqrtEstimate(x);
    public static float Sin(float x) => SinHost?.Invoke(x) ?? (float)Math.Sin(x);
    public static float Sinh(float x) => SinhHost?.Invoke(x) ?? (float)Math.Sinh(x);
    public static float Sqrt(float x) => SqrtHost?.Invoke(x) ?? (float)Math.Sqrt(x);
    public static float Tan(float x) => TanHost?.Invoke(x) ?? (float)Math.Tan(x);
    public static float Tanh(float x) => TanhHost?.Invoke(x) ?? (float)Math.Tanh(x);
    public static float Atan2(float y, float x) => Atan2Host?.Invoke(y, x) ?? (float)Math.Atan2(y, x);
    public static float Pow(float x, float y) => PowHost?.Invoke(x, y) ?? (float)Math.Pow(x, y);
    public static float IEEERemainder(float x, float y) => IEEERemainderHost?.Invoke(x, y) ?? (float)Math.IEEERemainder(x, y);
    public static float Log(float x) => PortableSingleLog.Log(x);
    public static float Log(float x, float y) => PortableSingleLog.Log(x, y);
    public static float Log2(float x) => PortableSingleLog.Log2(x);
    public static float Exp(float x) => PortableSingleExp.Exp(x);

    private static PortableBinaryFloat Format => PortableBinaryFloat.Single;
    private static uint Bits(float x) => PortableBitConverter.SingleToUInt32Bits(x);
    private static float Value(ulong bits) => PortableBitConverter.UInt32BitsToSingle((uint)bits);
    private static bool Negative(float x) => PortableBitConverter.SingleToInt32Bits(x) < 0;

    public static float BitIncrement(float x) => Value(Format.Next(Bits(x), increasing: true));
    public static float BitDecrement(float x) => Value(Format.Next(Bits(x), increasing: false));
    public static float CopySign(float x, float y) => Value(Format.CopySign(Bits(x), Bits(y)));
    public static int ILogB(float x) => Format.ILogB(Bits(x));
    public static float ScaleB(float x, int n) => Value(Format.ScaleB(Bits(x), n));
    public static float FusedMultiplyAdd(float x, float y, float z) => Value(Format.FusedMultiplyAdd(Bits(x), Bits(y), Bits(z)));
    public static float Max(float x, float y) => MathBits.Max(x, y);
    public static float Min(float x, float y) => MathBits.Min(x, y);

    public static float MaxMagnitude(float x, float y)
    {
        uint a = Bits(x) & int.MaxValue, b = Bits(y) & int.MaxValue;
        if (float.IsNaN(x)) return x;
        if (float.IsNaN(y)) return y;
        if (a == b) return Negative(x) ? y : x;
        return a > b ? x : y;
    }

    public static float MinMagnitude(float x, float y)
    {
        uint a = Bits(x) & int.MaxValue, b = Bits(y) & int.MaxValue;
        if (float.IsNaN(x)) return x;
        if (float.IsNaN(y)) return y;
        if (a == b) return Negative(x) ? x : y;
        return a < b ? x : y;
    }

    private static readonly float[] PowersOfTen = [1, 10, 100, 1000, 10000, 100000, 1000000];

    public static float Round(float x)
    {
        const float whole = 8388608f;
        if (Math.Abs(x) >= whole)
            return x;
        float offset = CopySign(whole, x);
        return CopySign((x + offset) - offset, x);
    }

    public static float Round(float x, MidpointRounding mode) => (int)mode switch
    {
        0 => Round(x),
        1 => Truncate(x + CopySign(0.49999997f, x)),
        2 => Truncate(x),
        3 => Floor(x),
        4 => Ceiling(x),
        _ => throw new ArgumentException("Invalid rounding mode.", nameof(mode))
    };

    public static float Round(float x, int digits) => Round(x, digits, MidpointRounding.ToEven);

    public static float Round(float x, int digits, MidpointRounding mode)
    {
        if ((uint)digits >= PowersOfTen.Length)
            throw new ArgumentOutOfRangeException(nameof(digits), "Rounding digits must be between 0 and 6.");
        if (Math.Abs(x) >= 100000000f || float.IsNaN(x))
            return x;
        float scale = PowersOfTen[digits];
        return Round(x * scale, mode) / scale;
    }

    public static float Ceiling(float x) => CopySign((float)Math.Ceiling(x), x);
    public static float Floor(float x) => CopySign((float)Math.Floor(x), x);
    public static float Truncate(float x) => CopySign((float)Math.Truncate(x), x);
    public static int Sign(float x) => Math.Sign(x);
}
#endif
