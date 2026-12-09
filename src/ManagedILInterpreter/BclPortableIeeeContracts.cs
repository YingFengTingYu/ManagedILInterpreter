using System.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_IEEE
internal static partial class ManagedBcl
{
    private static object? PortableIeeeInterface(ManagedVm vm, string scalar, string contract, MethodReference method, object?[] args)
    {
        var kernel = PortableFloatingContracts.For(scalar);
        if (contract == "INumberBase`1" && method.Name is "CreateChecked" or "CreateSaturating" or "CreateTruncating")
        {
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } closed) return null;
            var source = closed.GenericArguments[0];
            if (vm.FindGuestType(source) != null)
                return CreateNumberFromGuest(vm, method, source, args[0]);

            string? kind = NumericScalar(source);
            if (kind == null) return null;
            if (args[0] is BigInteger large) ChargeBigIntegerValue(vm, large);
            return IeeeGuestValue(kernel.Create(PortableScalarInput(kind, args[0])));
        }
        if (contract == "IFloatingPoint`1" && method.Name is "ConvertToInteger" or "ConvertToIntegerNative")
            return ConvertPortableFloatToInteger(scalar, method, PortableScalarInput(scalar, args[0])!);
        if (contract is "IParsable`1" or "ISpanParsable`1" or "IUtf8SpanParsable`1" or "INumberBase`1" &&
            method.Name is "Parse" or "TryParse")
            return ParsePortableFloatInterface(vm, scalar, contract, method, args);

        if (scalar == "System.Half")
        {
            for (int i = 0; i < args.Length; i++) args[i] = PortableScalarInput(scalar, args[i]);
        }
        bool digits = method.Parameters.Count > 1 && method.Parameters[1].ParameterType.MetadataType == MetadataType.Int32;
        var result = kernel.Invoke(contract, method.Name, args, digits);
        return result is PortableFloatingContracts.Pair pair
            ? new GuestTuple(vm, method.ReturnType, TupleFields(method.ReturnType)!, [IeeeGuestValue(pair.First), IeeeGuestValue(pair.Second)])
            : IeeeGuestValue(result);
    }

    private static object? IeeeGuestValue(object? value)
    {
#if !NETSTANDARD2_0 && !MANAGEDIL_PORTABLE_WIDE_STORAGE
        if (value is PortableHalf h) return BitConverter.UInt16BitsToHalf(h.Bits);
#endif
        return value;
    }

    private static object? ConvertPortableFloatToInteger(string scalar, MethodReference method, object value)
    {
        if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } closed) return null;
        string? destination = NumericScalar(closed.GenericArguments[0]);
        if (destination == null) return null;
        double raw = PortableFloatingContracts.For(scalar).Number(value);
        bool native = method.Name == "ConvertToIntegerNative" && scalar != "System.Half";
        if (PortablePrimitiveInteger.TryGet(destination, out var integer))
        {
            if (native && TryHostNativeConversion(value, destination, out var result)) return result;
            return native ? integer.ConvertNativeFloat(raw) : integer.Create(scalar, "CreateSaturating", value);
        }
        return destination switch
        {
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
            "System.Int128" => (object)(PortableInt128)raw,
            "System.UInt128" => (PortableUInt128)raw,
#else
            "System.Int128" => (object)(Int128)raw,
            "System.UInt128" => (UInt128)raw,
#endif
            BigIntegerName => double.IsNaN(raw) ? BigInteger.Zero : new BigInteger(raw),
            _ => null
        };
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, Type), HostNativeConversion> HostNativeConversions = new();
    private sealed record HostNativeConversion(MethodInfo? Method);

    private static bool TryHostNativeConversion(object value, string destination, out object? result)
    {
        result = null;
        // Only the intrinsic overload on Single/Double and known integer
        // targets can reach host reflection. No guest-provided member names.
        var target = destination switch
        {
            "System.Byte" => typeof(byte), "System.SByte" => typeof(sbyte), "System.Char" => typeof(char),
            "System.Int16" => typeof(short), "System.UInt16" => typeof(ushort),
            "System.Int32" => typeof(int), "System.UInt32" => typeof(uint),
            "System.Int64" => typeof(long), "System.UInt64" => typeof(ulong),
            "System.IntPtr" => typeof(nint), "System.UIntPtr" => typeof(nuint), _ => null
        };
        if (target == null) return false;
        var owner = value.GetType();
        var slot = HostNativeConversions.GetOrAdd((owner, target), static key =>
        {
            try
            {
                var method = key.Item1.GetMethod("ConvertToIntegerNative", BindingFlags.Public | BindingFlags.Static,
                    binder: null, types: [key.Item1], modifiers: null);
                return new HostNativeConversion(method?.MakeGenericMethod(key.Item2));
            }
            catch (ArgumentException) { return new HostNativeConversion(null); }
            catch (NotSupportedException) { return new HostNativeConversion(null); }
        });
        if (slot.Method == null) return false;
        try
        {
            result = slot.Method.Invoke(null, [value]);
            return true;
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
        catch (MemberAccessException) { return false; }
        catch (NotSupportedException) { return false; }
    }
}
#endif
