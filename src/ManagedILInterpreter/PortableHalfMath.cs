// Binary16 BCL adapters follow the .NET runtime's widened binary32
// intermediates. The final cast to binary16 rounds once via PortableHalf.
using System;
using ManagedILInterpreter.PortableScalar;

namespace ManagedILInterpreter;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_MATH
internal readonly partial struct PortableHalf
{
    public static PortableHalf Max(PortableHalf x, PortableHalf y) => (PortableHalf)MathFBits.Max((float)x, (float)y);
    public static PortableHalf Min(PortableHalf x, PortableHalf y) => (PortableHalf)MathFBits.Min((float)x, (float)y);
    public static PortableHalf MaxNative(PortableHalf x, PortableHalf y) => x > y ? x : y;
    public static PortableHalf MinNative(PortableHalf x, PortableHalf y) => x < y ? x : y;
    public static PortableHalf ClampNative(PortableHalf value, PortableHalf min, PortableHalf max)
    {
        if (min > max)
            throw new ArgumentException("The minimum cannot be greater than the maximum.");
        return MinNative(MaxNative(value, min), max);
    }
    public static PortableHalf MaxNumber(PortableHalf x, PortableHalf y) =>
        x == y ? IsNegative(y) ? x : y : IsNaN(y) || y < x ? x : y;
    public static PortableHalf MinNumber(PortableHalf x, PortableHalf y) =>
        x == y ? IsNegative(x) ? x : y : IsNaN(y) || x < y ? x : y;
    public static PortableHalf MaxMagnitude(PortableHalf x, PortableHalf y) => (PortableHalf)MathFBits.MaxMagnitude((float)x, (float)y);
    public static PortableHalf MinMagnitude(PortableHalf x, PortableHalf y) => (PortableHalf)MathFBits.MinMagnitude((float)x, (float)y);
    public static PortableHalf MaxMagnitudeNumber(PortableHalf x, PortableHalf y)
    {
        var a = Abs(x);
        var b = Abs(y);
        return a > b || IsNaN(b) ? x : a == b ? IsNegative(x) ? y : x : y;
    }
    public static PortableHalf MinMagnitudeNumber(PortableHalf x, PortableHalf y)
    {
        var a = Abs(x);
        var b = Abs(y);
        return a < b || IsNaN(b) ? x : a == b ? IsNegative(x) ? x : y : y;
    }

    public static PortableHalf Round(PortableHalf x) => (PortableHalf)MathFBits.Round((float)x);
    public static PortableHalf Round(PortableHalf x, int digits) => (PortableHalf)MathFBits.Round((float)x, digits);
    public static PortableHalf Round(PortableHalf x, MidpointRounding mode) => (PortableHalf)MathFBits.Round((float)x, mode);
    public static PortableHalf Round(PortableHalf x, int digits, MidpointRounding mode) => (PortableHalf)MathFBits.Round((float)x, digits, mode);
    public static PortableHalf FusedMultiplyAdd(PortableHalf left, PortableHalf right, PortableHalf addend) =>
        (PortableHalf)MathFBits.FusedMultiplyAdd((float)left, (float)right, (float)addend);
    public static PortableHalf Sqrt(PortableHalf x) => (PortableHalf)(float)Math.Sqrt((float)x);
    public static PortableHalf Cbrt(PortableHalf x)
    {
        var f = (float)x;
        return (PortableHalf)MathFBits.CopySign((float)Math.Pow(Math.Abs(f), 1d / 3), f);
    }

    public static PortableHalf Asin(PortableHalf x) => (PortableHalf)(float)Math.Asin((float)x);
    public static PortableHalf Acos(PortableHalf x) => (PortableHalf)(float)Math.Acos((float)x);
    public static PortableHalf Atan(PortableHalf x) => (PortableHalf)(float)Math.Atan((float)x);
    public static PortableHalf Sin(PortableHalf x) => (PortableHalf)(float)Math.Sin((float)x);
    public static PortableHalf Cos(PortableHalf x) => (PortableHalf)(float)Math.Cos((float)x);
    public static PortableHalf Tan(PortableHalf x) => (PortableHalf)(float)Math.Tan((float)x);
    public static PortableHalf Sinh(PortableHalf x) => (PortableHalf)(float)Math.Sinh((float)x);
    public static PortableHalf Cosh(PortableHalf x) => (PortableHalf)(float)Math.Cosh((float)x);
    public static PortableHalf Tanh(PortableHalf x) => (PortableHalf)(float)Math.Tanh((float)x);
    public static PortableHalf Exp(PortableHalf x) => (PortableHalf)PortableSingleExp.Exp((float)x);
    public static PortableHalf ExpM1(PortableHalf x) => (PortableHalf)(PortableSingleExp.Exp((float)x) - 1f);
    public static PortableHalf Exp2(PortableHalf x) => (PortableHalf)(float)Math.Pow(2, (float)x);
    public static PortableHalf Exp2M1(PortableHalf x) => (PortableHalf)((float)Math.Pow(2, (float)x) - 1f);
    public static PortableHalf Exp10(PortableHalf x) => (PortableHalf)(float)Math.Pow(10, (float)x);
    public static PortableHalf Exp10M1(PortableHalf x) => (PortableHalf)((float)Math.Pow(10, (float)x) - 1f);
    public static PortableHalf Log(PortableHalf x) => (PortableHalf)(float)Math.Log((float)x);
    public static PortableHalf Log10(PortableHalf x) => (PortableHalf)(float)Math.Log10((float)x);
    public static PortableHalf LogP1(PortableHalf x) => (PortableHalf)(float)Math.Log((float)x + 1f);
    public static PortableHalf Log10P1(PortableHalf x) => (PortableHalf)(float)Math.Log10((float)x + 1f);

    private const float SinglePi = 3.14159265358979323846f;
    public static PortableHalf DegreesToRadians(PortableHalf degrees) => (PortableHalf)(((float)degrees * SinglePi) / 180f);
    public static PortableHalf RadiansToDegrees(PortableHalf radians) => (PortableHalf)(((float)radians * 180f) / SinglePi);
    public static PortableHalf AcosPi(PortableHalf x) => (PortableHalf)((float)Math.Acos((float)x) / SinglePi);
    public static PortableHalf AsinPi(PortableHalf x) => (PortableHalf)((float)Math.Asin((float)x) / SinglePi);
    public static PortableHalf AtanPi(PortableHalf x) => (PortableHalf)((float)Math.Atan((float)x) / SinglePi);
    public static PortableHalf ReciprocalEstimate(PortableHalf x) => (PortableHalf)MathFBits.ReciprocalEstimate((float)x);
    public static PortableHalf ReciprocalSqrtEstimate(PortableHalf x) => (PortableHalf)MathFBits.ReciprocalSqrtEstimate((float)x);

    public static PortableHalf RootN(PortableHalf x, int n)
    {
        if (n == 0 || IsNaN(x)) return NaN;
        if (n == 2) return x == Zero ? Zero : Sqrt(x);
        if (n == 3) return Cbrt(x);
        // Single.RootN uses Single.IsOddInteger(n) for finite inputs,
        // and Int32.IsOddInteger(n) for infinities.
        bool odd = ((IsFinite(x) ? (long)(float)n : n) & 1) != 0;
        if (x == Zero)
        {
            PortableHalf magnitude = n > 0 ? Zero : PositiveInfinity;
            return odd ? CopySign(magnitude, x) : magnitude;
        }
        if (IsNegative(x) && !odd) return NaN;
        if (IsInfinity(x)) return CopySign(n > 0 ? PositiveInfinity : Zero, x);
        return CopySign((PortableHalf)(float)Math.Pow(Math.Abs((float)x), 1.0 / n), x);
    }

    public static PortableHalf Atan2(PortableHalf y, PortableHalf x) => (PortableHalf)(float)Math.Atan2((float)y, (float)x);
    public static PortableHalf Atan2Pi(PortableHalf y, PortableHalf x) =>
        (PortableHalf)((float)Math.Atan2((float)y, (float)x) / SinglePi);
    public static PortableHalf Pow(PortableHalf x, PortableHalf y) => (PortableHalf)(float)Math.Pow((float)x, (float)y);
    public static PortableHalf Ieee754Remainder(PortableHalf left, PortableHalf right) =>
        (PortableHalf)(float)Math.IEEERemainder((float)left, (float)right);

    public static PortableHalf Log(PortableHalf x, PortableHalf newBase)
    {
        if (IsNaN(x)) return (PortableHalf)(float)x;
        if (IsNaN(newBase)) return (PortableHalf)(float)newBase;
        if (newBase == One || x != One && (newBase == Zero || newBase == PositiveInfinity)) return NaN;
        return (PortableHalf)((float)Math.Log((float)x) / (float)Math.Log((float)newBase));
    }

    public static PortableHalf Hypot(PortableHalf x, PortableHalf y)
    {
        if (IsInfinity(x) || IsInfinity(y)) return PositiveInfinity;
        double a = (float)x, b = (float)y;
        return (PortableHalf)(float)Math.Sqrt(a * a + b * b);
    }

    public static PortableHalf Acosh(PortableHalf x)
    {
        double a = (float)x;
        return (PortableHalf)(float)Math.Log(a + Math.Sqrt((a - 1) * (a + 1)));
    }

    public static PortableHalf Asinh(PortableHalf x)
    {
        double a = Math.Abs((float)x);
        return (PortableHalf)MathFBits.CopySign((float)Math.Log(a + Math.Sqrt(a * a + 1)), (float)x);
    }

    public static PortableHalf Atanh(PortableHalf x)
    {
        double a = Math.Abs((float)x);
        return (PortableHalf)MathFBits.CopySign((float)(0.5 * Math.Log((1 + a) / (1 - a))), (float)x);
    }

    public static PortableHalf Log2(PortableHalf value) => (PortableHalf)(float)(Math.Log((float)value) * 1.44269504088896340736);
    public static PortableHalf Log2P1(PortableHalf x) =>
        (PortableHalf)(float)(Math.Log((float)x + 1f) * 1.44269504088896340736);

    public static PortableHalf MultiplyAddEstimate(PortableHalf left, PortableHalf right, PortableHalf addend) =>
        (PortableHalf)((float)left * (float)right + (float)addend);

    public static PortableHalf Lerp(PortableHalf value1, PortableHalf value2, PortableHalf amount)
    {
        float t = (float)amount;
        return (PortableHalf)MathFBits.FusedMultiplyAdd((float)value1, 1f - t, (float)value2 * t);
    }

    public static (PortableHalf Sin, PortableHalf Cos) SinCos(PortableHalf value) => (Sin(value), Cos(value));

    // Angle reduction and minimax coefficients adapted from dotnet/runtime v10.0.15
    // Single.cs (MIT), based on AMD AOCL libm (BSD-3-Clause).
    // See licenses/DotNetRuntime/THIRD-PARTY-NOTICES.TXT and LICENSE.TXT.
    public static PortableHalf SinPi(PortableHalf x) => SinCosPi(x).SinPi;
    public static PortableHalf CosPi(PortableHalf x) => SinCosPi(x).CosPi;
    public static (PortableHalf SinPi, PortableHalf CosPi) SinCosPi(PortableHalf value)
    {
        if (!IsFinite(value)) return (NaN, NaN);
        float x = (float)value, abs = Math.Abs(x);
        float sin, cos;
        if (abs > 0.25f)
        {
            int integral = (int)abs;
            float f = abs - integral;
            float cosSign = (integral & 1) != 0 ? -1f : 1f;
            float sinSign = (x > 0 ? 1f : -1f) * cosSign;
            if (f == 0) { sin = x * 0; cos = cosSign; }
            else if (f <= 0.25f)
            {
                sin = sinSign * SinBy4(f * SinglePi);
                cos = cosSign * CosBy4(f * SinglePi);
            }
            else if (f == 0.5f) { sin = sinSign; cos = 0f; }
            else if (f < 0.5f)
            {
                float angle = (0.5f - f) * SinglePi;
                sin = sinSign * CosBy4(angle);
                cos = cosSign * SinBy4(angle);
            }
            else if (f <= 0.75f)
            {
                float angle = (f - 0.5f) * SinglePi;
                sin = sinSign * CosBy4(angle);
                cos = -cosSign * SinBy4(angle);
            }
            else
            {
                float angle = (1f - f) * SinglePi;
                sin = sinSign * SinBy4(angle);
                cos = -cosSign * CosBy4(angle);
            }
        }
        else
        {
            float angle = x * SinglePi;
            if (abs >= 0.0078125f) { sin = SinBy4(angle); cos = CosBy4(angle); }
            else if (abs >= 0.0001220703125f)
            {
                float square = angle * angle;
                sin = angle - square * angle * (1f / 6f);
                cos = 1f - square * 0.5f;
            }
            else { sin = angle; cos = 1f; }
        }
        return ((PortableHalf)sin, (PortableHalf)cos);
    }

    public static PortableHalf TanPi(PortableHalf x)
    {
        if (!IsFinite(x)) return NaN;
        float input = (float)x, abs = Math.Abs(input), sign = input > 0 ? 1f : -1f;
        float result;
        if (abs > 0.25f)
        {
            int integral = (int)abs;
            float f = abs - integral;
            if (f == 0) result = sign * ((integral & 1) != 0 ? -0f : 0f);
            else if (f <= 0.25f) result = sign * TanBy4(f * SinglePi, false);
            else if (f == 0.5f) result = sign * ((integral & 1) != 0 ? float.NegativeInfinity : float.PositiveInfinity);
            else if (f < 0.5f) result = -sign * TanBy4((0.5f - f) * SinglePi, true);
            else if (f <= 0.75f) result = sign * TanBy4((f - 0.5f) * SinglePi, true);
            else result = -sign * TanBy4((1f - f) * SinglePi, false);
        }
        else
        {
            float angle = input * SinglePi;
            result = abs >= 0.0078125f ? TanBy4(angle, false) :
                abs >= 0.0001220703125f ? angle + angle * angle * angle * (1f / 3f) : angle;
        }
        return (PortableHalf)result;
    }

    private static float SinBy4(float x)
    {
        double xx = x * x;
        double result = +0.275573161037288022676895908448E-5;
        result = result * xx - 0.19841269836761125688538679E-3;
        result = result * xx + 0.833333333333095043065222816E-2;
        result = result * xx - 0.166666666666666646259241729;
        result *= x * xx;
        return (float)(result + x);
    }

    private static float CosBy4(float x)
    {
        double xx = x * x;
        double result = -0.275573172723441909470836E-6;
        result = result * xx + 0.248015872987670414957399E-4;
        result = result * xx - 0.13888888888887398280412E-2;
        result = result * xx + 0.41666666666666665390037E-1;
        result *= xx * xx;
        return (float)(result + (1.0 - 0.5 * xx));
    }

    private static float TanBy4(float x, bool reciprocal)
    {
        double xx = x * x;
        double denominator = -0.51396505478854532132342E+0 + (+0.1844239256901656082986661E-1 * xx);
        denominator = +0.115588821434688393452299E+1 + denominator * xx;
        double numerator = +0.385296071263995406715129E+0 + (-0.172032480471481694693109E-1 * xx);
        double result = x * xx;
        result *= numerator / denominator;
        result += x;
        return (float)(reciprocal ? -1.0 / result : result);
    }
}
#endif
