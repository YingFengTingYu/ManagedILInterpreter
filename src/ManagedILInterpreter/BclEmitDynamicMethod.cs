using System.Runtime.CompilerServices;
using System.Security;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string DynamicMethodType = "System.Reflection.Emit.DynamicMethod";

        private sealed class DynamicMethodState(TypeDefinition? owner, ModuleDefinition? accessModule, ModuleDefinition reflectedModule)
        {
            internal TypeDefinition? Owner { get; } = owner;
            internal ModuleDefinition? AccessModule { get; } = accessModule;
            internal ModuleDefinition ReflectedModule { get; } = reflectedModule;
            internal AssemblyDefinition? RestrictedCaller { get; init; }
            internal EmitIL? Generator;
            internal bool Prepared;
        }

        private static readonly ConditionalWeakTable<MethodDefinition, DynamicMethodState> DynamicMethods = new();

        internal static bool IsEmitDynamicMethodMember(ManagedVm vm, MethodReference site) =>
            site.HasThis && !site.ExplicitThis && site.CallingConvention == MethodCallingConvention.Default &&
            !site.HasGenericParameters && site is not MethodSpecification && site.DeclaringType.FullName == DynamicMethodType &&
            site.Name is (".ctor" or "GetILGenerator" or "CreateDelegate" or "GetParameters" or "get_Name" or "get_ReturnType" or
                "get_DeclaringType" or "get_ReflectedType" or "get_Module" or "get_InitLocals" or "set_InitLocals") &&
            FrameworkTypeDefinition(site.DeclaringType) is { Module.Assembly.Name.Name: "System.Private.CoreLib" } definition &&
            definition.Methods.Any(candidate => candidate.IsPublic && candidate.Name == site.Name &&
                vm.MatchesSignature(site, GenericContext.Empty, candidate, GenericContext.Empty));

        private static bool TryEmitDynamicMethod(ManagedVm vm, MethodReference site, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            bool declaredHere = IsEmitDynamicMethodMember(vm, site);
            if (construct && declaredHere && site.Name == ".ctor")
            {
                result = NewDynamicMethod(vm, site, args);
                return true;
            }
            if (target is not BclMethod method || !DynamicMethods.TryGetValue(method.Metadata, out var state) || !site.HasThis)
            {
                return false;
            }

            string owner = site.DeclaringType.FullName;
            bool reflected = owner is "System.Reflection.MethodInfo" or "System.Reflection.MethodBase" or "System.Reflection.MemberInfo" &&
                ReflectionType(site.DeclaringType, owner);
            if (!declaredHere && !reflected)
            {
                return false;
            }

            switch (site.Name)
            {
                case "GetILGenerator" when declaredHere:
                    result = state.Generator ??= new EmitIL(site.ReturnType, method.Metadata);
                    return true;
                case "CreateDelegate" when declaredHere || owner == "System.Reflection.MethodInfo":
                    PrepareDynamicMethod(vm, method.Metadata);
                    var generic = site as GenericInstanceMethod;
                    var delegateType = generic is { GenericArguments.Count: 1 } ? generic.GenericArguments[0] :
                        ((BclType?)args[0])?.Metadata ?? throw new ArgumentNullException("delegateType");
                    bool bound = args.Length == (generic == null ? 2 : 1);
                    var signature = DelegateShape(vm, delegateType) ?? throw new ArgumentException("The supplied type must be a closed delegate.");
                    var invocation = BindDelegate(vm, method, signature.Return, signature.Parameters, bound ? args[^1] : null, bound)
                        ?? throw new ArgumentException($"Cannot bind '{method.Metadata.Name}' to '{delegateType.FullName}'.");
                    result = new BclDelegate(delegateType, invocation with { ReflectedMethod = method });
                    return true;
                case "get_Name": result = method.Metadata.Name; return true;
                case "get_ReturnType": result = new BclType(method.Metadata.ReturnType); return true;
                case "get_DeclaringType" or "get_ReflectedType": return true;
                case "get_Module": result = ReflectModule(state.ReflectedModule); return true;
                case "get_InitLocals" when declaredHere: result = method.Metadata.Body.InitLocals; return true;
                case "set_InitLocals" when declaredHere:
                    if (!state.Prepared) method.Metadata.Body.InitLocals = (bool)args[0]!;
                    return true;
                case "GetParameters" when declaredHere:
                    var parameters = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, method.Metadata.Parameters.Count);
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        vm.Tick();
                        parameters.SetValue(new BclParameter(method, i), i);
                    }
                    result = parameters;
                    return true;
                default: return false;
            }
        }

        private static BclMethod NewDynamicMethod(ManagedVm vm, MethodReference site, object?[] args)
        {
            string name = (string?)args[0] ?? throw new ArgumentNullException("name");
            bool explicitAttributes = args.Length == 7;
            int signatureAt = explicitAttributes ? 3 : 1;
            const MethodAttributes supported = MethodAttributes.Public | MethodAttributes.Static;
            if (explicitAttributes && ((int)args[1]! != (int)supported ||
                (int)args[2]! != (int)System.Reflection.CallingConventions.Standard))
            {
                throw new NotSupportedException("Dynamic methods require public static attributes and the standard calling convention.");
            }

            ModuleDefinition? module = null;
            TypeDefinition? owner = null;
            int scopeAt = signatureAt + 2;
            if (args.Length > scopeAt && site.Parameters[scopeAt].ParameterType.MetadataType != MetadataType.Boolean)
            {
                if (site.Parameters[scopeAt].ParameterType.FullName == "System.Type")
                {
                    ArgumentNullException.ThrowIfNull(args[scopeAt], "owner");
                    var type = (args[scopeAt] as BclType)?.Metadata;
                    var definition = type == null ? null : vm.FindGuestType(type) ?? FrameworkTypeDefinition(type);
                    if (definition == null || type is TypeSpecification and not GenericInstanceType || IsOpen(vm, type!) || definition.IsInterface)
                    {
                        throw new ArgumentException("Invalid owner for a dynamic method.", "owner");
                    }
                    module = definition.Module;
                    owner = definition;
                }
                else
                {
                    ArgumentNullException.ThrowIfNull(args[scopeAt], "m");
                    module = (args[scopeAt] as GuestModule)?.Definition ?? throw new ArgumentException("Invalid module.", "m");
                }
            }

            var returnType = ValidDynamicSignatureType(vm, args[signatureAt], site.Module.TypeSystem.Void, "returnType");
            var parameters = (object?[]?)args[signatureAt + 1] ?? [];
            CheckLength(parameters.Length);
            var signature = new TypeReference[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                vm.Tick();
                signature[i] = ValidDynamicSignatureType(vm, parameters[i], null, "parameterTypes");
            }
            AssemblyDefinition? restrictedCaller = null;
            if (site.Parameters[^1].ParameterType.MetadataType == MetadataType.Boolean && args[^1] is true)
            {
                // The anonymous overload requests restricted access. Its authority
                // comes from the emitting guest assembly, never a caller-specified owner.
                if (module != null) throw new SecurityException("Unrestricted dynamic method visibility is unavailable.");
                restrictedCaller = IlMachine.CurrentAssembly(vm, caller: false);
            }

            var storage = vm.Assemblies.NewDynamicMethodOwner();
            var method = new MethodDefinition(name, supported, returnType);
            storage.Methods.Add(method);
            foreach (var parameter in signature)
            {
                method.Parameters.Add(new ParameterDefinition(parameter));
            }
            method.Body.InitLocals = true;
            vm.Assemblies.AllocateEmitToken(method);
            var accessModule = module != null && !IsFrameworkModule(module) && !PackageAssemblies.IsFramework(module.Assembly.Name) &&
                !vm.Assemblies.IsHostContract(module.Assembly.Name) ? module : null;
            DynamicMethods.Add(method, new DynamicMethodState(accessModule == null ? null : owner, accessModule, module ?? storage.Module)
            {
                RestrictedCaller = restrictedCaller
            });
            return new BclMethod(method, storage, storage) { EmitType = site.DeclaringType };
        }

        private static TypeReference ValidDynamicSignatureType(ManagedVm vm, object? value, TypeReference? voidType, string parameter)
        {
            if (value == null && voidType != null) return voidType;
            if (value is not BclType { Signature: null, Metadata: var type } ||
                voidType == null && type.MetadataType == MetadataType.Void || IsOpen(vm, type) ||
                type is PointerType or FunctionPointerType || type is ByReferenceType { ElementType: PointerType or FunctionPointerType })
            {
                throw new ArgumentException("Invalid type in the dynamic method signature.", parameter);
            }
            return type;
        }

        internal static void PrepareDynamicMethod(ManagedVm vm, MethodDefinition method)
        {
            if (!DynamicMethods.TryGetValue(method, out var state) || state.Prepared) return;
            if (state.Generator == null || method.Body.Instructions.Count == 0)
            {
                throw new InvalidOperationException($"Dynamic method '{method.Name}' has no method body.");
            }
            state.Generator.Finish();
            vm.CheckDynamicMethodVisibility(method, state.Owner, state.AccessModule, state.RestrictedCaller);
            state.Prepared = true;
        }
    }

    internal partial class ManagedVm
    {
        internal void CheckDynamicMethodVisibility(MethodDefinition method, TypeDefinition? owner, ModuleDefinition? module,
            AssemblyDefinition? restrictedCaller)
        {
            bool SameAssembly(TypeDefinition type) => module != null && ReferenceEquals(type.Module.Assembly, module.Assembly);
            bool CallerPrivate(TypeDefinition type) => ReferenceEquals(type.Module.Assembly, restrictedCaller) &&
                !ManagedBcl.IsFrameworkMetadata(type);

            bool Visible(TypeReference type)
            {
                if (type is GenericInstanceType instance)
                {
                    return Visible(instance.ElementType) && instance.GenericArguments.All(Visible);
                }
                if (type is TypeSpecification specification)
                {
                    return type is not (PointerType or FunctionPointerType) && Visible(specification.ElementType);
                }
                return (FindGuestType(type) ?? ManagedBcl.FrameworkTypeDefinition(type)) is { } definition &&
                    (definition == owner || CallerPrivate(definition) || (definition.IsNested
                        ? (definition.IsNestedPublic || SameAssembly(definition) && (definition.IsNestedAssembly || definition.IsNestedFamilyOrAssembly) ||
                            definition.DeclaringType == owner) && Visible(definition.DeclaringType)
                        : definition.IsPublic || SameAssembly(definition)));
            }

            void CheckType(TypeReference type)
            {
                if (!Visible(type)) throw new TypeAccessException($"Dynamic method '{method.Name}' cannot access '{type.FullName}'.");
            }

            foreach (var local in method.Body.Variables)
            {
                Tick();
                CheckType(local.VariableType);
            }
            foreach (var handler in method.Body.ExceptionHandlers)
            {
                Tick();
                if (handler.CatchType != null) CheckType(handler.CatchType);
            }
            foreach (var instruction in method.Body.Instructions)
            {
                Tick();
                switch (instruction.Operand)
                {
                    case Mono.Cecil.CallSite signature:
                        CheckType(signature.ReturnType);
                        foreach (var parameter in signature.Parameters) CheckType(parameter.ParameterType);
                        break;
                    case MethodReference call:
                        var target = FindMethod(call, call.DeclaringType) ?? FindMethod(call, call.DeclaringType, frameworkMetadata: true);
                        if (!Visible(call.DeclaringType) || target is not { Method: var called } || !Visible(called.DeclaringType) ||
                            !(called.IsPublic || called.DeclaringType == owner || CallerPrivate(called.DeclaringType) || SameAssembly(called.DeclaringType) &&
                                (called.IsAssembly || called.IsFamilyOrAssembly)) ||
                            call is GenericInstanceMethod closed && !closed.GenericArguments.All(Visible))
                        {
                            throw new MethodAccessException($"Dynamic method '{method.Name}' cannot access '{call.FullName}'.");
                        }
                        break;
                    case FieldReference field:
                        var member = FindGuestType(field.DeclaringType) != null ? Field(field, field.DeclaringType).Field :
                            ManagedBcl.FrameworkTypeDefinition(field.DeclaringType)?.Fields.FirstOrDefault(candidate => candidate.Name == field.Name);
                        if (!Visible(field.DeclaringType) || member == null || !Visible(member.DeclaringType) ||
                            !(member.IsPublic || member.DeclaringType == owner || CallerPrivate(member.DeclaringType) || SameAssembly(member.DeclaringType) &&
                                (member.IsAssembly || member.IsFamilyOrAssembly)))
                        {
                            throw new FieldAccessException($"Dynamic method '{method.Name}' cannot access '{field.FullName}'.");
                        }
                        break;
                    case TypeReference type:
                        CheckType(type);
                        break;
                }
            }
        }
    }
}
