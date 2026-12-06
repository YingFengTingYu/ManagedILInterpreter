using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool TryHandleComparison<T>(MethodReference site, object? target, object?[] args, out object? result)
            where T : struct, IEquatable<T>
        {
            result = null;
            switch (site.Name, site.HasThis, args)
            {
                case ("Equals", true, [var other]) when target is T handle && site.ReturnType.MetadataType == MetadataType.Boolean:
                    result = other is T compared && handle.Equals(compared); return true;
                case ("op_Equality" or "op_Inequality", false, [var left, var right]) when site.ReturnType.MetadataType == MetadataType.Boolean:
                    result = (site.Name == "op_Equality") == (left is T a && right is T b && a.Equals(b)); return true;
                case ("GetHashCode", true, []) when target is T handle && site.ReturnType.MetadataType == MetadataType.Int32:
                    result = handle.GetHashCode(); return true;
                default: return false;
            }
        }

        internal static object? DefaultReflectionHandle(TypeReference type) => ScalarPlatformType(type) ? type.FullName switch
        {
            "System.ModuleHandle" => default(GuestModuleHandle),
            "System.RuntimeTypeHandle" => default(VmTypeHandle),
            "System.RuntimeMethodHandle" => default(GuestMethodHandle),
            "System.RuntimeFieldHandle" => default(GuestFieldHandle),
            _ => null
        } : null;

        private static bool TryTypedReference(ManagedVm vm, MethodReference site, string owner, string name,
            object? target, object?[] args, out object? result)
        {
            result = null;
            if (owner == "System.Type" && name == "get_TypeHandle" && target is BclType type)
            {
                result = new VmTypeHandle(type.Metadata);
                return true;
            }
            if (owner == "System.RuntimeTypeHandle")
            {
                return TryHandleComparison<VmTypeHandle>(site, target, args, out result);
            }
            if (owner != "System.TypedReference" || args.Length != 1)
            {
                return false;
            }

            var typed = args[0] as VmTypedReference;
            switch (name)
            {
                case "GetTargetType":
                    result = typed == null ? null : new BclType(typed.TargetType(vm)); return true;
                case "TargetTypeToken":
                    result = new VmTypeHandle(typed?.TargetType(vm) ?? throw new NullReferenceException()); return true;
                case "ToObject":
                    ArgumentNullException.ThrowIfNull(typed);
                    result = typed.TargetType(vm).IsValueType ? vm.Copy(typed.Address.Value) : typed.Address.Value;
                    return true;
                default: return false;
            }
        }
    }
}
