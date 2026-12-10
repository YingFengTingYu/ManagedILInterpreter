using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static object? PrepareRuntimeDelegate(ManagedVm vm, TypeReference type, MethodDefinition definition,
            TypeReference owner, TypeReference[]? arguments, object? target, int flags, out bool open)
        {
            open = false;
            if (DelegateShape(vm, type) is not { } signature ||
                definition.IsStatic && (flags & 2) != 0 || !definition.IsStatic && (flags & 1) != 0)
                return null;
            var function = new BclMethod(definition, owner, owner, arguments);
            var bound = BindDelegate(vm, function, signature.Return, signature.Parameters, target,
                (flags & 4) == 0, exactSignature: (flags & 64) == 0);
            if (bound == null) return null;
            open = bound.Binding == DelegateBinding.OpenInstance || definition.IsStatic && bound.Binding == DelegateBinding.Direct;
            return open && (flags & 8) != 0 || !open && target == null && (flags & 16) != 0 ? null : new BclDelegate(type, bound);
        }

        private static bool TryCreateDelegate(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            TypeReference? type;
            BclMethod function;
            object? first;
            bool allowBound, fail = true;
            var owner = OpenName(site.DeclaringType);
            if (owner == "System.Delegate" && !site.HasThis && args.Length >= 2 &&
                site.Parameters[0].ParameterType.FullName == "System.Type")
            {
                if (args.Length >= 3 && site.Parameters[2].ParameterType.MetadataType == MetadataType.String)
                {
                    return TryCreateNamedDelegate(vm, site, args, out result);
                }

                allowBound = site.Parameters[1].ParameterType.MetadataType == MetadataType.Object;
                int methodIndex = allowBound ? 2 : 1;
                if (methodIndex >= args.Length || site.Parameters[methodIndex].ParameterType.FullName != "System.Reflection.MethodInfo")
                {
                    return false;
                }

                type = ((BclType?)args[0])?.Metadata ?? throw new ArgumentNullException("type");
                function = (BclMethod?)args[methodIndex] ?? throw new ArgumentNullException("method");
                first = allowBound ? args[1] : null;
                if (args.Length > methodIndex + 1)
                {
                    fail = (bool)args[^1]!;
                }
            }
            else if (target is BclMethod method && owner == "System.Reflection.MethodInfo")
            {
                function = method;
                if (site is GenericInstanceMethod { GenericArguments.Count: 1 } generic)
                {
                    type = generic.GenericArguments[0];
                    allowBound = args.Length == 1;
                }
                else
                {
                    if (args.Length is not (1 or 2))
                    {
                        return false;
                    }

                    type = ((BclType?)args[0])?.Metadata ?? throw new ArgumentNullException("delegateType");
                    allowBound = args.Length == 2;
                }
                first = allowBound ? args[^1] : null;
            }
            else
            {
                return false;
            }

            var signature = DelegateShape(vm, type) ?? throw new ArgumentException("The supplied type must be a closed delegate.");
            var entry = BindDelegate(vm, function, signature.Return, signature.Parameters, first, allowBound);
            if (entry != null)
            {
                result = new BclDelegate(type, entry);
            }
            else if (fail)
            {
                throw new ArgumentException($"Cannot bind '{function.Metadata.FullName}' to '{type.FullName}'.");
            }

            return true;
        }

        private static (TypeReference Return, TypeReference[] Parameters)? DelegateShape(ManagedVm vm, TypeReference type, bool allowOpen = false)
        {
            if (!allowOpen && IsOpen(vm, type))
            {
                return null;
            }

            if (vm.FindGuestType(type) is { } guest)
            {
                if (guest.BaseType?.FullName != "System.MulticastDelegate")
                {
                    return null;
                }

                var invoke = guest.Methods.Single(m => m.Name == "Invoke");
                var g = GenericContext.For(type);
                return (vm.ResolveType(invoke.ReturnType, g), invoke.Parameters.Select(p => vm.ResolveType(p.ParameterType, g)).ToArray());
            }
            var name = OpenName(type);
            var system = type.Module.TypeSystem;
            var arguments = GenericContext.For(type).Types.ToArray();
            if (arguments.Length == 0 && type is not GenericInstanceType && name.Contains('`'))
            {
                if (!allowOpen)
                {
                    return null;
                }

                int separator = name.LastIndexOf('`');
                if (!int.TryParse(name.AsSpan(separator + 1), out int arity) || arity is < 1 or > 17)
                {
                    return null;
                }

                arguments = Enumerable.Range(0, arity).Select(i => (TypeReference)new GenericParameter($"T{i}", type)).ToArray();
            }
            if (name == "System.Action" || name.StartsWith("System.Action`", StringComparison.Ordinal))
            {
                return (system.Void, arguments);
            }

            if (name.StartsWith("System.Func`", StringComparison.Ordinal) || name == "System.Converter`2")
            {
                return (arguments[^1], arguments[..^1]);
            }

            return name switch
            {
                WeakTableCallbackName when arguments.Length == 2 => (arguments[1], [arguments[0]]),
                "System.Predicate`1" => (system.Boolean, arguments),
                TypeFilterName when ReflectionType(type, TypeFilterName) =>
                    (system.Boolean, [new TypeReference("System", "Type", type.Module, system.CoreLibrary), system.Object]),
                "System.Comparison`1" => (system.Int32, [arguments[0], arguments[0]]),
                "System.EventHandler" => (system.Void, [system.Object, new TypeReference("System", "EventArgs", type.Module, system.CoreLibrary)]),
                "System.AssemblyLoadEventHandler" => (system.Void, [system.Object, new TypeReference("System", "AssemblyLoadEventArgs", type.Module, system.CoreLibrary)]),
                "System.ResolveEventHandler" => (new TypeReference("System.Reflection", "Assembly", type.Module, system.CoreLibrary),
                    [system.Object, new TypeReference("System", "ResolveEventArgs", type.Module, system.CoreLibrary)]),
                "System.EventHandler`1" => (system.Void, [system.Object, arguments[0]]),
                "System.EventHandler`2" => (system.Void, arguments),
                "System.Threading.ThreadStart" when ThreadDelegateType(type) => (system.Void, []),
                "System.Threading.ParameterizedThreadStart" when ThreadDelegateType(type) => (system.Void, [system.Object]),
                _ => null
            };
        }

        private static Invocation? BindDelegate(ManagedVm vm, BclMethod method, TypeReference result,
            TypeReference[] parameters, object? first, bool allowBound, bool exactSignature = false)
        {
            var definition = method.Metadata;
            if (IsOpen(vm, method.DeclaringType) || definition.HasGenericParameters &&
                (method.MethodArguments == null || method.MethodArguments.Any(t => IsOpen(vm, t))))
            {
                return null;
            }

            var scope = GenericContext.For(method.DeclaringType) with { Methods = method.MethodArguments ?? [] };
            bool Compatible(TypeReference from, TypeReference to) => exactSignature ? NamedDelegateTypeMatches(vm, from, to)
                : Matches(from, to) || !from.IsValueType && !to.IsValueType && from is not ByReferenceType &&
                    to is not ByReferenceType && vm.IsGuestAssignable(from, to);
            if (!Compatible(vm.ResolveType(definition.ReturnType, scope), result))
            {
                return null;
            }

            var signature = definition.Parameters.Select(p => vm.ResolveType(p.ParameterType, scope)).ToArray();
            int total = signature.Length + (definition.IsStatic ? 0 : 1);
            bool open = parameters.Length == total;
            if (open ? first != null : !allowBound || parameters.Length != total - 1)
            {
                return null;
            }

            int consumed = 0, bound = 0;
            var binding = DelegateBinding.Direct;
            if (!definition.IsStatic)
            {
                if (open)
                {
                    var receiver = method.DeclaringType;
                    if (receiver.IsValueType)
                    {
                        receiver = new ByReferenceType(receiver);
                    }

                    if (!Compatible(parameters[consumed++], receiver))
                    {
                        return null;
                    }

                    binding = DelegateBinding.OpenInstance;
                }
                else if (first != null && !vm.IsInstance(first, method.DeclaringType, GenericContext.Empty))
                {
                    return null;
                }
            }
            else if (!open)
            {
                var receiver = signature[bound++];
                if (receiver.IsValueType || receiver is ByReferenceType ||
                    first != null && !vm.IsInstance(first, receiver, GenericContext.Empty))
                {
                    return null;
                }

                binding = DelegateBinding.ClosedStatic;
            }
            for (; consumed < parameters.Length; consumed++, bound++)
            {
                if (!Compatible(parameters[consumed], signature[bound]))
                {
                    return null;
                }
            }
            if (definition is { IsStatic: true, IsAbstract: true, DeclaringType.IsInterface: true })
            {
                throw new EntryPointNotFoundException(definition.FullName);
            }

            var owner = method.DeclaringType;
            bool dispatch = definition.IsVirtual && !definition.IsStatic && (open || first == null);
            if (!exactSignature && definition.IsVirtual && !definition.IsStatic && first is GuestObject receiverObject)
            {
                (definition, owner) = vm.ResolveClosedDelegateMethod(definition, owner, receiverObject.Type);
            }

            var site = ReflectedSite(definition, owner, method.MethodArguments);
            var pointer = vm.FunctionPointer(site, GenericContext.Empty, null, definition) with { Virtual = dispatch };
            var invocation = new Invocation(first, pointer, binding, definition);
            return DescribeFrameworkDelegate(vm, invocation, resolveVirtual: !exactSignature && definition.IsVirtual);
        }

        private static Invocation DescribeFrameworkDelegate(ManagedVm vm, Invocation invocation, bool resolveVirtual)
        {
            var pointer = invocation.Function!;
            if (vm.FrameworkDelegateTarget(pointer, invocation.Target, invocation.Definition, resolveVirtual) is not { } target)
            {
                return invocation;
            }

            var reflected = new BclMethod(target.Method, target.Type, target.Type, target.Arguments);
            var site = ReflectedSite(target.Method, target.Type, target.Arguments);
            var identity = vm.FunctionPointer(site, GenericContext.Empty, null, target.Method).Identity;
            // Metadata and delegate identity use the selected body. The original pointer still
            // carries the call site needed to reach its approved framework adapter.
            return invocation with { ReflectedMethod = reflected, Function = pointer with { Identity = identity } };
        }
    }
}
