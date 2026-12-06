using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly Dictionary<ModuleDefinition, bool> objectArrayThunkModules = [];

        private bool IsObjectArrayDelegateFactory(MethodDefinition method)
        {
            if (method.Name != "CreateObjectArrayDelegate" || method.DeclaringType.FullName != "System.Dynamic.Utils.DelegateHelpers" ||
                !method.IsStatic || method.HasGenericParameters || method.CallingConvention != MethodCallingConvention.Default || !method.HasBody ||
                method.FullName != "System.Delegate System.Dynamic.Utils.DelegateHelpers::CreateObjectArrayDelegate(System.Type,System.Func`2<System.Object[],System.Object>)")
            {
                return false;
            }

            // Only the original helper from a verified image uses the adapter.
            if (!objectArrayThunkModules.TryGetValue(method.Module, out bool matches))
            {
                matches = assemblies.IsVerifiedExpressionLibrary(method.Module);
                objectArrayThunkModules.Add(method.Module, matches);
            }
            return matches;
        }
    }

    internal static partial class ManagedBcl
    {
        private sealed record ObjectArrayThunk(BclDelegate Handler, TypeReference ReturnType, TypeReference[] Parameters);

        internal static object CreateObjectArrayDelegate(ManagedVm vm, MethodDefinition factory, object?[] args)
        {
            if (args[0] is not BclType type || DelegateShape(vm, type.Metadata) is not { } signature)
            {
                throw new ArgumentException("An object-array adapter requires a closed delegate type.", "delegateType");
            }

            if (args[1] is not BclDelegate handler || !vm.IsGuestAssignable(handler.Type, factory.Parameters[1].ParameterType))
            {
                throw new ArgumentException("The object-array handler must be a guest delegate.", "handler");
            }

            if (signature.Return is ByReferenceType || !ThunkValueType(vm, signature.Return, allowVoid: true) ||
                signature.Parameters.Any(p => !ThunkValueType(vm, p is ByReferenceType reference ? reference.ElementType : p)))
            {
                throw new NotSupportedException("The delegate signature contains a type that cannot be passed through an object array.");
            }

            var thunk = new ObjectArrayThunk(handler, signature.Return, signature.Parameters);
            return new BclDelegate(type.Metadata, new Invocation(handler, null, ArrayThunk: thunk));
        }

        private static bool ThunkValueType(ManagedVm vm, TypeReference type, bool allowVoid = false) =>
            (allowVoid || type.MetadataType != MetadataType.Void) && type is not (PointerType or FunctionPointerType or ByReferenceType) &&
            type.MetadataType != MetadataType.TypedByReference && !IsByRefLike(vm, type);

        private static object? InvokeObjectArrayThunk(ManagedVm vm, ObjectArrayThunk thunk, object?[] args)
        {
            if (args.Length != thunk.Parameters.Length)
            {
                throw new ArgumentException("The delegate argument count does not match its signature.");
            }

            var element = thunk.Handler.Type.Module.TypeSystem.Object;
            var inputs = (object?[])vm.NewArray(element, GenericContext.Empty, args.Length);
            vm.ChargeBlock(args.Length);
            for (int i = 0; i < inputs.Length; i++)
            {
                var parameter = thunk.Parameters[i];
                inputs[i] = parameter is ByReferenceType reference
                    ? BoxReflectedValue(CopyElement(vm, reference.ElementType, ((VmReference)args[i]!).Value), reference.ElementType)
                    : BoxReflectedValue(CopyElement(vm, parameter, args[i]), parameter);
            }

            object? result;
            bool copyBack = true;
            try
            {
                result = InvokeDelegate(vm, thunk.Handler, [inputs]);
            }
            catch (Exception error) when (error is VmFaultException or VmLimitException)
            {
                // An invalid writeback must not replace an interpreter fault with a guest exception.
                copyBack = false;
                throw;
            }
            finally
            {
                // Preserve interpreter-managed ref/out locations even if the handler throws.
                for (int i = 0; copyBack && i < inputs.Length; i++)
                {
                    if (thunk.Parameters[i] is ByReferenceType reference)
                    {
                        ((VmReference)args[i]!).Value = UnboxThunkValue(vm, inputs[i], reference.ElementType);
                    }
                }
            }
            return thunk.ReturnType.MetadataType == MetadataType.Void ? null : UnboxThunkValue(vm, result, thunk.ReturnType);
        }

        private static object? UnboxThunkValue(ManagedVm vm, object? value, TypeReference type)
        {
            if (value == null)
            {
                if (type.IsValueType && ManagedVm.NullableElement(type) == null) throw new NullReferenceException();
                return null;
            }

            if (!(type.IsValueType ? vm.CanUnbox(value, type) : vm.IsInstance(value, type, GenericContext.Empty)))
            {
                throw new InvalidCastException(type.FullName);
            }
            return type.IsValueType ? vm.ConvertValue(value, type, GenericContext.Empty) : value;
        }
    }
}
