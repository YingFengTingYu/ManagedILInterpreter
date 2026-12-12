using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Collections.Generic;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;
using ModuleDefinition = Mono.Cecil.ModuleDefinition;

namespace ManagedILInterpreter
{
    internal sealed partial class PackageAssemblies
    {
        private readonly HashSet<AssemblyDefinition> linkedAssemblies = [];

        private static MetadataReader ManagedMetadata(PEReader pe, string path, bool gameLibrary = false)
        {
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader is not { } cor)
                throw new BadImageFormatException($"Expected an IL-only managed image at '{path}'.");
            if ((cor.Flags & CorFlags.ILOnly) != 0) return pe.GetMetadataReader();

            // A game can provide the IL from a ReadyToRun platform library through WithLibraries.
            // Cecil reads its CLI method bodies; the native image is never loaded or executed.
            if (gameLibrary && HasReadyToRunHeader(pe, cor))
            {
                var metadata = pe.GetMetadataReader();
                if (metadata.IsAssembly && IsFramework(
                    AssemblyNameReference.Parse(metadata.GetAssemblyDefinition().GetAssemblyName().FullName)))
                {
                    return metadata;
                }
            }
            throw new BadImageFormatException($"Expected an IL-only managed image at '{path}'.");
        }

        private static bool HasReadyToRunHeader(PEReader pe, CorHeader cor)
        {
            const uint ReadyToRunSignature = 0x00525452;
            const int ReadyToRunHeaderSize = 16;
            var directory = cor.ManagedNativeHeaderDirectory;
            if ((cor.Flags & (CorFlags.ILLibrary | CorFlags.NativeEntryPoint)) != CorFlags.ILLibrary ||
                cor.EntryPointTokenOrRelativeVirtualAddress != 0 ||
                directory.RelativeVirtualAddress <= 0 || directory.Size < ReadyToRunHeaderSize)
            {
                return false;
            }
            var data = pe.GetSectionData(directory.RelativeVirtualAddress);
            return directory.Size <= data.Length && data.GetReader().ReadUInt32() == ReadyToRunSignature;
        }

        private ModuleDefinition ReadModuleImage(ReadOnlyMemory<byte> data, IAssemblyResolver resolver)
        {
            var stream = OpenImageStream(data);
            streams.Add(stream);
            return ModuleDefinition.ReadModule(stream, new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadingMode = ReadingMode.Deferred
            });
        }

        private void AddModuleImage(ModuleDefinition module, IlPackage source, ReadOnlyMemory<byte> data, string path)
        {
            images.Add(module, (data, path));
            int slash = path.LastIndexOf('/');
            int dot = path.LastIndexOf('.');
            string symbols = (dot > slash ? path[..dot] : path) + ".pdb";
            if (source.Paths.Contains(symbols)) AttachSymbols(module, source.ReadBytes(symbols));
        }

        internal static ModuleDefinition? FindModule(AssemblyDefinition assembly, string name) =>
            assembly.Modules.FirstOrDefault(module => module.Name == name);

        // Cecil 0.11.6 lazily opens File rows relative to the host file system. Its
        // reader for a standalone netmodule leaves the owning assembly unset. Bind both
        // sides before resolving types, using only images from this IlPackage.
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
        private static class CecilModuleFields
        {
            internal static readonly System.Reflection.FieldInfo Modules =
                PortableHostReflection.Field(typeof(AssemblyDefinition), "modules");
            internal static readonly System.Reflection.FieldInfo Owner =
                PortableHostReflection.Field(typeof(ModuleDefinition), "assembly");
        }

        private static void SetCecilModules(AssemblyDefinition assembly, Collection<ModuleDefinition> modules) =>
            CecilModuleFields.Modules.SetValue(assembly, modules);

        private static void SetCecilOwner(ModuleDefinition module, AssemblyDefinition assembly) =>
            CecilModuleFields.Owner.SetValue(module, assembly);
#else
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "modules")]
        private static extern ref Collection<ModuleDefinition> CecilModules(AssemblyDefinition assembly);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "assembly")]
        private static extern ref AssemblyDefinition CecilOwner(ModuleDefinition module);

        private static void SetCecilModules(AssemblyDefinition assembly, Collection<ModuleDefinition> modules) =>
            CecilModules(assembly) = modules;

        private static void SetCecilOwner(ModuleDefinition module, AssemblyDefinition assembly) =>
            CecilOwner(module) = assembly;
#endif

        private void ReadLinkedModules(PEReader manifest, MetadataReader metadata, AssemblyDefinition assembly, IlPackage package,
            string path, HashSet<string> linkedPaths, IAssemblyResolver? streamResolver)
        {
            if (metadata.AssemblyFiles.Count == 0) return;
            var modules = new Collection<ModuleDefinition> { assembly.MainModule };
            SetCecilModules(assembly, modules);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { assembly.MainModule.Name };
            int entryPoint = manifest.PEHeaders.CorHeader!.EntryPointTokenOrRelativeVirtualAddress;
            foreach (var handle in metadata.AssemblyFiles)
            {
                if (!metadata.GetAssemblyFile(handle).ContainsMetadata) continue;
                if (streamResolver != null)
                    throw new BadImageFormatException("Loading a linked assembly requires its modules in a mod package.");
                var file = GetManifestFile(metadata, handle, package, path);
                if (!names.Add(file.Name)) throw new BadImageFormatException($"Duplicate module '{file.Name}' in '{path}'.");
                var data = file.Read();
                using var pe = new PEReader(OpenImageStream(data));
                var child = ManagedMetadata(pe, file.Path);
                if (child.IsAssembly || child.AssemblyFiles.Count != 0 || child.GetString(child.GetModuleDefinition().Name) != file.Name)
                    throw new BadImageFormatException($"Unexpected module identity in '{file.Path}'.");

                var module = ReadModuleImage(data, this);
                SetCecilOwner(module, assembly);
                modules.Add(module);
                AddModuleImage(module, package, data, file.Path);
                PrepareGlobalReferences(module, child);
                linkedAssemblies.Add(assembly);
                linkedPaths.Add(file.Path);
                if (entryPoint == MetadataTokens.GetToken(handle))
                    assembly.EntryPoint = module.EntryPoint ?? throw new BadImageFormatException($"Missing entry point in '{file.Path}'.");
            }
        }
    }
}
