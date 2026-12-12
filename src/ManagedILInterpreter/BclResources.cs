using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record ManifestInfo(TypeReference Type, PackageAssemblies.ResourceInfo Value) : IFrameworkValue;

        private static bool IsManifestResourceMethod(MethodReference method) => method.HasThis && method.FullName is
            "System.Reflection.ManifestResourceInfo System.Reflection.Assembly::GetManifestResourceInfo(System.String)" or
            "System.IO.Stream System.Reflection.Assembly::GetManifestResourceStream(System.String)" or
            "System.IO.Stream System.Reflection.Assembly::GetManifestResourceStream(System.Type,System.String)";

        private static bool TryManifestResource(ManagedVm vm, MethodReference method, object? receiver, object?[] args, out object? result)
        {
            result = null;
            if (receiver is ManifestInfo info && method.DeclaringType.FullName == "System.Reflection.ManifestResourceInfo" && args.Length == 0)
            {
                switch (method.Name)
                {
                    case "get_ResourceLocation": result = (int)info.Value.Location; return true;
                    case "get_FileName": result = info.Value.FileName; return true;
                    case "get_ReferencedAssembly": result = info.Value.Assembly == null ? null : ReflectAssembly(info.Value.Assembly); return true;
                }
            }
            if (receiver is not GuestAssembly && receiver != CoreLibrary || !IsManifestResourceMethod(method))
            {
                return false;
            }
            if (receiver is GuestAssembly { EmitType: not null }) throw DynamicAssemblyMemberUnsupported();

            var name = (string?)args[^1];
            if (args.Length == 2 && args[0] is BclType type)
            {
                var declared = type.Metadata.GetElementType();
                while (declared.DeclaringType != null)
                {
                    declared = declared.DeclaringType;
                }

                if (!string.IsNullOrEmpty(declared.Namespace))
                {
                    name = name == null ? declared.Namespace : declared.Namespace + "." + name;
                }
            }
            PortableHostGuards.ThrowIfNullOrEmpty(name);
            if (receiver is not GuestAssembly assembly || IsFrameworkModule(assembly.Definition.MainModule))
            {
                return true;
            }

            if (method.Name == "GetManifestResourceInfo")
            {
                var details = vm.Assemblies.GetResourceInfo(assembly.Definition, name);
                if (details != null)
                {
                    result = new ManifestInfo(method.ReturnType, details);
                }
            }
            else
            {
                var stream = vm.Assemblies.OpenResource(assembly.Definition, name);
                if (stream != null)
                {
                    result = new MemoryBuffer(method.ReturnType, stream);
                }
            }
            return true;
        }
    }
}
