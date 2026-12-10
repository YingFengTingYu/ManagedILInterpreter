using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Resources;
using System.Security.Cryptography;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;
using AssemblyNameReference = Mono.Cecil.AssemblyNameReference;

namespace ManagedILInterpreter
{
    internal sealed partial class PackageAssemblies
    {
        internal sealed record ResourceInfo(ResourceLocation Location, string? FileName, AssemblyDefinition? Assembly);
        internal sealed record ManifestFile(IlPackage Package, string Path, string Name, bool ContainsMetadata,
            AssemblyHashAlgorithm Algorithm, byte[] Hash)
        {
            public ReadOnlyMemory<byte> Read()
            {
                var data = Package.ReadBytes(Path);
                if (Hash.Length == 0)
                {
                    return data;
                }

                byte[] actual = Algorithm switch
                {
                    AssemblyHashAlgorithm.None or AssemblyHashAlgorithm.Sha1 => SHA1.HashData(data.Span),
                    AssemblyHashAlgorithm.MD5 => MD5.HashData(data.Span),
                    AssemblyHashAlgorithm.Sha256 => SHA256.HashData(data.Span),
                    AssemblyHashAlgorithm.Sha384 => SHA384.HashData(data.Span),
                    AssemblyHashAlgorithm.Sha512 => SHA512.HashData(data.Span),
                    _ => throw new BadImageFormatException($"Unknown manifest hash algorithm for '{Name}'.")
                };
                if (!actual.AsSpan().SequenceEqual(Hash))
                {
                    throw new FileLoadException($"Manifest hash mismatch for '{Name}'.");
                }

                return data;
            }
        }

        internal sealed class ResourceModule(AssemblyDefinition assembly, ManifestFile file)
        {
            internal AssemblyDefinition Assembly { get; } = assembly;
            internal string Name => file.Name;
            internal string Path => file.Path;
            internal bool IsLoaded { get; private set; }

            internal ReadOnlyMemory<byte> Read()
            {
                var data = file.Read();
                IsLoaded = true;
                return data;
            }

            internal void Load()
            {
                if (!IsLoaded) Read();
            }
        }

        internal readonly record struct AssemblyModule(Mono.Cecil.ModuleDefinition? Code, ResourceModule? Resource);
        private sealed record Resource(ReadOnlyMemory<byte>? Embedded, ManifestFile? File, AssemblyNameReference? ForwardedTo,
            ResourceModule? Module = null);
        private readonly Dictionary<(AssemblyDefinition Assembly, string Name), Resource> resources = [];
        private readonly Dictionary<AssemblyDefinition, IReadOnlyList<AssemblyModule>> mixedAssemblyModules = [];
        private readonly Dictionary<(IlPackage Package, string Path), AssemblyDefinition> resourceSatellites = [];
        private readonly Dictionary<AssemblyDefinition, IlPackage> resourcePackages = [];

        internal IReadOnlyList<AssemblyModule>? MixedAssemblyModules(AssemblyDefinition assembly) =>
            ScopeFor(assembly.MainModule).mixedAssemblyModules.GetValueOrDefault(assembly);

        private static ManifestFile GetManifestFile(MetadataReader reader, AssemblyFileHandle handle, IlPackage package,
            string assemblyPath)
        {
            var file = reader.GetAssemblyFile(handle);
            string name = reader.GetString(file.Name);
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
                name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl))
            {
                throw new BadImageFormatException($"Invalid manifest file name '{name}'.");
            }

