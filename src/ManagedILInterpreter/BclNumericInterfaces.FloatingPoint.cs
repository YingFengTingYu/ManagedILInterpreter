#if !NETSTANDARD2_0
using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static object? FloatingPointInterface<T>(ManagedVm vm, string contract, MethodReference method, object?[] args)
            where T : struct, IFloatingPoint<T>, IMinMaxValue<T>
        {
            T Arg(int index) => NumberArgument<T>(args[index]);
            return (contract, method.Name) switch
            {
                ("IMinMaxValue`1", var name) => MinMaxValue<T>(name),
                ("IFloatingPointConstants`1", "get_E") => T.E,
                ("IFloatingPointConstants`1", "get_Pi") => T.Pi,
                ("IFloatingPointConstants`1", "get_Tau") => T.Tau,
                ("IFloatingPoint`1", "Ceiling") => T.Ceiling(Arg(0)),
                ("IFloatingPoint`1", "Floor") => T.Floor(Arg(0)),
                ("IFloatingPoint`1", "Truncate") => T.Truncate(Arg(0)),
                ("IFloatingPoint`1", "ConvertToInteger" or "ConvertToIntegerNative") =>
                    ConvertFloatingPointToInteger(method, Arg(0)),
                ("IFloatingPoint`1", "Round") => args.Length switch
                {
                    1 => T.Round(Arg(0)),
                    2 when method.Parameters[1].ParameterType.MetadataType == MetadataType.Int32 => T.Round(Arg(0), (int)args[1]!),
                    2 => T.Round(Arg(0), (MidpointRounding)(int)args[1]!),
                    _ => T.Round(Arg(0), (int)args[1]!, (MidpointRounding)(int)args[2]!)
                },
                _ => NumberInterface<T>(vm, contract, method, args)
            };
        }

        private static object? Ieee754Interface<T>(ManagedVm vm, string contract, MethodReference method, object?[] args)
            where T : struct, IFloatingPointIeee754<T>, IBinaryNumber<T>, IMinMaxValue<T>
        {
            T Arg(int index) => NumberArgument<T>(args[index]);
            return (contract, method.Name) switch
            {
                ("IFloatingPointIeee754`1", "get_Epsilon") => T.Epsilon,
                ("IFloatingPointIeee754`1", "get_NaN") => T.NaN,
                ("IFloatingPointIeee754`1", "get_PositiveInfinity") => T.PositiveInfinity,
                ("IFloatingPointIeee754`1", "get_NegativeInfinity") => T.NegativeInfinity,
                ("IFloatingPointIeee754`1", "get_NegativeZero") => T.NegativeZero,
                ("IFloatingPointIeee754`1", "Atan2") => T.Atan2(Arg(0), Arg(1)),
                ("IFloatingPointIeee754`1", "Atan2Pi") => T.Atan2Pi(Arg(0), Arg(1)),
                ("IFloatingPointIeee754`1", "BitDecrement") => T.BitDecrement(Arg(0)),
                ("IFloatingPointIeee754`1", "BitIncrement") => T.BitIncrement(Arg(0)),
                ("IFloatingPointIeee754`1", "FusedMultiplyAdd") => T.FusedMultiplyAdd(Arg(0), Arg(1), Arg(2)),
                ("IFloatingPointIeee754`1", "Ieee754Remainder") => T.Ieee754Remainder(Arg(0), Arg(1)),
                ("IFloatingPointIeee754`1", "ILogB") => T.ILogB(Arg(0)),
                ("IFloatingPointIeee754`1", "Lerp") => T.Lerp(Arg(0), Arg(1), Arg(2)),
                ("IFloatingPointIeee754`1", "ReciprocalEstimate") => T.ReciprocalEstimate(Arg(0)),
                ("IFloatingPointIeee754`1", "ReciprocalSqrtEstimate") => T.ReciprocalSqrtEstimate(Arg(0)),
                ("IFloatingPointIeee754`1", "ScaleB") => T.ScaleB(Arg(0), (int)args[1]!),
                ("IExponentialFunctions`1", "Exp") => T.Exp(Arg(0)),
                ("IExponentialFunctions`1", "ExpM1") => T.ExpM1(Arg(0)),
                ("IExponentialFunctions`1", "Exp2") => T.Exp2(Arg(0)),
                ("IExponentialFunctions`1", "Exp2M1") => T.Exp2M1(Arg(0)),
                ("IExponentialFunctions`1", "Exp10") => T.Exp10(Arg(0)),
                ("IExponentialFunctions`1", "Exp10M1") => T.Exp10M1(Arg(0)),
                ("IHyperbolicFunctions`1", "Acosh") => T.Acosh(Arg(0)),
                ("IHyperbolicFunctions`1", "Asinh") => T.Asinh(Arg(0)),
                ("IHyperbolicFunctions`1", "Atanh") => T.Atanh(Arg(0)),
                ("IHyperbolicFunctions`1", "Cosh") => T.Cosh(Arg(0)),
                ("IHyperbolicFunctions`1", "Sinh") => T.Sinh(Arg(0)),
                ("IHyperbolicFunctions`1", "Tanh") => T.Tanh(Arg(0)),
                ("ILogarithmicFunctions`1", "Log") => args.Length == 1 ? T.Log(Arg(0)) : T.Log(Arg(0), Arg(1)),
                ("ILogarithmicFunctions`1", "LogP1") => T.LogP1(Arg(0)),
                ("ILogarithmicFunctions`1", "Log2") => Log2FloatingPoint(Arg(0)),
                ("ILogarithmicFunctions`1", "Log2P1") => T.Log2P1(Arg(0)),
                ("ILogarithmicFunctions`1", "Log10") => T.Log10(Arg(0)),
                ("ILogarithmicFunctions`1", "Log10P1") => T.Log10P1(Arg(0)),
                ("IPowerFunctions`1", "Pow") => T.Pow(Arg(0), Arg(1)),
                ("IRootFunctions`1", "Cbrt") => T.Cbrt(Arg(0)),
                ("IRootFunctions`1", "Hypot") => T.Hypot(Arg(0), Arg(1)),
                ("IRootFunctions`1", "RootN") => T.RootN(Arg(0), (int)args[1]!),
                ("IRootFunctions`1", "Sqrt") => T.Sqrt(Arg(0)),
                ("ITrigonometricFunctions`1", "Acos") => T.Acos(Arg(0)),
                ("ITrigonometricFunctions`1", "AcosPi") => T.AcosPi(Arg(0)),
                ("ITrigonometricFunctions`1", "Asin") => T.Asin(Arg(0)),
                ("ITrigonometricFunctions`1", "AsinPi") => T.AsinPi(Arg(0)),
                ("ITrigonometricFunctions`1", "Atan") => T.Atan(Arg(0)),
                ("ITrigonometricFunctions`1", "AtanPi") => T.AtanPi(Arg(0)),
                ("ITrigonometricFunctions`1", "Cos") => T.Cos(Arg(0)),
                ("ITrigonometricFunctions`1", "CosPi") => T.CosPi(Arg(0)),
                ("ITrigonometricFunctions`1", "DegreesToRadians") => T.DegreesToRadians(Arg(0)),
                ("ITrigonometricFunctions`1", "RadiansToDegrees") => T.RadiansToDegrees(Arg(0)),
                ("ITrigonometricFunctions`1", "Sin") => T.Sin(Arg(0)),
                ("ITrigonometricFunctions`1", "SinCos") => NumericPair(vm, method.ReturnType, T.SinCos(Arg(0))),
                ("ITrigonometricFunctions`1", "SinCosPi") => NumericPair(vm, method.ReturnType, T.SinCosPi(Arg(0))),
                ("ITrigonometricFunctions`1", "SinPi") => T.SinPi(Arg(0)),
                ("ITrigonometricFunctions`1", "Tan") => T.Tan(Arg(0)),
                ("ITrigonometricFunctions`1", "TanPi") => T.TanPi(Arg(0)),
                ("IBinaryNumber`1" or "IBitwiseOperators`3", var name) => BinaryInterface<T>(contract, name, args),
                _ => FloatingPointInterface<T>(vm, contract, method, args)
            };
        }

        // Both ILogarithmicFunctions<T> and IBinaryNumber<T> define Log2(T).
        private static T Log2FloatingPoint<T>(T value) where T : ILogarithmicFunctions<T> => T.Log2(value);

        private static object? ConvertFloatingPointToInteger<T>(MethodReference method, T value)
            where T : struct, IFloatingPoint<T>
        {
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } closed)
            {
                return null;
            }

            TInteger ConvertTo<TInteger>() where TInteger : IBinaryInteger<TInteger> =>
                method.Name == "ConvertToInteger" ? T.ConvertToInteger<TInteger>(value) : T.ConvertToIntegerNative<TInteger>(value);

            return NumericScalar(closed.GenericArguments[0]) switch
            {
                "System.Byte" => ConvertTo<byte>(),
                "System.SByte" => ConvertTo<sbyte>(),
                "System.Char" => ConvertTo<char>(),
                "System.Int16" => ConvertTo<short>(),
                "System.UInt16" => ConvertTo<ushort>(),
                "System.Int32" => ConvertTo<int>(),
                "System.UInt32" => ConvertTo<uint>(),
                "System.Int64" => ConvertTo<long>(),
                "System.UInt64" => ConvertTo<ulong>(),
                "System.Int128" => ConvertTo<Int128>(),
                "System.UInt128" => ConvertTo<UInt128>(),
                "System.IntPtr" => ConvertTo<nint>(),
                "System.UIntPtr" => ConvertTo<nuint>(),
                BigIntegerName => ConvertTo<BigInteger>(),
                _ => null
            };
        }
    }
}
#endif
