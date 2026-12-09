using System.Reflection;
using ManagedILInterpreter.PortableScalar;

namespace ManagedILInterpreter;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_MATH
// The portable assembly has no reference to MathF or to newer Math methods.
// When the actual host supplies them, use its own libm/CPU behavior. Older
// hosts still have managed arithmetic implementations, including a fallback
// for estimates whose exact value is architecture-specific.
internal static class PortableTranscendental
{
    private static readonly Type? SingleMath = typeof(float).Assembly.GetType("System.MathF");
    internal static Func<float, float>? Single(string name) => Find<Func<float, float>>(SingleMath, name, typeof(float));
    internal static Func<float, float, float>? SingleBinary(string name) =>
        Find<Func<float, float, float>>(SingleMath, name, typeof(float), typeof(float));
    internal static Func<double, double>? Double(string name) => Find<Func<double, double>>(typeof(Math), name, typeof(double));

    internal static T? Find<T>(Type? type, string name, params Type[] parameters) where T : Delegate
    {
        var method = type?.GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, parameters, null);
        if (method == null) return null;
        try { return (T)method.CreateDelegate(typeof(T)); }
        catch (ArgumentException) { return null; }
        catch (MemberAccessException) { return null; }
    }

    private const double Ln2 = 0.693147180559945309417232121458;
    private const double Huge = 268435456d;     // 2^28
    private const double Small = 3.7252902984619140625e-9; // 2^-28

    public static double Acosh(double d)
    {
        if (d < 1d) return double.NaN;
        if (d == 1d) return 0d;
        if (double.IsNaN(d) || double.IsInfinity(d)) return d + d;
        if (d >= Huge) return Math.Log(d) + Ln2;
        if (d > 2d) return Math.Log(2d * d - 1d / (d + Math.Sqrt(d * d - 1d)));
        double t = d - 1d;
        return LogOnePlus(t + Math.Sqrt(2d * t + t * t));
    }

    public static double Asinh(double d)
    {
        double abs = Math.Abs(d);
        if (abs <= Small || double.IsNaN(d) || double.IsInfinity(d)) return d;
        double result = abs >= Huge ? Math.Log(abs) + Ln2
            : abs > 2d ? Math.Log(2d * abs + 1d / (Math.Sqrt(abs * abs + 1d) + abs))
            : LogOnePlus(abs + abs * abs / (1d + Math.Sqrt(1d + abs * abs)));
        return MathBits.CopySign(result, d);
    }

    public static double Atanh(double d)
    {
        double abs = Math.Abs(d);
        if (abs <= Small || double.IsNaN(d)) return d;
        if (abs > 1d) return double.NaN;
        if (abs == 1d) return MathBits.CopySign(double.PositiveInfinity, d);
        double t = abs < 0.5d ? 2d * abs + 2d * abs * abs / (1d - abs) : 2d * abs / (1d - abs);
        return MathBits.CopySign(0.5d * LogOnePlus(t), d);
    }

    private static double LogOnePlus(double x)
    {
        double y = 1d + x;
        if (y == 1d) return x;
        if (double.IsPositiveInfinity(y)) return y;
        return Math.Log(y) * (x / (y - 1d));
    }

    public static double Cbrt(double d)
    {
        if (d == 0d || double.IsNaN(d) || double.IsInfinity(d)) return d;
        double a = Math.Abs(d);
        int e = MathBits.ILogB(a);
        int whole = e >= 0 ? e / 3 : (e - 2) / 3;
        double reduced = MathBits.ScaleB(a, -3 * whole);
        double estimate = Math.Pow(reduced, 1d / 3d);
        double improved = estimate + (reduced / (estimate * estimate) - estimate) / 3d;
        return MathBits.CopySign(MathBits.ScaleB(improved, whole), d);
    }

    public static double Log2(double x) => PortableDoubleLog2.Evaluate(x);
    public static double ReciprocalEstimate(double d) => 1d / d;
    public static double ReciprocalSqrtEstimate(double d) => 1d / Math.Sqrt(d);
    public static float ReciprocalEstimate(float x) => 1f / x;
    public static float ReciprocalSqrtEstimate(float x) => 1f / (float)Math.Sqrt(x);
}
#endif
