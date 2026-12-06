using Mono.Cecil;
using AssemblyName = System.Reflection.AssemblyName;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool IsForwardedTypeEnumeration(MethodReference method) =>
            method.Name == "GetForwardedTypes" && method.HasThis && !method.HasGenericParameters &&
            method.Parameters.Count == 0 && ValidScalarSignature(method) &&
            CapabilityType(method.DeclaringType, "System.Reflection.Assembly") &&
            method.ReturnType is ArrayType { IsVector: true } array && CapabilityType(array.ElementType, "System.Type");

        private static bool TryForwardedTypes(ManagedVm vm, MethodReference method, object? receiver, object?[] args, out object? result)
        {
            result = null;
            if (args.Length != 0 || !IsForwardedTypeEnumeration(method)) return false;
            var module = receiver switch
            {
                GuestAssembly assembly => assembly.Definition.MainModule,
                CoreLibraryAssembly => FrameworkTypeDefinition(method.Module.TypeSystem.Object)?.Module,
                _ => null
            };
            if (module == null) return false;

            var types = new List<TypeDefinition>();
            var failures = new List<Exception>();
            var dependencies = new TypeEnumerationDependencies(vm);
            foreach (var forwarder in module.ExportedTypes)
            {
                vm.Tick();
                // A nested ExportedType row is an implementation reference to its enclosing row.
                // The nested result comes from the resolved type, even when that row is absent.
                if (forwarder.DeclaringType != null || forwarder.Scope is not AssemblyNameReference scope)
                {
                    continue;
                }

                TypeDefinition type;
                try
                {
                    var target = ReflectionImage(vm, new AssemblyName(scope.FullName), module.Assembly)
                        ?? throw new FileNotFoundException($"Could not load file or assembly '{scope.FullName}'.", scope.FullName);
                    type = LookupAssemblyType(vm, target, forwarder.FullName, ignoreCase: false, throwOnMissingAssembly: true)
                        ?? throw new TypeLoadException($"Could not load type '{forwarder.FullName}' from assembly '{target.Name.FullName}'.");
                    if (!IsFrameworkModule(type.Module)) dependencies.Check(type);
                }
                catch (Exception error) when (error is TypeLoadException or FileNotFoundException or FileLoadException or BadImageFormatException)
                {
                    failures.Add(error);
                    continue;
                }

                AddForwardedHierarchy(vm, type, dependencies, types, failures);
            }

            if (failures.Count == 0)
            {
                result = TypeArray(vm, method, types);
                return true;
            }

            var values = vm.NewArray(((ArrayType)method.ReturnType).ElementType, GenericContext.Empty, types.Count + failures.Count);
            for (int i = 0; i < types.Count; i++)
            {
                values.SetValue(InternType(vm, new BclType(types[i])), i);
            }
            // CoreCLR groups the successfully loaded types first and aligns a null slot with
            // each exception. A caller can use the shared indices to locate failed types.
            var errors = new Exception?[values.Length];
            for (int i = 0; i < failures.Count; i++)
            {
                errors[types.Count + i] = failures[i];
            }
            throw CreateTypeLoadFailure(vm, method.Module, values, errors);
        }

        private static void AddForwardedHierarchy(ManagedVm vm, TypeDefinition root, TypeEnumerationDependencies dependencies,
            List<TypeDefinition> types, List<Exception> failures)
        {
            if (!root.HasNestedTypes)
            {
                types.Add(root);
                return;
            }

            var pending = new Stack<TypeDefinition>();
            var publicTypes = new List<TypeDefinition>();
            pending.Push(root);
            while (pending.TryPop(out var type))
            {
                vm.Tick();
                types.Add(type);
                if (!type.HasNestedTypes) continue;
                publicTypes.Clear();
                try
                {
                    foreach (var nested in type.NestedTypes)
                    {
                        vm.Tick();
                        try
                        {
                            if (!IsFrameworkModule(nested.Module)) dependencies.Check(nested);
                        }
                        catch (TypeLoadException)
                        {
                            // RuntimeType skips individual unloadable nested definitions.
                            continue;
                        }
                        if (nested.IsNestedPublic) publicTypes.Add(nested);
                    }
                }
                catch (Exception error) when (error is FileNotFoundException or FileLoadException or BadImageFormatException)
                {
                    failures.Add(error);
                    continue;
                }

                for (int i = publicTypes.Count - 1; i >= 0; i--)
                {
                    pending.Push(publicTypes[i]);
                }
            }
        }
    }
}
