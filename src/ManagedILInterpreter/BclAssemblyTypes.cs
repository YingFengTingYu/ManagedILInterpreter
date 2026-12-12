using Mono.Cecil;
using AssemblyName = System.Reflection.AssemblyName;
using ParsedName = System.Reflection.Metadata.TypeName;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed partial class FrameworkCatalog
        {
            internal AssemblyDefinition? ByDisplayName(AssemblyName requested) =>
                requested.Name != null && assemblies.TryGetValue(requested.Name, out var image) &&
                PackageAssemblies.MatchesDisplayName(requested, image.Name, allowHigherVersion: true) ? image : null;
        }

        private static AssemblyDefinition? ReflectionImage(ManagedVm vm, AssemblyName name, AssemblyDefinition? requester = null) =>
            vm.Assemblies.ByDisplayName(name, vm.Profile.MonoCompatibility, requester) ?? Catalog.Value.ByDisplayName(name) ??
            vm.Assemblies.ResolveStreamName(name, requester);

        private static TypeDefinition? LookupAssemblyType(ManagedVm vm, AssemblyDefinition assembly, string name, bool ignoreCase,
            bool throwOnMissingAssembly = false) =>
            LookupImageType(vm, assembly.MainModule, name, ignoreCase, moduleOnly: false, throwOnMissingAssembly);

        // Names use Cecil's '/' for nested types. A forwarder names a destination assembly,
        // including for nested types whose forwarding assembly has only a top-level ExportedType.
        private static TypeDefinition? LookupImageType(ManagedVm vm, ModuleDefinition module, string name, bool ignoreCase,
            bool moduleOnly, bool throwOnMissingAssembly = false)
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            int slash = name.IndexOf('/');
            var top = slash < 0 ? name : name[..slash];
            HashSet<ModuleDefinition>? visited = null;
            while (true)
            {
                if (LookupModuleType(vm, module, name, ignoreCase) is { } type)
                {
                    return IsBigIntegerType(type) ? vm.Assemblies.BigIntegerDefinition() : type;
                }
                if (!moduleOnly)
                {
                    var modules = module.Assembly.Modules;
                    for (int i = 1; i < modules.Count; i++)
                    {
                        if (LookupModuleType(vm, modules[i], name, ignoreCase) is { } linked) return linked;
                    }
                }

                ExportedType? forward = null;
                foreach (var exported in module.ExportedTypes)
                {
                    vm.Tick();
                    if (exported.IsForwarder && exported.DeclaringType == null && string.Equals(exported.FullName, top, comparison))
                    {
                        forward = exported;
                        break;
                    }
                }
                if (forward?.Scope is not AssemblyNameReference scope) return null;
                if (ReflectionImage(vm, new AssemblyName(scope.FullName), module.Assembly) is not { } destination)
                {
                    if (throwOnMissingAssembly) throw new FileNotFoundException($"Could not load file or assembly '{scope.FullName}'.", scope.FullName);
                    return null;
                }
                visited ??= [];
                if (!visited.Add(module)) throw new TypeLoadException($"Cyclic type forwarder for '{name}'.");
                module = destination.MainModule;
                moduleOnly = false;
            }
        }

        private static TypeDefinition? LookupModuleType(ManagedVm vm, ModuleDefinition module, string name, bool ignoreCase)
        {
            vm.Tick();
            if (!ignoreCase) return module.GetType(name) is { MetadataToken.RID: not 1 } found ? found : null;
            foreach (var type in module.GetTypes())
            {
                vm.Tick();
                if (type.MetadataToken.RID != 1 && string.Equals(type.FullName, name, StringComparison.OrdinalIgnoreCase)) return type;
            }
            return null;
        }

        private static object? LookupReflectedType(ManagedVm vm, ModuleDefinition module, MethodReference site, object?[] args, bool emitBuilder)
        {
            bool moduleQuery = site.DeclaringType.FullName == "System.Reflection.Module";
            string parameter = moduleQuery ? "className" : "name";
            string? name = (string?)args[0];
            PortableHostGuards.ThrowIfNullOrEmpty(name, parameter);
            if (name.Length > 16384) throw new VmLimitException("Reflected type name exceeds the mod size limit.");
            bool throws = args.Length > 1 && (!moduleQuery || args.Length == 3) && args[1] is true;
            bool ignore = args.Length == 3 ? args[2] is true : moduleQuery && args.Length == 2 && args[1] is true;
            ParsedName? parsed = null;
            if (throws) parsed = ParsedName.Parse(name, new() { MaxNodes = 128 });
            else ParsedName.TryParse(name, out parsed, new() { MaxNodes = 128 });
            if (parsed?.AssemblyName != null && throws) throw new ArgumentException("An assembly-qualified name is invalid for this lookup.");
            var scope = emitBuilder ? TypeLookupScope.EmitModuleBuilder : moduleQuery ? TypeLookupScope.Module : TypeLookupScope.Assembly;
            return parsed is { AssemblyName: null } ? ResolvePackageTypeName(vm, module, parsed, ignore, throws, lookupScope: scope) : null;
        }

        private static bool IsAssemblyTypeLookup(MethodReference method) =>
            method.Name == "GetType" && method.HasThis && !method.HasGenericParameters &&
            method.Parameters.Count is >= 1 and <= 3 && ValidScalarSignature(method) &&
            (CapabilityType(method.DeclaringType, "System.Reflection.Assembly") || CapabilityType(method.DeclaringType, "System.Reflection.Module")) &&
            CapabilityType(method.ReturnType, "System.Type") && CapabilityType(method.Parameters[0].ParameterType, "System.String") &&
            method.Parameters.Skip(1).All(p => CapabilityType(p.ParameterType, "System.Boolean"));

        private static bool IsTypeEnumeration(MethodReference method)
        {
            if (method.Name is not ("get_DefinedTypes" or "get_ExportedTypes" or "GetExportedTypes" or "GetTypes") ||
                !method.HasThis || method.Parameters.Count != 0 || method.HasGenericParameters || !ValidScalarSignature(method))
                return false;
            if (!CapabilityType(method.DeclaringType, "System.Reflection.Assembly") &&
                !(method.Name == "GetTypes" && CapabilityType(method.DeclaringType, "System.Reflection.Module"))) return false;
            return method.Name is "GetTypes" or "GetExportedTypes"
                ? method.ReturnType is ArrayType { IsVector: true } array && CapabilityType(array.ElementType, "System.Type")
                : method.ReturnType is GenericInstanceType { GenericArguments.Count: 1 } seq &&
                  CapabilityType(seq.ElementType, "System.Collections.Generic.IEnumerable`1") &&
                  CapabilityType(seq.GenericArguments[0], method.Name == "get_DefinedTypes" ? "System.Reflection.TypeInfo" : "System.Type");
        }

        private static Array EnumerateTypes(ManagedVm vm, MethodReference site, ModuleDefinition module, bool emitBuilder)
        {
            bool exported = site.Name is "get_ExportedTypes" or "GetExportedTypes";
            IEnumerable<ModuleDefinition> modules = !exported && site.DeclaringType.FullName == "System.Reflection.Assembly"
                ? module.Assembly.Modules : [module];
            // Cecil walks nested types depth-first. Reflection enumerates TypeDef rows in metadata order within each module.
            var types = new List<TypeDefinition>();
            var metadataOrder = Comparer<TypeDefinition>.Create(static (left, right) => FrameworkMetadataToken(left).CompareTo(FrameworkMetadataToken(right)));
            foreach (var image in modules)
            {
                int start = types.Count;
                foreach (var type in image.GetTypes())
                {
                    vm.Tick();
                    if (type.MetadataToken.RID != 1 && (!exported || Visible(type))) types.Add(type);
                }
                types.Sort(start, types.Count - start, metadataOrder);
            }
            if (exported && module.Assembly.Modules.Count > 1)
            {
                AddLinkedExports(vm, module, types);
            }
            var element = new TypeReference("System", exported || emitBuilder ? "Type" : "RuntimeType", site.Module, site.Module.TypeSystem.CoreLibrary);
            var result = vm.NewArray(element, GenericContext.Empty, types.Count);
            if (!IsFrameworkModule(module)) return PopulateEnumeratedTypes(vm, site.Module, types, result, exported, emitBuilder);
            int index = 0;
            foreach (var type in types)
            {
                result.SetValue(InternType(vm, new BclType(type)), index++);
            }
            return result;
        }

        private static void AddLinkedExports(ManagedVm vm, ModuleDefinition manifest, List<TypeDefinition> types)
        {
            // The manifest's ExportedType table declares the externally visible linked types.
            foreach (var exported in manifest.ExportedTypes)
            {
                vm.Tick();
                var root = exported;
                while (root.IsNestedPublic && root.DeclaringType is { } parent)
                {
                    vm.Tick();
                    root = parent;
                }
                if (root is not { IsPublic: true, DeclaringType: null, IsForwarder: false, Scope: ModuleReference file })
                {
                    continue;
                }

                var image = PackageAssemblies.FindModule(manifest.Assembly, file.Name);
                if (image != null && LookupModuleType(vm, image, exported.FullName, ignoreCase: false) is { } type && Visible(type))
                {
                    types.Add(type);
                }
            }
        }
    }
}
