using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using AssemblyName = System.Reflection.AssemblyName;
using Metadata = System.Reflection.Metadata;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed class GuestAssembly(AssemblyDefinition definition)
        {
            internal AssemblyDefinition Definition { get; } = definition;
            internal TypeReference? EmitType { get; set; }
            internal GuestModule? EmitModule { get; set; }
        }
        private sealed class GuestModule(ModuleDefinition definition)
        {
            internal ModuleDefinition Definition { get; } = definition;
            internal TypeReference? EmitType { get; set; }
            internal GuestAssembly? EmitAssembly { get; init; }
        }
        private const string EmitModuleName = "<In Memory Module>";
        // The definitions are private to one loaded package. Weak keys keep reflection identity
        // stable without extending the lifetime of an unloaded mod session.
        private static readonly ConditionalWeakTable<AssemblyDefinition, GuestAssembly> ReflectionAssemblies = new();
        private static readonly ConditionalWeakTable<ModuleDefinition, GuestModule> ReflectionModules = new();
        private static GuestAssembly ReflectAssembly(AssemblyDefinition definition) =>
            ReflectionAssemblies.GetValue(definition, static a => new(a));
        private static GuestModule ReflectModule(ModuleDefinition definition) =>
            ReflectionModules.GetValue(definition, static m => new(m));

        private readonly record struct GuestModuleHandle(ModuleDefinition? Definition, PackageAssemblies.ResourceModule? Resource = null)
        {
            public override int GetHashCode() => Definition?.GetHashCode() ?? Resource?.GetHashCode() ?? 0;
        }
        private sealed class CoreLibraryAssembly;
        private static readonly CoreLibraryAssembly CoreLibrary = new();

        private static object ReflectModuleAssembly(ModuleDefinition module) =>
            IsFrameworkModule(module) && module.Assembly.Name.Name == CoreIdentity.Name ? CoreLibrary : ReflectAssembly(module.Assembly);

        internal static bool IsModuleApi(MethodReference method) => (method.DeclaringType.FullName, method.Name) switch
        {
            ("System.Reflection.Assembly" or "System.Reflection.Module", ".ctor") => IsReflectionBaseConstructor(method),
            ("System.Reflection.Assembly", "get_DefinedTypes" or "get_ExportedTypes" or "GetExportedTypes" or "GetTypes") or
            ("System.Reflection.Module", "GetTypes") => IsTypeEnumeration(method),
            ("System.Reflection.Module", "FindTypes") => IsModuleFindTypes(method),
            ("System.Reflection.Assembly", "CreateInstance") => IsAssemblyActivation(method),
            ("System.Reflection.Assembly" or "System.Reflection.Module", "GetType") => IsAssemblyTypeLookup(method),
            ("System.Reflection.Module", "GetFields" or "GetField" or "GetMethods" or "GetMethod") => IsModuleGlobalsApi(method),
            ("System.Reflection.Assembly", "GetForwardedTypes") => IsForwardedTypeEnumeration(method),
            ("System.Reflection.Assembly" or "System.Reflection.Module", "GetCustomAttributes" or "GetCustomAttributesData" or
                "get_CustomAttributes" or "IsDefined") => IsModuleAttributeApi(method),
            ("System.Type" or "System.Reflection.MemberInfo", "get_Module" or "get_Assembly") => method.Parameters.Count == 0,
            ("System.Reflection.Assembly", "get_Location") => method.HasThis && method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.String,
            ("System.Reflection.Assembly", "get_IsDynamic") => method.HasThis && ValidScalarSignature(method) &&
                method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.Boolean,
            ("System.Reflection.Assembly", "GetModule") => method.HasThis && method.Parameters is [{ ParameterType.FullName: "System.String" }] &&
                method.ReturnType.FullName == "System.Reflection.Module",
            ("System.Reflection.Assembly", "GetLoadedModules" or "GetModules") => method.HasThis &&
                method.Parameters is [] or [{ ParameterType.FullName: "System.Boolean" }] && method.ReturnType.FullName == "System.Reflection.Module[]",
            ("System.Reflection.Assembly", "get_Modules") => method.HasThis && method.Parameters.Count == 0 &&
                method.ReturnType.FullName == "System.Collections.Generic.IEnumerable`1<System.Reflection.Module>",
            ("System.Reflection.Module", "IsResource") => method.HasThis && method.Parameters.Count == 0 && method.ReturnType.FullName == "System.Boolean",
            ("System.Reflection.Assembly", "Load") => method.Parameters is [{ ParameterType.FullName: "System.String" or "System.Reflection.AssemblyName" }],
            ("System.Reflection.Assembly", "GetEntryAssembly") => IsEntryAssemblyQuery(method),
            ("System.Reflection.Assembly", "GetManifestResourceInfo" or "GetManifestResourceStream") => IsManifestResourceMethod(method),
            ("System.Reflection.Assembly", "GetExecutingAssembly" or "GetCallingAssembly" or "get_FullName" or "get_ManifestModule" or
                "get_ImageRuntimeVersion" or "get_GlobalAssemblyCache" or "get_ReflectionOnly" or "get_EntryPoint" or
                "GetReferencedAssemblies" or "GetManifestResourceNames" or "GetName" or "get_IsCollectible" or
                "op_Equality" or "op_Inequality") => true,
            ("System.Reflection.Module", "ToString" or "get_Assembly" or "get_Name" or "get_ScopeName" or "get_FullyQualifiedName" or
                "get_ModuleVersionId" or "get_ModuleHandle" or "get_MetadataToken" or "ResolveType" or "ResolveMethod" or
                "ResolveField" or "ResolveMember" or "ResolveSignature" or "ResolveString" or "op_Equality" or "op_Inequality") => true,
            ("System.ModuleHandle", _) => ModuleHandleTokenApi(method) != null,
            _ => false
        };

        private static bool IsReflectionBaseConstructor(MethodReference method) =>
            method.Name == ".ctor" && method.HasThis && method.Parameters.Count == 0 && ValidScalarSignature(method) &&
            method.DeclaringType.FullName is "System.Reflection.Assembly" or "System.Reflection.Module" &&
            ReflectionType(method.DeclaringType, method.DeclaringType.FullName) && CapabilityType(method.ReturnType, "System.Void");

        private static bool IsEntryAssemblyQuery(MethodReference method) => !method.HasThis && ValidScalarSignature(method) &&
            method.FullName == "System.Reflection.Assembly System.Reflection.Assembly::GetEntryAssembly()";

        private static bool IsModuleAttributeApi(MethodReference site)
        {
            if (!site.HasThis || site.ExplicitThis || site.CallingConvention != MethodCallingConvention.Default ||
                site is MethodSpecification || site.HasGenericParameters || !ReflectionType(site.DeclaringType, site.DeclaringType.FullName))
                return false;

            bool filter = site.Parameters is [var type, var inherit] && CapabilityType(type.ParameterType, "System.Type") &&
                CapabilityType(inherit.ParameterType, "System.Boolean");
            return site.Name switch
            {
                "GetCustomAttributes" => ModuleSignatureType(site.ReturnType, "System.Object[]") &&
                    (filter || site.Parameters is [var flag] && CapabilityType(flag.ParameterType, "System.Boolean")),
                "IsDefined" => filter && CapabilityType(site.ReturnType, "System.Boolean"),
                "GetCustomAttributesData" or "get_CustomAttributes" => site.Parameters.Count == 0 &&
                    site.ReturnType is GenericInstanceType { GenericArguments: [var attribute] } result &&
                    CapabilityType(result.ElementType, site.Name == "get_CustomAttributes" ?
                        "System.Collections.Generic.IEnumerable`1" : "System.Collections.Generic.IList`1", "System.Collections") &&
                    ReflectionType(attribute, "System.Reflection.CustomAttributeData"),
                _ => false
            };
        }

        internal static bool IsEmitAssemblyReflection(MethodReference site) => site.HasThis && !site.ExplicitThis &&
            site.CallingConvention == MethodCallingConvention.Default && site is not MethodSpecification && !site.HasGenericParameters &&
            site.DeclaringType.FullName == "System.Reflection.Emit.AssemblyBuilder" &&
            FrameworkTypeDefinition(site.DeclaringType) is { Module.Assembly.Name.Name: "System.Private.CoreLib" } &&
            PackageAssemblies.IsFramework(PackageAssemblies.Scope(site.ReturnType.GetElementType())) &&
            site.Parameters.All(parameter => PackageAssemblies.IsFramework(PackageAssemblies.Scope(parameter.ParameterType.GetElementType()))) &&
            site.FullName is
            "System.Boolean System.Reflection.Emit.AssemblyBuilder::get_IsDynamic()" or
            "System.String System.Reflection.Emit.AssemblyBuilder::get_Location()" or
            "System.String System.Reflection.Emit.AssemblyBuilder::get_CodeBase()" or
            "System.Reflection.MethodInfo System.Reflection.Emit.AssemblyBuilder::get_EntryPoint()" or
            "System.Type[] System.Reflection.Emit.AssemblyBuilder::GetExportedTypes()" or
            "System.IO.FileStream System.Reflection.Emit.AssemblyBuilder::GetFile(System.String)" or
            "System.IO.FileStream[] System.Reflection.Emit.AssemblyBuilder::GetFiles(System.Boolean)" or
            "System.String[] System.Reflection.Emit.AssemblyBuilder::GetManifestResourceNames()" or
            "System.Reflection.ManifestResourceInfo System.Reflection.Emit.AssemblyBuilder::GetManifestResourceInfo(System.String)" or
            "System.IO.Stream System.Reflection.Emit.AssemblyBuilder::GetManifestResourceStream(System.String)" or
            "System.IO.Stream System.Reflection.Emit.AssemblyBuilder::GetManifestResourceStream(System.Type,System.String)";

        private static bool TryEmitAssemblyReflection(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (!IsEmitAssemblyReflection(site) || args.Length != site.Parameters.Count ||
                target is not GuestAssembly { EmitType: not null }) return false;
            switch (site.Name)
            {
                case "get_IsDynamic": result = true; return true;
                case "get_Location": result = string.Empty; return true;
                case "get_EntryPoint": return true;
                default: throw DynamicAssemblyMemberUnsupported();
            }
        }

        private static NotSupportedException DynamicAssemblyMemberUnsupported() =>
            new("The invoked member is not supported in a dynamic assembly.");

        private static bool TryModuleApi(ManagedVm vm, MethodReference method, object? receiver, object?[] args, out object? result)
        {
            result = null;
            var owner = method.DeclaringType.FullName;
            string name = method.Name;
            if (receiver is ModuleNameFilters filters && filters.TryInvoke(vm, method, args, out result)) return true;
            if (receiver != null && IsAssemblyActivation(method))
            {
                result = CreateAssemblyInstance(vm, method, receiver, args);
                return true;
            }
            if (IsModuleFindTypes(method) && receiver != null)
            {
                result = FindModuleTypes(vm, method, receiver, (BclDelegate?)args[0], args[1]);
                return true;
            }
            if (receiver is GuestObject subclass && IsReflectionBaseConstructor(method) &&
                vm.IsGuestAssignable(subclass.Type, method.DeclaringType)) return true;
            if (receiver is PackageAssemblies.ResourceModule resource && owner == "System.Reflection.Module")
            {
                return TryResourceModule(vm, method, resource, args, out result);
            }
            if (receiver is GuestModule { Definition: var globalsModule } && IsModuleGlobalsApi(method))
            {
                return TryModuleGlobals(vm, method, globalsModule, args, out result);
            }
            bool lookup = IsAssemblyTypeLookup(method);
            if (lookup || IsTypeEnumeration(method))
            {
                var module = receiver switch
                {
                    GuestAssembly a => a.Definition.MainModule,
                    GuestModule m => m.Definition,
                    CoreLibraryAssembly => FrameworkTypeDefinition(method.Module.TypeSystem.Object)?.Module,
                    _ => null
                };
                if (module == null)
                {
                    if (lookup && owner == "System.Reflection.Assembly" && receiver is GuestObject supplied &&
                        vm.IsGuestAssignable(supplied.Type, method.DeclaringType))
                    {
                        if (args.Length == 3) throw new NotImplementedException();
                        result = CallFrameworkVirtual(vm, owner, receiver, "GetType", [args[0], args is [_, true], false]);
                        return true;
                    }
                    if (owner == "System.Reflection.Module" && name == "GetTypes" && receiver is GuestObject custom &&
                        vm.IsGuestAssignable(custom.Type, method.DeclaringType)) throw new NotImplementedException();
                    return false;
                }
                if (receiver is GuestAssembly { EmitType: not null } && name is "get_ExportedTypes" or "GetExportedTypes")
                    throw DynamicAssemblyMemberUnsupported();
                bool emitBuilder = receiver is GuestModule { EmitType: not null };
                result = lookup ? LookupReflectedType(vm, module, method, args, emitBuilder) : EnumerateTypes(vm, method, module, emitBuilder);
                return true;
            }
            if (TryForwardedTypes(vm, method, receiver, args, out result) ||
                TryAssemblyStream(vm, method, receiver, args, out result) || TryManifestResource(vm, method, receiver, args, out result))
            {
                return true;
            }

            if (owner == "System.Runtime.CompilerServices.RuntimeHelpers")
            {
                switch (name, args)
                {
                    case ("RunClassConstructor", [VmTypeHandle { Type: { } initialized }]):
                        vm.RunInitializer(initialized); return true;
                    case ("RunModuleConstructor", [GuestModuleHandle { Definition: { } module }]):
                        vm.RunInitializer(module.Types[0]); return true;
                    case ("GetObjectValue", [var value]): result = vm.Copy(value); return true;
                }
            }
            if (owner == "System.ModuleHandle")
            {
                return TryModuleHandle(vm, method, receiver, args, out result);
            }
            if (receiver == CoreLibrary && owner == "System.Reflection.Assembly")
            {
                switch (name, args)
                {
                    case ("get_FullName" or "ToString", []): result = CoreIdentity.FullName; return true;
                    case ("GetName", [] or [bool]): result = new AssemblyName(CoreIdentity.FullName); return true;
                    case ("get_IsDynamic", []):
                    case ("get_IsCollectible", []): result = false; return true;
                    case ("get_ManifestModule", []) when FrameworkTypeDefinition(method.Module.TypeSystem.Object) is { } coreType:
                        result = ReflectModule(coreType.Module); return true;
                    case ("GetModules" or "GetLoadedModules" or "get_Modules", [] or [bool])
                        when IsModuleApi(method) && FrameworkTypeDefinition(method.Module.TypeSystem.Object) is { } coreType:
                        result = EnumerateAssemblyModules(vm, method, coreType.Module.Assembly, includeResources: false); return true;
                }
            }
            if (owner == "System.Reflection.AssemblyName")
            {
                if (name == ".ctor" && args is [string display]) { result = new AssemblyName(display); return true; }
                if (receiver is not AssemblyName identity || args.Length != 0)
                {
                    return false;
                }

                switch (name)
                {
                    case "get_Name": result = identity.Name; return true;
                    case "get_FullName" or "ToString": result = identity.FullName; return true;
                    case "get_Version": result = identity.Version; return true;
                    case "get_CultureName": result = identity.CultureName; return true;
                    case "GetPublicKeyToken": result = identity.GetPublicKeyToken(); return true;
                }
            }
            if (name is "get_MetadataToken" or "get_Module" or "get_Assembly" && args.Length == 0)
            {
                if (name != "get_MetadataToken" && receiver is BclType typeBuilder && EmitBuilderModule(typeBuilder) is { } builderModule)
                {
                    result = name == "get_Module" ? builderModule : builderModule.EmitAssembly;
                    return true;
                }
                var member = MemberDeclaration(vm, receiver);
                if (member is { } definition)
                {
                    if (name == "get_MetadataToken")
                    {
                        result = FrameworkMetadataToken(definition);
                        return true;
                    }
                    var module = definition is TypeDefinition type ? type.Module : definition.DeclaringType.Module;
                    result = name == "get_Module" ? ReflectModule(module) : ReflectModuleAssembly(module);
                    return true;
                }
                if (name != "get_MetadataToken" && receiver is BclType shape && ReflectedTypeModule(vm, method.Module, shape.Metadata) is { } elementModule)
                {
                    result = name == "get_Module" ? ReflectModule(elementModule) : ReflectModuleAssembly(elementModule);
                    return true;
                }
                if (name == "get_Module" && receiver is MappedMethod { Site.DeclaringType: ArrayType array } &&
                    ReflectedTypeModule(vm, method.Module, array) is { } arrayModule)
                {
                    result = ReflectModule(arrayModule);
                    return true;
                }
                if (name == "get_MetadataToken" && receiver is BclType shapeToken && shapeToken.Metadata is ArrayType or ByReferenceType or PointerType or FunctionPointerType)
                {
                    if (ReflectedTypeModule(vm, method.Module, shapeToken.Metadata) != null)
                    {
                        result = (int)TokenType.TypeDef;
                        return true;
                    }
                }
                if (name == "get_Assembly" && receiver is BclType platform &&
                    PackageAssemblies.IsFramework(PackageAssemblies.Scope(platform.Metadata)) &&
                    CoreAssemblyType(method.Module, platform.Metadata.GetElementType().FullName, false) != null)
                {
                    result = CoreLibrary; return true;
                }
            }
            if (owner is not ("System.Reflection.Assembly" or "System.Reflection.Module"))
            {
                return false;
            }

            if (!method.HasThis)
            {
                switch (name, args)
                {
                    case ("LoadFile", [var path]) when vm.Files != null && IsAssemblyFileLoad(method):
                        result = LoadAssemblyFile(vm, method, (string?)path); return true;
                    case ("GetEntryAssembly", []) when IsEntryAssemblyQuery(method):
                        result = vm.EntryAssembly is { } entry ? ReflectAssembly(entry) : null; return true;
                    case ("GetExecutingAssembly" or "GetCallingAssembly", []):
                        result = ReflectAssembly(IlMachine.CurrentAssembly(vm, name == "GetCallingAssembly")); return true;
                    case ("Load", [var id]) when id is string or AssemblyName:
                        var requested = id is string display ? new AssemblyName(display) : (AssemblyName)id;
                        var loaded = ReflectionImage(vm, requested, IlMachine.CurrentAssembly(vm, false)) ??
                            throw new FileNotFoundException($"Assembly '{requested}' is unavailable.");
                        result = ReflectModuleAssembly(loaded.MainModule); return true;
                    case ("op_Equality" or "op_Inequality", [var left, var right]):
                        result = (name == "op_Equality") == Equals(left, right); return true;
                    default: return false;
                }
            }
            if (receiver is GuestAssembly assembly)
            {
                var definition = assembly.Definition;
                bool emit = PackageAssemblies.IsEmitModule(definition.MainModule);
                switch (name, args)
                {
                    case ("get_FullName" or "ToString", []): result = definition.Name.FullName; return true;
                    case ("GetName", [] or [bool]): result = new AssemblyName(definition.Name.FullName); return true;
                    case ("get_ManifestModule", []): result = ReflectModule(definition.MainModule); return true;
                    case ("get_IsDynamic", []): result = emit; return true;
                    case ("get_IsCollectible", []):
                        result = ModuleIsCollectible(definition.MainModule); return true;
                    case ("GetModules" or "GetLoadedModules" or "get_Modules", [] or [bool]):
                        result = EnumerateAssemblyModules(vm, method, definition, args is [true] || name == "get_Modules"); return true;
                }
                if (IsFrameworkModule(definition.MainModule))
                {
                    return false;
                }

                switch (name, args)
                {
                    case ("get_Location", []) when emit: result = string.Empty; return true;
                    case ("get_Location", []):
                        result = vm.AssemblyFilePaths.TryGetValue(definition, out var location) ? location :
                            vm.Assemblies.IsStreamModule(definition.MainModule) ? string.Empty : vm.Assemblies.PackagePath(definition.MainModule);
                        return true;
                    case ("GetModule", [var requested]):
                        var moduleName = (string?)requested;
                        ArgumentException.ThrowIfNullOrEmpty(moduleName);
                        foreach (var module in definition.Modules)
                        {
                            vm.Tick();
                            if (string.Equals(moduleName, module.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                result = ReflectModule(module);
                                return true;
                            }
                        }
                        if (vm.Assemblies.MixedAssemblyModules(definition) is { } mixed)
                        {
                            foreach (var file in mixed)
                            {
                                vm.Tick();
                                if (file.Resource is { } linked && string.Equals(moduleName, linked.Name, StringComparison.OrdinalIgnoreCase))
                                {
                                    linked.Load();
                                    result = linked;
                                    break;
                                }
                            }
                        }
                        return true;
                    case ("get_ImageRuntimeVersion", []): result = definition.MainModule.RuntimeVersion; return true;
                    case ("get_ReflectionOnly" or "get_GlobalAssemblyCache", []): result = false; return true;
                    case ("get_EntryPoint", []):
                        var entry = definition.EntryPoint;
                        result = entry == null ? null : new BclMethod(entry, entry.DeclaringType, entry.DeclaringType); return true;
                    case ("GetManifestResourceNames", []):
                        if (assembly.EmitType != null) throw DynamicAssemblyMemberUnsupported();
                        result = definition.MainModule.Resources.Select(r => r.Name).ToArray(); return true;
                    case ("GetReferencedAssemblies", []):
                        var references = definition.MainModule.AssemblyReferences;
                        var names = vm.NewArray(((ArrayType)method.ReturnType).ElementType, GenericContext.Empty, references.Count);
                        for (int i = 0; i < references.Count; ++i)
                        {
                            names.SetValue(new AssemblyName(references[i].FullName), i);
                        }

                        result = names; return true;
                }
            }
            var image = receiver switch { GuestAssembly a => a.Definition.MainModule, GuestModule m => m.Definition, _ => null };
            if (image == null)
            {
                return false;
            }

            if (IsFrameworkModule(image))
            {
                return TryFrameworkModule(image, vm, name, args, out result);
            }

            bool emitModule = PackageAssemblies.IsEmitModule(image);
            switch (name, args)
            {
                case ("get_MetadataToken", []): result = image.MetadataToken.ToInt32(); return true;
                case ("get_Assembly", []): result = (receiver as GuestModule)?.EmitAssembly ?? ReflectAssembly(image.Assembly); return true;
                case ("ToString" or "get_ScopeName", []): result = image.Name; return true;
                case ("get_Name", []) when emitModule: result = EmitModuleName; return true;
                case ("get_FullyQualifiedName", []) when emitModule:
                    result = receiver is GuestModule { EmitType: not null } ? image.Name : EmitModuleName;
                    return true;
                case ("get_Name" or "get_FullyQualifiedName", []):
                    var path = vm.Assemblies.IsStreamModule(image) ? "<Unknown>" : vm.Assemblies.PackagePath(image);
                    result = name == "get_Name" ? Path.GetFileName(path) : path;
                    return true;
                case ("IsResource", []): result = false; return true;
                case ("get_ModuleVersionId", []): result = image.Mvid; return true;
                case ("get_ModuleHandle", []): result = new GuestModuleHandle(image); return true;
                case ("ResolveSignature" or "ResolveString", [int]) when emitModule:
                    throw new NotSupportedException("Raw metadata heaps are unavailable for emitted modules.");
                case ("ResolveSignature", [int token]):
                    result = vm.Assemblies.ReadMetadata(image, reader => SignatureBlob(reader, token)); return true;
                case ("ResolveString", [int token]):
                    if ((uint)token >> 24 != 0x70)
                    {
                        throw new ArgumentException("Expected a user-string token.");
                    }

                    result = vm.Assemblies.ReadMetadata(image, reader => reader.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF))); return true;
                case ("ResolveMember" or "ResolveType" or "ResolveField" or "ResolveMethod", [int token, ..]) when args.Length is 1 or 3:
                    var bindings = args.Length == 1 ? GenericContext.Empty : new GenericContext(
                        TokenArguments(args[1]), TokenArguments(args[2]));
                    if (emitModule) CheckToken(vm, image, token, "metadataToken");
                    result = ResolveToken(vm, LookupModuleToken(image, token), name, bindings) ??
                        throw new ArgumentException($"Cannot resolve token 0x{token:X8} with {name} in '{image.Name}'.");
                    return true;
                default: return false;
            }
        }

        private static Array EnumerateAssemblyModules(ManagedVm vm, MethodReference method, AssemblyDefinition assembly, bool includeResources)
        {
            bool load = method.Name == "GetModules";
            var mixed = vm.Assemblies.MixedAssemblyModules(assembly);
            // Preserve CoreCLR's GetModules failure for assemblies with only resource File rows.
            if (mixed == null && load && !vm.Profile.MonoCompatibility &&
                !IsFrameworkModule(assembly.MainModule) && !PackageAssemblies.IsEmitModule(assembly.MainModule) &&
                vm.Assemblies.ReadMetadata(assembly.MainModule, reader =>
                    reader.AssemblyFiles.Any(file => !reader.GetAssemblyFile(file).ContainsMetadata)))
            {
                throw new FileLoadException("Cannot load additional modules in this assembly.");
            }

            var element = method.ReturnType is ArrayType array ? array.ElementType : ((GenericInstanceType)method.ReturnType).GenericArguments[0];
            if (includeResources && mixed != null)
            {
                var included = new List<object>(mixed.Count);
                foreach (var file in mixed)
                {
                    vm.Tick();
                    if (file.Resource is { } linked)
                    {
                        if (load) linked.Load();
                        if (linked.IsLoaded) included.Add(linked);
                    }
                    else
                    {
                        included.Add(ReflectModule(file.Code!));
                    }
                }
                var result = vm.NewArray(element, GenericContext.Empty, included.Count);
                for (int i = 0; i < included.Count; i++) result.SetValue(included[i], i);
                return result;
            }

            var modules = vm.NewArray(element, GenericContext.Empty, assembly.Modules.Count);
            for (int i = 0; i < assembly.Modules.Count; i++)
            {
                vm.Tick();
                modules.SetValue(ReflectModule(assembly.Modules[i]), i);
            }
            return modules;
        }

        private static bool TryResourceModule(ManagedVm vm, MethodReference method, PackageAssemblies.ResourceModule resource,
            object?[] args, out object? result)
        {
            result = null;
            switch (method.Name, args)
            {
                case ("get_Assembly", []): result = ReflectAssembly(resource.Assembly); return true;
                case ("get_Name" or "get_ScopeName" or "ToString", []): result = resource.Name; return true;
                case ("get_FullyQualifiedName", []): result = resource.Path; return true;
                case ("get_MetadataToken", []): result = 0; return true;
                case ("get_ModuleHandle", []): result = new GuestModuleHandle(null, resource); return true;
                case ("IsResource", []): result = true; return true;
            }
            if (IsAssemblyTypeLookup(method))
            {
                ArgumentException.ThrowIfNullOrEmpty((string?)args[0], "className");
                return true;
            }
            if (IsTypeEnumeration(method) || IsModuleGlobalsApi(method))
            {
                if (method.ReturnType is ArrayType array)
                    result = vm.NewArray(array.ElementType, GenericContext.Empty, 0);
                else
                    ArgumentNullException.ThrowIfNull(args[0], "name");
                return true;
            }
            return false;
        }

        private static bool Visible(TypeDefinition type) => type.DeclaringType == null ? type.IsPublic : type.IsNestedPublic && Visible(type.DeclaringType);

        private static bool TryFrameworkModule(ModuleDefinition module, ManagedVm vm, string name, object?[] args, out object? result)
        {
            result = null;
            switch (name, args)
            {
                case ("get_Assembly", []): result = ReflectModuleAssembly(module); return true;
                case ("ToString" or "get_Name" or "get_ScopeName", []): result = module.Name; return true;
                case ("get_ModuleVersionId", []): result = module.Mvid; return true;
                case ("get_MetadataToken", []): result = module.MetadataToken.ToInt32(); return true;
                case ("get_ModuleHandle", []): result = new GuestModuleHandle(module); return true;
                case ("IsResource", []): result = false; return true;
                case ("ResolveSignature", [int token]):
                    CheckToken(vm, module, token, "metadataToken");
                    if ((uint)token >> 24 is not (0x04 or 0x06 or 0x0a or 0x11 or 0x1b))
                    {
                        throw new ArgumentException($"Token 0x{token:X8} has no signature.", "metadataToken");
                    }
                    result = Catalog.Value.OriginalSignature(module, token);
                    return true;
                case ("ResolveString", [int token]):
                    if ((uint)token >> 24 != 0x70)
                    {
                        throw new ArgumentException("Expected a user-string token.");
                    }
                    result = Catalog.Value.OriginalUserString(module, token);
                    return true;
                case ("ResolveMember" or "ResolveType" or "ResolveField" or "ResolveMethod", [int token, ..]) when args.Length is 1 or 3:
                    var context = new GenericContext(args.Length == 1 ? [] : TokenArguments(args[1]),
                        args.Length == 1 ? [] : TokenArguments(args[2]), RequireArguments: true);
                    int table = token >> 24;
                    string kind = name == "ResolveMember" ? table switch
                    {
                        0x01 or 0x02 or 0x1b => "ResolveType",
                        0x04 => "ResolveField",
                        0x06 or 0x2b => "ResolveMethod",
                        0x0a => "ResolveMember",
                        _ => throw new ArgumentException($"Token 0x{token:X8} is not a member token.")
                    } : name;
                    string parameter = kind switch
                    {
                        "ResolveType" when table is 0x01 or 0x02 or 0x1b => "typeToken",
                        "ResolveMethod" when table is 0x06 or 0x0a or 0x2b => "methodToken",
                        "ResolveField" when table is 0x04 or 0x0a => "fieldToken",
                        "ResolveMember" => "metadataToken",
                        _ => throw new ArgumentException($"Token 0x{token:X8} has the wrong metadata kind for {name}.", "metadataToken")
                    };
                    CheckToken(vm, module, token, parameter);
                    try
                    {
                        result = ResolveToken(vm, LookupModuleToken(module, token), kind, context, frameworkMetadata: true) ??
                            throw new ArgumentException($"Cannot resolve token 0x{token:X8} with {name} in '{module.Name}'.", "metadataToken");
                    }
                    catch (BadImageFormatException error)
                    {
                        throw new ArgumentException($"Cannot resolve token 0x{token:X8} with {name} in '{module.Name}'.", error);
                    }
                    return true;
                default: return false;
            }
        }

        private static TypeReference[] TokenArguments(object? input) => input is null ? [] :
            input is Array types ? types.Cast<object?>().Select(t => (t as BclType)?.Metadata ?? throw new ArgumentException("Invalid generic type context.")).ToArray()
            : throw new ArgumentException("Expected a type array.");

        private static object? ResolveToken(ManagedVm vm, IMetadataTokenProvider? member, string name, GenericContext generics,
            bool frameworkMetadata = false)
        {
            if (member is TypeReference type && name is "ResolveType" or "ResolveMember")
            {
                if (type is TypeDefinition emitted && PackageAssemblies.IsEmitModule(emitted.Module))
                {
                    EnsureEmitTypeLoadable(vm, emitted);
                    return InternType(vm, new BclType(vm.ResolveType(type, generics)));
                }
                return new BclType(vm.ResolveType(type, generics));
            }

            if (member is MethodReference site && name is "ResolveMethod" or "ResolveMember")
            {
                if (site is MethodDefinition emitted && PackageAssemblies.IsEmitModule(emitted.Module))
                    EnsureEmitTypeLoadable(vm, emitted.DeclaringType);
                if (frameworkMetadata && site.DeclaringType is ArrayType array)
                {
                    return ResolveArrayMember(vm, site, array, generics);
                }
                if (vm.MetadataMethod(site, generics, frameworkMetadata) is { } method)
                {
                    return new BclMethod(method.Method, method.Type, method.Type, site is GenericInstanceMethod g ?
                        g.GenericArguments.Select(t => vm.ResolveType(t, generics)).ToArray() : null);
                }
            }

            if (member is FieldReference field && name is "ResolveField" or "ResolveMember" &&
                vm.MetadataField(field, generics, frameworkMetadata) is { } match)
            {
                if (field is FieldDefinition emitted && PackageAssemblies.IsEmitModule(emitted.Module))
                    EnsureEmitTypeLoadable(vm, emitted.DeclaringType);
                return new BclField(match.Field, match.Owner, match.Owner);
            }

            return null;
        }

        private static (string Operation, string Parameter)? ModuleHandleTokenApi(MethodReference method)
        {
            if (!method.HasThis || !ValidScalarSignature(method) ||
                method.Parameters is not ([{ ParameterType.MetadataType: MetadataType.Int32 }] or
                    [{ ParameterType.MetadataType: MetadataType.Int32 },
                     { ParameterType.FullName: "System.RuntimeTypeHandle[]" }, { ParameterType.FullName: "System.RuntimeTypeHandle[]" }]))
            {
                return null;
            }

            return (method.Name, method.ReturnType.FullName, method.Parameters.Count) switch
            {
                ("ResolveTypeHandle", "System.RuntimeTypeHandle", _) or
                ("GetRuntimeTypeHandleFromMetadataToken", "System.RuntimeTypeHandle", 1) => ("ResolveType", "typeToken"),
                ("ResolveMethodHandle", "System.RuntimeMethodHandle", _) or
                ("GetRuntimeMethodHandleFromMetadataToken", "System.RuntimeMethodHandle", 1) => ("ResolveMethod", "methodToken"),
                ("ResolveFieldHandle", "System.RuntimeFieldHandle", _) or
                ("GetRuntimeFieldHandleFromMetadataToken", "System.RuntimeFieldHandle", 1) => ("ResolveField", "fieldToken"),
                _ => null
            };
        }

        private static bool TryModuleHandle(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            if (TryHandleComparison<GuestModuleHandle>(site, target, args, out result))
            {
                return true;
            }

            if (target is not GuestModuleHandle handle || ModuleHandleTokenApi(site) is not { } api || args[0] is not int token)
            {
                return false;
            }

            if (handle.Resource != null)
            {
                throw new NotSupportedException("Resource modules have no CLI metadata.");
            }
            var module = handle.Definition ?? throw new InvalidOperationException("The module handle is empty.");
            CheckToken(vm, module, token, api.Parameter);

            var context = new GenericContext(
                args.Length == 1 ? [] : TokenHandleArguments(vm, args[1]),
                args.Length == 1 ? [] : TokenHandleArguments(vm, args[2]), RequireArguments: true);
            var member = LookupModuleToken(module, token);
            result = ResolveToken(vm, member, api.Operation, context, IsFrameworkModule(module)) switch
            {
                BclType type => new VmTypeHandle(type.Metadata),
                BclMethod method => new GuestMethodHandle(method),
                MappedMethod { Site.DeclaringType: ArrayType } array => new GuestMethodHandle(null, array),
                BclField { Metadata.IsLiteral: false } field => new GuestFieldHandle(field),
                _ when member is FieldReference && api.Operation == "ResolveField" => throw new MissingFieldException(),
                _ when member is MethodReference && api.Operation == "ResolveMethod" => throw new MissingMethodException(),
                _ when api.Operation == "ResolveType" => throw new TypeLoadException($"Token 0x{token:X8} does not identify a type."),
                _ => throw new BadImageFormatException($"Token 0x{token:X8} has the wrong metadata kind for {site.Name}.")
            };
            return true;
        }

        private static void CheckToken(ManagedVm vm, ModuleDefinition module, int token, string parameter)
        {
            bool valid = PackageAssemblies.IsEmitModule(module) ? LookupModuleToken(module, token) != null :
                IsFrameworkModule(module) ? Catalog.Value.IsOriginalToken(module, token) :
                vm.Assemblies.ReadMetadata(module, reader => IsTokenInModule(reader, token));
            if (!valid)
            {
                throw new ArgumentOutOfRangeException(parameter, $"Token 0x{token:X8} is outside '{module.Name}'.");
            }
        }

        private static IMetadataTokenProvider? LookupModuleToken(ModuleDefinition module, int token) =>
            PackageAssemblies.IsEmitModule(module) ? PackageAssemblies.LookupEmitToken(module, token) :
                IsFrameworkModule(module) ? Catalog.Value.LookupOriginalToken(module, token) : module.LookupToken(token);

        private static bool IsTokenInModule(Metadata.MetadataReader reader, int token)
        {
            int row = token & 0xFFFFFF;
            uint table = (uint)token >> 24;
            return row != 0 && (table == 0x70 ? row < reader.GetHeapSize(HeapIndex.UserString) :
                table <= (uint)TableIndex.GenericParamConstraint && row <= reader.GetTableRowCount((TableIndex)table));
        }

        private static TypeReference[] TokenHandleArguments(ManagedVm vm, object? input)
        {
            if (input is null)
            {
                return [];
            }
            if (input is not Array array || vm.ArrayElementType(array) is not { FullName: "System.RuntimeTypeHandle" } element ||
                !ScalarPlatformType(element))
            {
                throw new ArgumentException("Expected a runtime type handle array.");
            }

            vm.ChargeBlock(array.Length);
            // A default handle is harmless in a slot unused by the token signature.
            return array.Cast<object?>().Select(value => value is VmTypeHandle handle ? handle.Type! :
                throw new ArgumentException("Invalid generic context handle.")).ToArray();
        }

        private static byte[] SignatureBlob(Metadata.MetadataReader reader, int token)
        {
            var handle = MetadataTokens.EntityHandle(token);
            var signature = handle.Kind switch
            {
                Metadata.HandleKind.FieldDefinition => reader.GetFieldDefinition((Metadata.FieldDefinitionHandle)handle).Signature,
                Metadata.HandleKind.MethodDefinition => reader.GetMethodDefinition((Metadata.MethodDefinitionHandle)handle).Signature,
                Metadata.HandleKind.MemberReference => reader.GetMemberReference((Metadata.MemberReferenceHandle)handle).Signature,
                Metadata.HandleKind.StandaloneSignature => reader.GetStandaloneSignature((Metadata.StandaloneSignatureHandle)handle).Signature,
                Metadata.HandleKind.TypeSpecification => reader.GetTypeSpecification((Metadata.TypeSpecificationHandle)handle).Signature,
                Metadata.HandleKind.MethodSpecification => reader.GetMethodSpecification((Metadata.MethodSpecificationHandle)handle).Signature,
                _ => throw new ArgumentException($"Token 0x{token:X8} has no signature.")
            };
            return reader.GetBlobBytes(signature);
        }
    }

    internal partial class ManagedVm
    {
        internal void RunInitializer(TypeReference type)
        {
            if (FindGuestType(type) != null)
            {
                Initialize(type);
            }
            // Framework initializers run as part of the statically bound framework implementation.
        }

        internal (MethodDefinition Method, TypeReference Type)? MetadataMethod(MethodReference method, GenericContext context,
            bool frameworkMetadata = false)
        {
            var owner = ResolveType(method.DeclaringType, context);
            return FindMethod(method, owner, frameworkMetadata);
        }

        internal (FieldDefinition Field, TypeReference Owner)? MetadataField(FieldReference field, GenericContext context,
            bool frameworkMetadata = false)
        {
            var owner = ResolveType(field.DeclaringType, context);
            if (field is FieldDefinition definition)
            {
                return (definition, owner);
            }

            var signature = TypeKey(ResolveType(field.FieldType, GenericContext.For(owner)));
            foreach (var (type, declaring) in Ancestors(owner, frameworkOnly: frameworkMetadata))
            {
                if (declaring.Fields.FirstOrDefault(candidate => candidate.Name == field.Name &&
                    TypeKey(ResolveType(candidate.FieldType, GenericContext.For(type))) == signature) is { } match)
                {
                    return (match, type);
                }
            }

            return null;
        }
    }
}
