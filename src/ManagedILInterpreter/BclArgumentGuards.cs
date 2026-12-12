using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        // Modern implementations of collections use the generic guard even for 16-bit fields.
        private static bool TryNegativeGuard(MethodReference method, object?[] args)
        {
            if (method is not GenericInstanceMethod { HasThis: false, GenericArguments.Count: 1 } call ||
                method.Name is not ("ThrowIfNegativeOrZero" or "ThrowIfNegative") ||
                method.DeclaringType.FullName != "System.ArgumentOutOfRangeException" ||
                method.ReturnType.MetadataType != MetadataType.Void || method.Parameters is not
                [{ ParameterType: var argument }, { ParameterType.MetadataType: MetadataType.String }] ||
                argument.FullName != call.GenericArguments[0].FullName ||
                args.Length != 2 || args[1] is not (string or null))
            {
                return false;
            }

            var name = (string?)args[1];
            bool includeZero = method.Name == "ThrowIfNegativeOrZero";
            return (call.GenericArguments[0].MetadataType, args[0]) switch
            {
                (MetadataType.SByte, sbyte v) => Check(v, name, includeZero),
                (MetadataType.Byte, byte v) => Check(v, name, includeZero),
                (MetadataType.Int16, short v) => Check(v, name, includeZero),
                (MetadataType.UInt16, ushort v) => Check(v, name, includeZero),
                (MetadataType.Int32, int v) => Check(v, name, includeZero),
                (MetadataType.UInt32, uint v) => Check(v, name, includeZero),
                (MetadataType.Int64, long v) => Check(v, name, includeZero),
                (MetadataType.UInt64, ulong v) => Check(v, name, includeZero),
                (MetadataType.IntPtr, nint v) => Check(v, name, includeZero),
                (MetadataType.UIntPtr, nuint v) => Check(v, name, includeZero),
                (MetadataType.Single, float v) => Check(v, name, includeZero),
                (MetadataType.Double, double v) => Check(v, name, includeZero),
                (MetadataType.ValueType, decimal v) when call.GenericArguments[0].FullName == "System.Decimal" &&
                    PackageAssemblies.IsFramework(PackageAssemblies.Scope(call.GenericArguments[0])) => Check(v, name, includeZero),
                _ => false
            };
        }

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_BITS
        private static bool Check<T>(T value, string? parameter, bool includeZero) where T : struct =>
            PortableArgumentGuard.Check(value, parameter, includeZero);
#else
        private static bool Check<T>(T value, string? parameter, bool includeZero) where T : INumberBase<T>
        {
            if (includeZero)
            {
                PortableHostGuards.ThrowIfNegativeOrZero(value, parameter);
            }
            else
            {
                PortableHostGuards.ThrowIfNegative(value, parameter);
            }

            return true;
        }
#endif
    }
}
