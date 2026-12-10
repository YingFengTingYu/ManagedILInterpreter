using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        // A nullable slot holds null or the suitably typed underlying value. Its IL
        // signature supplies the distinction from a boxed value or an object slot.
        internal static TypeReference? NullableElement(TypeReference type) =>
            type is GenericInstanceType generic && generic.ElementType.FullName == "System.Nullable`1" &&
            generic.GenericArguments.Count == 1 && PackageAssemblies.IsFramework(PackageAssemblies.Scope(generic))
                ? generic.GenericArguments[0] : null;

        internal object? ReconstructNullable(object? boxed, TypeReference type, TypeReference element)
        {
            if (boxed == null) return Default(type, GenericContext.Empty);
            var ctor = new MethodReference(".ctor", type.Module.TypeSystem.Void, type) { HasThis = true };
            ctor.Parameters.Add(new ParameterDefinition(element));
            return NewObject(ctor, GenericContext.Empty, [boxed]);
        }

        private object? CallNullable(MethodReference method, TypeReference element,
            object? target, object?[] args)
        {
            var value = target is VmReference slot ? slot.Value : target;
            switch (method.Name, args.Length)
            {
                case (".ctor", 1) when target is VmReference destination:
                    destination.Value = Copy(args[0]);
                    return null;
                case ("op_Implicit", 1):
                    return Copy(args[0]);
                case ("op_Explicit", 1):
                    return Copy(args[0] ?? throw new InvalidOperationException("Nullable object must have a value."));
                case ("get_HasValue", 0):
                    return value is not null;
                case ("get_Value", 0):
                    return Copy(value ?? throw new InvalidOperationException("Nullable object must have a value."));
                case ("GetValueOrDefault", 0):
                    return value != null ? Copy(value) : (target as VmReference)?.ReadNullablePayload() ?? Default(element, GenericContext.Empty);
                case ("GetValueOrDefault", 1):
                    return Copy(value ?? args[0]);
                case ("Equals", 1) when value is null:
                    return args[0] is null;
                case ("GetHashCode", 0) when value is null:
                    return 0;
                case ("ToString", 0) when value is null:
                    return string.Empty;
                case ("Equals", 1):
                case ("GetHashCode", 0):
                case ("ToString", 0):
                    // Nullable<T> forwards these virtual calls to T. Route through
                    // guest dispatch too, so user-defined struct overrides run.
                    var member = new MethodReference(method.Name, method.ReturnType,
                        method.Module.TypeSystem.Object)
                    { HasThis = true };
                    foreach (var parameter in method.Parameters)
                    {
                        member.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                    }
                    return Call(member, GenericContext.Empty, Copy(value), args, virtualCall: true);
                default:
                    throw new VmFaultException($"Unsupported nullable method '{method.FullName}'.");
            }
        }
    }

    internal static partial class ManagedBcl
    {
        private static bool TryStaticNullable(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method is not GenericInstanceMethod { GenericArguments.Count: 1 } generic ||
                method.Name is not ("Equals" or "Compare") || args.Length != 2)
            {
                return false;
            }
            var element = generic.GenericArguments[0];
            if (method.Name == "Equals")
            {
                result = new GuestKeyComparer(vm, element).Equals(args[0], args[1]);
            }
            else
            {
                result = CompareKeys(vm, element, args[0], args[1]);
            }

            return true;
        }
    }
}
