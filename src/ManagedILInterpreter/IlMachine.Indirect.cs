using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal static bool ManagedSignature(IMethodSignature signature) =>
            signature.CallingConvention == MethodCallingConvention.Default &&
            (!signature.ExplicitThis || signature.HasThis && signature.Parameters.Count != 0) &&
            IsManagedParameter(signature.ReturnType) && signature.Parameters.All(p => IsManagedParameter(p.ParameterType));

        private static bool IsManagedParameter(TypeReference type) => type switch
        {
            PointerType or SentinelType => false,
            FunctionPointerType nested => ManagedSignature(nested),
            GenericInstanceType generic => IsManagedParameter(generic.ElementType) && generic.GenericArguments.All(IsManagedParameter),
            TypeSpecification spec => IsManagedParameter(spec.ElementType),
            _ => true
        };

        internal VmFunction FunctionPointer(MethodReference site, GenericContext caller, object? receiver, MethodDefinition? definition = null,
            TypeReference? constraint = null)
        {
            var owner = ResolveType(site.DeclaringType, caller);
            var bindings = Bind(site, caller, owner);
            bool virtualCall = receiver != null;
            if (receiver != null && !site.HasThis)
            {
                throw new VmFaultException($"ldvirtftn requires an instance method: '{site.FullName}'.");
            }
            var staticType = !site.HasThis && constraint != null ? ResolveType(constraint, caller) : null;
            var resolved = staticType != null ? StaticInterfaceTarget(site, owner, staticType)
                : receiver is GuestObject ? ResolveFunctionOverride(site, owner, receiver) : null;
            StaticInterfaceCall? staticSlot = null;
            if (resolved is { } implementation)
            {
                // ldvirtftn selects the body now. calli later supplies its own receiver.
                var def = implementation.Method;
                if (staticType != null && ManagedBcl.IsFrameworkMetadata(def.DeclaringType))
                    staticSlot = new(site, caller, staticType);
                definition = def;
                owner = implementation.Type;
                bindings = GenericContext.For(owner) with { Methods = bindings.Methods };
                // Keep the selected slot's signature until invocation. Closing the parameters
                // here would give distinct methods the same identity after substitution.
                var member = new MethodReference(def.Name, def.ReturnType, owner)
                {
                    HasThis = def.HasThis,
                    ExplicitThis = def.ExplicitThis,
                    CallingConvention = def.CallingConvention
                };
                foreach (var parameter in def.GenericParameters)
                {
                    member.GenericParameters.Add(new GenericParameter(parameter.Name, member));
                }

                foreach (var parameter in def.Parameters)
                {
                    member.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
                }

                if (def.HasGenericParameters)
                {
                    var specialized = new GenericInstanceMethod(member);
                    foreach (var arg in bindings.Methods)
                    {
                        specialized.GenericArguments.Add(arg);
                    }

                    site = specialized;
                }
                else
                {
                    site = member;
                }

                caller = GenericContext.Empty;
                virtualCall = false;
            }
            var key = TypeKey(owner) + "::" + site.Name + "(" +
                string.Join(",", site.Parameters.Select(p => TypeKey(ResolveType(p.ParameterType, GenericContext.Empty)))) + ")<" +
                string.Join(",", bindings.Methods.Select(TypeKey)) + ">:" + TypeKey(ResolveType(site.ReturnType, GenericContext.Empty));
            return new VmFunction(site, caller, virtualCall, key) { Definition = definition, StaticSlot = staticSlot };
        }

        internal bool PointerMatches(VmFunction pointer, CallSite signature, GenericContext caller)
        {
            var method = pointer.Method;
            int first = signature.ExplicitThis ? 1 : 0;
            if (!ManagedSignature(signature) ||
                ((int)method.CallingConvention & ~(int)MethodCallingConvention.Generic) != (int)MethodCallingConvention.Default ||
                signature.HasThis != method.HasThis || signature.Parameters.Count - first != method.Parameters.Count)
            {
                return false;
            }
            var owner = ResolveType(method.DeclaringType, pointer.Generics);
            var target = Bind(method, pointer.Generics, owner);
            bool Compatible(TypeReference actual, TypeReference expected) => TypeKey(actual) == TypeKey(expected) ||
                VarianceReference(actual) && VarianceReference(expected) && IsGuestAssignable(actual, expected);
            if (signature.ExplicitThis)
            {
                var receiver = ResolveType(signature.Parameters[0].ParameterType, caller);
                var expected = owner.IsValueType ? new ByReferenceType(owner) : owner;
                if (!Compatible(receiver, expected))
                {
                    return false;
                }
            }
            if (!Compatible(ResolveType(method.ReturnType, target), ResolveType(signature.ReturnType, caller)))
            {
                return false;
            }

            for (int i = 0; i < method.Parameters.Count; i++)
            {
                if (!Compatible(ResolveType(signature.Parameters[first + i].ParameterType, caller),
                                ResolveType(method.Parameters[i].ParameterType, target)))
                {
                    return false;
                }
            }
            return true;
        }
    }

    internal static partial class IlMachine
    {
        private sealed partial class Frame
        {
            private sealed class TypedStorageReference(Func<object?> read, Action<object?> write, TypeReference type,
                object owner, object? location, Func<VmPointer>? pointer = null, bool readOnly = false,
                Func<object?>? readNullablePayload = null) :
                VmReference(read, write, type, owner, location, pointer, readOnly, readNullablePayload);

            private void LoadNativeIndirect()
            {
                var source = Pop();
                // Keep pointer values in typed storage. Their VM owners and bounds
                // cannot be represented by the byte view of a native integer.
                if (source is VmReference location && (location.ElementType == null ||
                    location.ElementType.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr) &&
                    location.Value is { } symbolic && symbolic is VmPointer or VmReference or VmFunction)
                {
                    stack.Push(symbolic);
                    return;
                }
                if (source is TypedStorageReference { ElementType: PointerType or FunctionPointerType } pointer)
                {
                    stack.Push(pointer.Value);
                    return;
                }

                stack.Push(LoadPrimitive(Code.Ldind_I, TypedAddress(source, IndirectType(Code.Ldind_I)).Value));
            }

            private void StoreNativeIndirect()
            {
                var value = Pop();
                var destination = Pop();
                if (destination is TypedStorageReference { ElementType: PointerType or FunctionPointerType } pointer)
                {
                    if (pointer.IsReadOnly)
                    {
                        throw new VmFaultException("Cannot write through a read-only guest address.");
                    }

                    pointer.Value = Vm.ConvertValue(value, pointer.ElementType!, GenericContext.Empty);
                    return;
                }

                TypedAddress(destination, IndirectType(Code.Stind_I)).Value = value;
            }

            private void CallIndirect(CallSite signature)
            {
                var pointer = Pop();
                if (pointer is null || pointer is nint zero && zero == 0)
                {
                    throw new NullReferenceException();
                }

                if (pointer is VmPointer export && Vm.Bindings is { } bindings && bindings.IsExport(export))
                {
                    if (!Vm.Assemblies.IsFrameworkImage(Method.Module) || signature.Parameters.Count != 1)
                        throw Vm.FrameworkFailure(Method, IlExecutionKind.Denied, "invalid runtime export call site");
                    var returned = bindings.InvokeExport(Method, signature, export, [Pop()]);
                    var resultType = Vm.ResolveType(signature.ReturnType, generics);
                    if (resultType.MetadataType != MetadataType.Void) Load(returned, resultType);
                    return;
                }
                if (pointer is not VmFunction function || !Vm.PointerMatches(function, signature, generics))
                {
                    throw new ArgumentException($"calli requires a matching managed method handle at IL_{current.Offset:X4} in '{Method.FullName}'.");
                }

                var args = new object?[function.Method.Parameters.Count];
                for (int i = args.Length - 1; i >= 0; i--)
                {
                    args[i] = Pop();
                }

                var receiver = signature.HasThis ? Pop() : null;
                if (receiver != null && !Vm.IsInstance(receiver is VmReference address ? address.Value : receiver,
                                    function.Method.DeclaringType, function.Generics))
                {
                    throw Invalid("calli receiver does not match the declaring type");
                }

                var site = function.InvocationSite;
                if (IsTailCall())
                {
                    Transfer(site.Method, site.Generics, receiver, args, function.Virtual, site.Constraint, function.Definition);
                    return;
                }
                var value = Vm.Call(site.Method, site.Generics, receiver, args, function.Virtual, site.Constraint, function.Definition);
                if (Vm.ResolveType(signature.ReturnType, generics).MetadataType != MetadataType.Void)
                {
                    Load(value, signature.ReturnType);
                }
            }
        }
    }
}