            string path = assemblyPath[..(assemblyPath.LastIndexOf('/') + 1)] + name;
            return new(package, path, name, file.ContainsMetadata, reader.GetAssemblyDefinition().HashAlgorithm,
                reader.GetBlobBytes(file.HashValue));
        }

        private static ReadOnlyMemory<byte> ReadEmbeddedResource(PEReader pe, ReadOnlyMemory<byte> image, long offset, string name)
        {
            var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
            if (directory.Size < 4 || !pe.PEHeaders.TryGetDirectoryOffset(directory, out int start) ||
                (uint)start > image.Length || directory.Size > image.Length - start || offset < 0 || offset > directory.Size - 4)
            {
                throw new BadImageFormatException($"Invalid embedded resource offset for '{name}'.");
            }

            var bytes = image.Slice(start + (int)offset, directory.Size - (int)offset);
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Span);
            if ((uint)length > bytes.Length - 4)
            {
                throw new BadImageFormatException($"Invalid embedded resource size for '{name}'.");
            }

            return bytes.Slice(4, length);
        }

        private void ReadResources(PEReader pe, MetadataReader reader, AssemblyDefinition owner, IlPackage package,
            string path, ReadOnlyMemory<byte> image)
        {
            resourcePackages.Add(owner, package);
            var resourceModules = ReadResourceModules(reader, owner, package, path);
            foreach (var handle in reader.ManifestResources)
            {
                var row = reader.GetManifestResource(handle);
                var name = reader.GetString(row.Name);
                Resource resource;
                if (row.Implementation.IsNil)
                {
                    resource = new(ReadEmbeddedResource(pe, image, row.Offset, name), null, null);
                }
                else if (row.Implementation.Kind == HandleKind.AssemblyFile)
                {
                    var file = GetManifestFile(reader, (AssemblyFileHandle)row.Implementation, package, path);
                    if (file.ContainsMetadata)
                    {
                        var module = owner.Modules.FirstOrDefault(module => module != owner.MainModule && images[module].Path == file.Path)
                            ?? throw new BadImageFormatException($"Missing resource module '{file.Name}' for '{name}'.");
                        var embedded = ReadImage(module, modulePe => ReadEmbeddedResource(modulePe, images[module].Data, row.Offset, name));
                        resource = new(embedded, file, null);
                    }
                    else
                    {
                        resource = new(null, file, null, resourceModules?.GetValueOrDefault((AssemblyFileHandle)row.Implementation));
                    }
                }
                else if (row.Implementation.Kind == HandleKind.AssemblyReference)
                {
                    int index = MetadataTokens.GetRowNumber((AssemblyReferenceHandle)row.Implementation) - 1;
                    resource = new(null, null, owner.MainModule.AssemblyReferences[index]);
                }
                else
                {
                    throw new BadImageFormatException($"Invalid manifest resource target for '{name}'.");
                }

                if (!resources.TryAdd((owner, name), resource))
                {
                    throw new BadImageFormatException($"Duplicate manifest resource '{name}'.");
                }
            }
        }

        private static bool IsResourceSatellite(MetadataReader reader, string path)
        {
            const string suffix = ".resources.dll";
            int slash = path.LastIndexOf('/');
            if (slash < 0 || !path.EndsWith(suffix, StringComparison.Ordinal) || reader.AssemblyFiles.Count != 0 ||
                reader.ExportedTypes.Count != 0 || reader.TypeDefinitions.Count != 1)
            {
                return false;
            }

            var definition = reader.GetAssemblyDefinition();
            string name = reader.GetString(definition.Name);
            string culture = reader.GetString(definition.Culture);
            int cultureStart = path.LastIndexOf('/', slash - 1) + 1;
            var module = reader.GetTypeDefinition(reader.TypeDefinitions.Single());
            return culture.Length != 0 && path.AsSpan(cultureStart, slash - cultureStart).SequenceEqual(culture) &&
                path[(slash + 1)..] == name + ".dll" && reader.GetString(module.Name) == "<Module>" &&
                module.GetFields().Count == 0 && module.GetMethods().Count == 0;
        }

        private AssemblyDefinition? FindResourceSatellite(string name, Func<AssemblyDefinition, bool> matches, AssemblyDefinition? requester)
        {
            if (!name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase)) return null;
            IlPackage? preferred = requester == null ? null : resourcePackages.GetValueOrDefault(requester);
            AssemblyDefinition? global = null;
            AssemblyDefinition? local = null;
            bool ambiguousGlobal = false;
            bool ambiguousLocal = false;
            foreach (var (key, candidate) in resourceSatellites)
            {
                if (!string.Equals(candidate.Name.Name, name, StringComparison.OrdinalIgnoreCase) || !matches(candidate)) continue;
                ambiguousGlobal |= global != null;
                global = candidate;
                if (ReferenceEquals(key.Package, preferred))
                {
                    ambiguousLocal |= local != null;
                    local = candidate;
                }
            }
            return local != null ? (ambiguousLocal ? null : local) : ambiguousGlobal ? null : global;
        }

        private Dictionary<AssemblyFileHandle, ResourceModule>? ReadResourceModules(MetadataReader reader, AssemblyDefinition owner,
            IlPackage package, string path)
        {
            if (owner.Modules.Count < 2 || !reader.AssemblyFiles.Any(handle => !reader.GetAssemblyFile(handle).ContainsMetadata))
            {
                return null;
            }

            var modules = new List<AssemblyModule> { new(owner.MainModule, null) };
            var resourceModules = new Dictionary<AssemblyFileHandle, ResourceModule>();
            int codeIndex = 1;
            foreach (var handle in reader.AssemblyFiles)
            {
                if (reader.GetAssemblyFile(handle).ContainsMetadata)
                {
                    modules.Add(new(owner.Modules[codeIndex++], null));
                }
                else
                {
                    var resource = new ResourceModule(owner, GetManifestFile(reader, handle, package, path));
                    modules.Add(new(null, resource));
                    resourceModules.Add(handle, resource);
                }
            }
            mixedAssemblyModules.Add(owner, modules);
            return resourceModules;
        }

        private (AssemblyDefinition Owner, Resource Value)? FindResource(AssemblyDefinition owner, string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            var seen = new HashSet<AssemblyDefinition>();
            while (ScopeFor(owner.MainModule).resources.TryGetValue((owner, name), out var resource))
            {
                if (resource.ForwardedTo == null)
                {
                    return (owner, resource);
                }

                if (!seen.Add(owner))
                {
                    throw new FileLoadException($"Cyclic manifest resource '{name}'.");
                }

                owner = Resolve(resource.ForwardedTo, owner);
            }
            return null;
        }

        internal ResourceInfo? GetResourceInfo(AssemblyDefinition owner, string name)
        {
            if (FindResource(owner, name) is not { } found)
            {
                return null;
            }

            var location = found.Value.Embedded.HasValue ? ResourceLocation.Embedded : 0;
            if (found.Value.File == null)
            {
                location |= ResourceLocation.ContainedInManifestFile;
            }
            bool forwarded = found.Owner != owner;
            if (forwarded)
            {
                location |= ResourceLocation.ContainedInAnotherAssembly;
            }

            return new(location, found.Value.File?.Name, forwarded ? found.Owner : null);
        }

        internal MemoryStream? OpenResource(AssemblyDefinition owner, string name)
        {
            if (FindResource(owner, name) is not { } found)
            {
                return null;
            }

            var data = found.Value.Embedded ?? found.Value.Module?.Read() ?? found.Value.File!.Read();
            return OpenImageStream(data);
        }

        internal AssemblyDefinition? SatelliteAssembly(AssemblyDefinition owner, string culture, Version version)
        {
            var scope = ScopeFor(owner.MainModule);
            if (!scope.resourcePackages.TryGetValue(owner, out var package)) return null;
            var ownerPath = scope.images[owner.MainModule].Path;
            var name = owner.Name.Name + ".resources";
            string path = ownerPath[..(ownerPath.LastIndexOf('/') + 1)] + culture + "/" + name + ".dll";
            return scope.resourceSatellites.TryGetValue((package, path), out var satellite) &&
                satellite.Name.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(satellite.Name.Culture, culture, StringComparison.OrdinalIgnoreCase) &&
                satellite.Name.Version == version && satellite.Name.PublicKey.AsSpan().SequenceEqual(owner.Name.PublicKey)
                ? satellite : null;
        }

        internal MemoryStream? OpenResourceSet(AssemblyDefinition owner, string name, string culture, Version satelliteVersion,
            out bool satelliteFound)
        {
            satelliteFound = false;
            var scope = ScopeFor(owner.MainModule);
            if (culture.Length != 0)
            {
                // Look only beside the owning manifest, in its own package.
                if (SatelliteAssembly(owner, culture, satelliteVersion) is not { } satellite) return null;
                satelliteFound = true;
                owner = satellite;
            }

            string? actualName = FindResourceSetName(scope.resources.Keys.Where(key => key.Assembly == owner).Select(key => key.Name),
                name, scope.resources.ContainsKey((owner, name)));
            return actualName == null ? null : OpenResource(owner, actualName);
        }

        private static string? FindResourceSetName(IEnumerable<string> names, string name, bool exact)
        {
            if (exact) return name;

            string? matched = null;
            foreach (string candidate in names)
            {
                if (!string.Equals(candidate, name, StringComparison.InvariantCultureIgnoreCase)) continue;
                if (matched != null) throw new MissingManifestResourceException($"Multiple manifest resources match '{name}'.");
                matched = candidate;
            }
            return matched;
        }
    }
}
