using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal readonly Dictionary<string, AssemblyDefinition> FileAssemblies = new(StringComparer.Ordinal);
        internal readonly Dictionary<AssemblyDefinition, string> AssemblyFilePaths = new();
    }

    internal static partial class ManagedBcl
    {
        internal static bool IsAssemblyFileLoad(MethodReference method) => !method.HasThis && ValidScalarSignature(method) &&
            method.FullName == "System.Reflection.Assembly System.Reflection.Assembly::LoadFile(System.String)";

        private static object LoadAssemblyFile(ManagedVm vm, MethodReference site, string? path)
        {
            var (file, image) = vm.Files!.ReadAssemblyFile(path);
            if (vm.FileAssemblies.TryGetValue(file, out var existing)) return ReflectAssembly(existing);

            if (vm.Profile.StreamImageCount == 0)
            {
                throw new NotSupportedException("Loading an assembly from a virtual file requires assembly stream permission.");
            }

            var (count, bytes) = vm.RemainingAssemblyStreamBudget();
            if (count <= 0 || image.Length > bytes)
            {
                throw new VmLimitException("Assembly file exceeds the configured image budget.");
            }
            for (int charged = 0; charged < image.Length; charged += ManagedVm.MaxBlockBytes)
            {
                vm.ChargeBlock(Math.Min(ManagedVm.MaxBlockBytes, image.Length - charged));
            }

            var scope = new PackageAssemblies(vm.Assemblies);
            AssemblyDefinition assembly;
            try
            {
                assembly = scope.LoadStream(image.ToArray(), null, count, bytes, out _);
                var loaderType = Catalog.Value.Find("System.Private.CoreLib", LoaderType) ??
                    new TypeReference("System.Runtime.Loader", "AssemblyLoadContext", site.Module, site.Module.TypeSystem.CoreLibrary);
                var context = new GuestLoadContext(loaderType, scope, file, collectible: false);
                vm.RegisterStreamContext(context);
                StreamContexts.Add(scope, context);
            }
            catch
            {
                scope.Dispose();
                throw;
            }

            vm.FileAssemblies.Add(file, assembly);
            vm.AssemblyFilePaths.Add(assembly, file);
            var reflected = ReflectAssembly(assembly);
            NotifyAssemblyLoaded(vm, reflected);
            return reflected;
        }
    }
}
