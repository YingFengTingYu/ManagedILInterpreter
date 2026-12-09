using System.Runtime.CompilerServices;
using Mono.Cecil;
using AssemblyName = System.Reflection.AssemblyName;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class EmitTypeState
        {
            internal required BclType Builder;
            internal required GuestModule Module;
            internal BclType? Published;
        }

        private static readonly ConditionalWeakTable<TypeDefinition, EmitTypeState> emitTypes = new();

        private static TypeReference? EmitBuilderType(object builder) => builder switch
        {
            GuestAssembly asm => asm.EmitType,
            GuestModule module => module.EmitType,
            BclType type => type.EmitType,
            _ => EmitMemberType(builder)
        };

        internal static BclType? OpenEmitBuilder(TypeDefinition type) =>
            emitTypes.TryGetValue(type, out var state) && state.Published == null ? state.Builder : null;

        private static GuestModule? EmitBuilderModule(BclType type) =>
            type is { EmitType: not null, Metadata: TypeDefinition definition } && emitTypes.TryGetValue(definition, out var state)
                ? state.Module : null;

        private static TypeDefinition EditableEmitType(object? builder)
        {
            if (builder is not BclType { EmitType: not null, Metadata: TypeDefinition type })
                throw new ArgumentException("Expected a type builder.");
            EnsureEmitTypeOpen(type);
            return type;
        }

        private static void EnsureEmitTypeOpen(TypeDefinition type)
        {
            if (!emitTypes.TryGetValue(type, out var state) || state.Published != null)
                throw new InvalidOperationException("The type is no longer open for definition.");
        }

        internal static void RequireFinishedType(TypeDefinition? type)
        {
            if (type != null && emitTypes.TryGetValue(type, out var state) && state.Published == null)
                throw new NotSupportedException("Create the dynamic type before executing its members.");
        }

        private static bool TryEmitTypes(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            switch (site.DeclaringType.Name, site.Name)
            {
                case ("AssemblyBuilder", "DefineDynamicAssembly") when !site.HasThis && args.Length == 2:
                    var identity = (AssemblyName?)args[0] ?? throw new ArgumentNullException("name");
                    if (Convert.ToInt32(args[1]) != 1) throw new NotSupportedException("The interpreter supports AssemblyBuilderAccess.Run.");
                    var assembly = new GuestAssembly(vm.Assemblies.NewEmitAssembly(identity));
                    assembly.EmitType = site.ReturnType;
                    result = assembly;
                    return true;
                case ("AssemblyBuilder", "DefineDynamicModule") when target is GuestAssembly { EmitType: not null } asm && args.Length == 1:
                    var moduleName = (string?)args[0];
                    PortableHostGuards.ThrowIfNullOrEmpty(moduleName, "name");
                    if (asm.EmitModule != null) throw new InvalidOperationException("A dynamic assembly can define one module.");
                    if (moduleName.Contains('\0')) throw new ArgumentException("Invalid module name.");
                    var module = new GuestModule(asm.Definition.MainModule) { EmitType = site.ReturnType, EmitAssembly = asm };
                    asm.EmitModule = module;
                    result = module;
                    return true;
                case ("AssemblyBuilder", "SetCustomAttribute") when target is GuestAssembly { EmitType: not null } a && args.Length == 1:
                    AddEmitCustomAttribute(vm, a.Definition.MainModule, a.Definition, args[0]);
                    return true;
                case ("AssemblyBuilder", "GetDynamicModule") when target is GuestAssembly { EmitType: not null } builderAssembly && args.Length == 1:
                    var requested = (string?)args[0];
                    PortableHostGuards.ThrowIfNullOrEmpty(requested, "name");
                    if (requested == builderAssembly.Definition.MainModule.Name) result = builderAssembly.EmitModule;
                    return true;
                case ("ModuleBuilder", "SetCustomAttribute") when target is GuestModule { EmitType: not null } m && args.Length == 1:
                    AddEmitCustomAttribute(vm, m.Definition, m.Definition, args[0]);
                    return true;
                case ("ModuleBuilder", "DefineType") when target is GuestModule { EmitType: not null } owner &&
                    (args.Length is >= 1 and <= 3 || args.Length == 4 && site.Parameters[3].ParameterType is ArrayType):
                    string name = (string?)args[0] ?? throw new ArgumentNullException("name");
                    var attributes = args.Length >= 2 ? (TypeAttributes)Convert.ToUInt32(args[1]) : TypeAttributes.NotPublic;
                    var parent = args.Length >= 3 ? ((BclType?)args[2])?.Metadata : null;
                    if ((attributes & TypeAttributes.Interface) == 0) parent ??= owner.Definition.TypeSystem.Object;
                    var interfaces = args.Length == 4 ? (Array?)args[3] : null;
                    if (interfaces != null)
                        foreach (var item in interfaces)
                            if (item is not BclType t || (vm.FindGuestType(t.Metadata) ?? FrameworkTypeDefinition(t.Metadata))?.IsInterface != true)
                                throw new ArgumentException("Expected an interface type.");
                    var definition = vm.Assemblies.NewEmitType(owner.Definition, name, attributes, parent);
                    var builder = new BclType(definition) { EmitType = site.ReturnType };
                    emitTypes.Add(definition, new() { Builder = builder, Module = owner });
                    if (interfaces != null)
                        foreach (BclType iface in interfaces)
                            definition.Interfaces.Add(new InterfaceImplementation(iface.Metadata));
                    result = builder;
                    return true;
                case ("TypeBuilder", "IsCreated") when target is BclType { EmitType: not null, Metadata: TypeDefinition checking }:
                    result = !emitTypes.TryGetValue(checking, out var pending) || pending.Published != null;
                    return true;
                case ("TypeBuilder", "CreateType" or "CreateTypeInfo") when target is BclType { EmitType: not null, Metadata: TypeDefinition type }:
                    if (!emitTypes.TryGetValue(type, out var state)) throw new InvalidOperationException("Expected a dynamic type.");
                    if (state.Published == null)
                    {
                        if (type.BaseType != null)
                        {
                            var baseType = vm.FindGuestType(type.BaseType) ?? FrameworkTypeDefinition(type.BaseType);
                            RequireFinishedType(baseType);
                            if (baseType is { IsSealed: true } or { IsInterface: true }) throw new TypeLoadException("Invalid dynamic base type.");
                            CheckEmitTypeArguments(vm, type.BaseType);
                        }
                        foreach (var contract in type.Interfaces) CheckEmitTypeArguments(vm, contract.InterfaceType);
                        FinishEmitMembers(vm, type);
                        state.Published = InternType(vm, new BclType(type));
                    }
                    result = state.Published;
                    return true;
                default:
                    return false;
            }
        }

    }
}
