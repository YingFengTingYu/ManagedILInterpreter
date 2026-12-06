using System.IO.Compression;
using System.Reflection.Metadata.Ecma335;
using Mono.Cecil;
using Metadata = System.Reflection.Metadata;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static readonly Lazy<FrameworkCatalog> Catalog = new(FrameworkCatalog.Read);
        private static readonly Lazy<HashSet<string>> RepeatedTypeNames = new(() =>
        {
            using var reader = FrameworkCatalog.OpenReader();
            return new HashSet<string>(ReadDuplicateNames(reader), StringComparer.Ordinal);
        });

        // Most framework signatures need only a name across facade and CoreLib references.
        // For names declared in several assemblies (e.g. System.SR), preserve the defining assembly.
        internal static string FrameworkScopeKey(TypeReference type, AssemblyNameReference scope)
        {
            if (type.FullName == BigIntegerName)
            {
                return IsBigIntegerType(type) ? "#framework/" + BigIntegerAssembly : scope.FullName;
            }
            if (!RepeatedTypeNames.Value.Contains(type.FullName)) return "#framework";
            return "#framework/" + (type is TypeDefinition ? scope.Name :
                Catalog.Value.FindExported(scope.Name, type.FullName)?.Module.Assembly.Name.Name ?? scope.Name);
        }

        private static IEnumerable<string> ReadDuplicateNames(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++) yield return reader.ReadString();
        }

        internal static TypeDefinition? FrameworkInterfaceDefinition(TypeReference type) =>
            FrameworkTypeDefinition(type) is { IsInterface: true } declaration ? declaration : null;

        internal static TypeDefinition? FrameworkTypeDefinition(TypeReference type)
        {
            if (type is GenericInstanceType instance)
            {
                type = instance.ElementType;
            }
            if (type is TypeSpecification or GenericParameter)
            {
                return null;
            }
            if (type.FullName == BigIntegerName)
            {
                return BigIntegerDefinition(type);
            }
            var scope = PackageAssemblies.Scope(type);
            return PackageAssemblies.IsFramework(scope) ? Catalog.Value.Find(scope.Name, type.FullName) : null;
        }

        internal static bool IsFrameworkMetadata(TypeDefinition definition) =>
            IsFrameworkModule(definition.Module);

        private static bool IsFrameworkModule(ModuleDefinition module) => Catalog.IsValueCreated && Catalog.Value.HasModule(module);

        internal static int FrameworkMetadataToken(IMetadataTokenProvider metadata)
        {
            int token = metadata.MetadataToken.ToInt32();
            if (!Catalog.IsValueCreated)
            {
                return token;
            }
            if (metadata.MetadataToken.RID == 0)
            {
                return metadata switch
                {
                    ParameterDefinition { Method: MethodDefinition method } parameter => Catalog.Value.OriginalParameterToken(method, parameter.Index, token),
                    MethodReturnType { Method: MethodDefinition method } => Catalog.Value.OriginalParameterToken(method, -1, token),
                    _ => token
                };
            }
            var module = metadata switch
            {
                TypeReference type => type.Module,
                MethodReference method => method.Module,
                ParameterDefinition { Method: MethodReference method } => method.Module,
                MethodReturnType { Method: MethodReference method } => method.Module,
                IMemberDefinition member => member.DeclaringType?.Module,
                _ => null
            };
            return module == null ? token : Catalog.Value.OriginalToken(module, token);
        }

        // These are metadata declarations for dispatch and reflection. A declaration with an IL flag
        // can be a default interface implementation, but every catalog method has a zero RVA.
        private sealed partial class FrameworkCatalog : IAssemblyResolver
        {
            private sealed record ModuleTokens(byte[] UserStringHeap, int[] RowCounts, Dictionary<int, int> Original,
                Dictionary<int, int> Compact, Lazy<FrameworkReferences> References);
            private readonly Dictionary<string, AssemblyDefinition> assemblies = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<ModuleDefinition, Dictionary<string, string>> forwarders = [];
            private readonly Dictionary<ModuleDefinition, ModuleTokens> tokens = [];
            private readonly Dictionary<(ModuleDefinition Module, int Method, int Position), int> omittedParameters = [];

            internal static BinaryReader OpenReader()
            {
                var resource = typeof(ManagedBcl).Assembly.GetManifestResourceStream("ManagedILInterpreter.FrameworkCatalog")
                    ?? throw new InvalidOperationException("Missing framework slot metadata.");
                return new BinaryReader(new DeflateStream(resource, CompressionMode.Decompress));
            }

            internal static FrameworkCatalog Read()
            {
                var catalog = new FrameworkCatalog();
                using var reader = OpenReader();
                foreach (var _ in ReadDuplicateNames(reader)) { }
                int count = reader.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    var stream = new MemoryStream(reader.ReadBytes(reader.ReadInt32()), writable: false);
                    var assembly = AssemblyDefinition.ReadAssembly(stream, new ReaderParameters
                    {
                        AssemblyResolver = catalog,
                        ReadingMode = ReadingMode.Deferred
                    });
                    catalog.assemblies.Add(assembly.Name.Name, assembly);
                    catalog.forwarders.Add(assembly.MainModule, assembly.MainModule.ExportedTypes.ToDictionary(
                        type => type.FullName, type => type.Scope.Name, StringComparer.Ordinal));
                    int userStringSize = reader.ReadInt32();
                    var rowCounts = new int[(int)TableIndex.GenericParamConstraint + 1];
                    for (int table = 0; table < rowCounts.Length; table++)
                    {
                        rowCounts[table] = reader.ReadInt32();
                    }
                    int tokenCount = reader.ReadInt32();
                    var originalTokens = new Dictionary<int, int>(tokenCount);
                    var compactTokens = new Dictionary<int, int>(tokenCount);
                    for (int j = 0; j < tokenCount; j++)
                    {
                        int compact = reader.ReadInt32();
                        int original = reader.ReadInt32();
                        originalTokens.Add(compact, original);
                        compactTokens.Add(original, compact);
                    }
                    int omittedCount = reader.ReadInt32();
                    for (int j = 0; j < omittedCount; j++)
                    {
                        catalog.omittedParameters.Add((assembly.MainModule, reader.ReadInt32(), reader.ReadInt32()), reader.ReadInt32());
                    }
                    catalog.ReadForwarding(reader, assembly.MainModule);
                    var referenceImage = reader.ReadBytes(reader.ReadInt32());
                    var userStringHeap = reader.ReadBytes(userStringSize);
                    catalog.tokens.Add(assembly.MainModule, new(userStringHeap, rowCounts, originalTokens, compactTokens,
                        new Lazy<FrameworkReferences>(() => new(catalog, assembly.MainModule, referenceImage))));
                }
                var core = catalog.assemblies["System.Private.CoreLib"].MainModule;
                catalog.ExactTypeFilter = (MethodDefinition)catalog.LookupOriginalToken(core, reader.ReadInt32())!;
                catalog.IgnoreCaseTypeFilter = (MethodDefinition)catalog.LookupOriginalToken(core, reader.ReadInt32())!;
                return catalog;
            }

            internal MethodDefinition ExactTypeFilter { get; private set; } = null!;
            internal MethodDefinition IgnoreCaseTypeFilter { get; private set; } = null!;

            internal TypeDefinition? Find(string assembly, string name)
            {
                if (FindExported(assembly, name) is { } definition)
                {
                    return definition;
                }

                // VM-created platform descriptors use the guest core library as their scope.
                if (assembly is not ("System.Private.CoreLib" or "System.Runtime" or "mscorlib" or "netstandard"))
                {
                    return null;
                }
                TypeDefinition? match = null;
                foreach (var candidate in assemblies.Values)
                {
                    if (candidate.MainModule.GetType(name) is not { } found || !(found.IsPublic || found.IsNestedPublic))
                    {
                        continue;
                    }
                    if (match != null)
                    {
                        return null;
                    }
                    match = found;
                }
                return match;
            }

            internal TypeDefinition? FindExported(string assembly, string name)
            {
                // Each TypeRef's assembly and the runtime's forwarders identify the actual TypeDef.
                for (int hops = 0; hops < assemblies.Count && assemblies.TryGetValue(assembly, out var image); hops++)
                {
                    if (image.MainModule.GetType(name) is { } definition)
                    {
                        return definition;
                    }
                    if (!forwarders[image.MainModule].TryGetValue(name, out var destination))
                    {
                        break;
                    }
                    assembly = destination;
                }
                return null;
            }

            internal bool HasModule(ModuleDefinition module) => tokens.ContainsKey(module);

            internal int OriginalToken(ModuleDefinition module, int token) =>
                tokens.TryGetValue(module, out var map) ? map.Original.GetValueOrDefault(token, token) : token;

            internal bool IsOriginalToken(ModuleDefinition module, int token)
            {
                var map = tokens[module];
                int row = token & 0xFFFFFF;
                uint table = (uint)token >> 24;
                return row != 0 && (table == 0x70 ? TryUserString(map.UserStringHeap, row, out _) :
                    table < map.RowCounts.Length && row <= map.RowCounts[table]);
            }

            internal byte[] OriginalSignature(ModuleDefinition module, int token) =>
                SignatureBlob(tokens[module].References.Value.Reader, token);

            internal unsafe string OriginalUserString(ModuleDefinition module, int token)
            {
                if (!TryUserString(tokens[module].UserStringHeap, token & 0xFFFFFF, out var payload))
                {
                    throw new ArgumentOutOfRangeException("metadataToken", $"Token 0x{token:X8} is outside '{module.Name}'.");
                }
                if (payload.IsEmpty)
                {
                    throw new ArgumentException($"Token 0x{token:X8} cannot be resolved to a user string.");
                }

                fixed (byte* start = payload)
                {
                    // The low bit allows a trailing flag byte. Preserve the original UTF-16 code units.
                    var reader = new Metadata.BlobReader(start, payload.Length);
                    return reader.ReadUTF16(payload.Length & ~1);
                }
            }

            private static unsafe bool TryUserString(byte[] heap, int offset, out ReadOnlySpan<byte> payload)
            {
                payload = default;
                if (offset == 0 || offset >= heap.Length)
                {
                    return false;
                }
                var entry = heap.AsSpan(offset);
                fixed (byte* start = entry)
                {
                    var reader = new Metadata.BlobReader(start, entry.Length);
                    if (!reader.TryReadCompressedInteger(out int size) || size > reader.RemainingBytes)
                    {
                        return false;
                    }
                    payload = entry.Slice(reader.Offset, size);
                    return true;
                }
            }

            internal IMetadataTokenProvider? LookupOriginalToken(ModuleDefinition module, int token)
            {
                var map = tokens[module];
                if (map.Compact.TryGetValue(token, out int compact))
                {
                    return module.LookupToken(compact);
                }
                return ((uint)token >> 24) is 0x01 or 0x0a or 0x1b or 0x2b
                    ? map.References.Value.Lookup(token) : null;
            }

            internal int OriginalParameterToken(MethodDefinition method, int position, int token) =>
                omittedParameters.GetValueOrDefault((method.Module, method.MetadataToken.ToInt32(), position), token);

            public AssemblyDefinition Resolve(AssemblyNameReference name) =>
                assemblies.TryGetValue(name.Name, out var assembly) ? assembly : throw new AssemblyResolutionException(name);

            public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters) => Resolve(name);

            public void Dispose() { }
        }
    }
}
