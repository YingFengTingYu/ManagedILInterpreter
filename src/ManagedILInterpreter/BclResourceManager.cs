using System.Globalization;
using System.Reflection.Metadata;
using System.Resources;
using System.Text;
using Mono.Cecil;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;
using CustomAttribute = Mono.Cecil.CustomAttribute;
using TypeReference = Mono.Cecil.TypeReference;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ResourceManagerType = "System.Resources.ResourceManager";

        private sealed class GuestResourceManager(TypeReference type, string baseName,
            AssemblyDefinition? assembly, string neutralCulture, bool neutralSatellite, Version? satelliteVersion) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
            internal string BaseName { get; } = baseName;
            internal bool IgnoreCase { get; set; }
            private readonly Dictionary<string, TextResourceSet> sets = new(StringComparer.Ordinal);

            internal string? GetString(ManagedVm vm, string name, CultureInfo culture)
            {
                for (var candidate = culture; candidate.Name.Length != 0 && candidate.Name != neutralCulture; candidate = candidate.Parent)
                {
                    var value = FindSet(vm, candidate.Name, out _)?.GetString(vm, name, IgnoreCase);
                    if (value != null) return value;
                }

                bool satelliteFound = false;
                var fallback = neutralSatellite && neutralCulture.Length == 0 ? null :
                    FindSet(vm, neutralSatellite ? neutralCulture : "", out satelliteFound);
                if (fallback == null)
                {
                    if (neutralSatellite && !satelliteFound)
                    {
                        string cultureName = neutralCulture.Length == 0 ? "<invariant>" : neutralCulture;
                        throw new MissingSatelliteAssemblyException($"The default resource satellite for '{cultureName}' is missing.", cultureName);
                    }
                    throw new MissingManifestResourceException($"Could not find the default resources for '{BaseName}'.");
                }
                return fallback.GetString(vm, name, IgnoreCase);
            }

            private TextResourceSet? FindSet(ManagedVm vm, string culture, out bool satelliteFound)
            {
                vm.Tick();
                satelliteFound = false;
                if (sets.TryGetValue(culture, out var found)) return found;
                if (assembly == null) return null;

                string resourceName = culture.Length == 0 ? BaseName + ".resources" : BaseName + "." + culture + ".resources";
                var stream = vm.Assemblies.OpenResourceSet(assembly, resourceName, culture, satelliteVersion!, out satelliteFound);
                if (stream == null) return null;

                try
                {
                    var set = TextResourceSet.Read(vm, stream);
                    sets.Add(culture, set);
                    return set;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }

            internal void ReleaseAllResources()
            {
                foreach (var set in sets.Values) set.Dispose();
                sets.Clear();
            }
        }

        private static bool TryResourceManager(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (!method.HasThis || method.ExplicitThis || method.HasGenericParameters || method.CallingConvention != MethodCallingConvention.Default ||
                !CapabilityType(method.DeclaringType, ResourceManagerType, ResourceManagerType) || !ScalarPlatformType(method.ReturnType) ||
                !method.Parameters.All(p => CapabilityType(p.ParameterType, p.ParameterType.FullName, p.ParameterType.Namespace)))
            {
                return false;
            }

            if (construct)
            {
                string baseName;
                AssemblyDefinition? assembly;
                switch (method.FullName)
                {
                    case "System.Void System.Resources.ResourceManager::.ctor(System.String,System.Reflection.Assembly)":
                    case "System.Void System.Resources.ResourceManager::.ctor(System.String,System.Reflection.Assembly,System.Type)":
                        baseName = (string?)args[0] ?? throw new ArgumentNullException("baseName");
                        PortableHostGuards.ThrowIfNull(args[1], "assembly");
                        if (args.Length == 3 && args[2] != null)
                            throw new NotSupportedException("Custom resource sets are unavailable for mod resources.");
                        assembly = (args[1] as GuestAssembly)?.Definition;
                        break;
                    case "System.Void System.Resources.ResourceManager::.ctor(System.Type)":
                        var source = ((BclType?)args[0])?.Metadata ?? throw new ArgumentNullException("resourceSource");
                        var declaration = source.GetElementType();
                        while (declaration.DeclaringType != null) declaration = declaration.DeclaringType;
                        baseName = declaration.Namespace.Length == 0 ? source.Name : declaration.Namespace + "." + source.Name;
                        assembly = vm.Assemblies.Find(source.GetElementType())?.Module.Assembly;
                        break;
                    default:
                        return false;
                }

                var (neutral, useSatellite) = ResourceNeutralCulture(vm, assembly);
                Version? satelliteVersion = assembly?.Name.Version;
                if (ResourceAssemblyAttribute(assembly, "System.Resources.SatelliteContractVersionAttribute") is { } contract &&
                    contract.ConstructorArguments is [{ Value: string version }])
                {
                    satelliteVersion = Version.TryParse(version, out var parsed) ? parsed :
                        throw new ArgumentException($"Invalid satellite contract version '{version}'.");
                }

                result = new GuestResourceManager(method.DeclaringType, baseName, assembly, neutral, useSatellite, satelliteVersion);
                return true;
            }

            if (target is not GuestResourceManager manager) return false;
            switch (method.FullName)
            {
                case "System.String System.Resources.ResourceManager::get_BaseName()": result = manager.BaseName; return true;
                case "System.Boolean System.Resources.ResourceManager::get_IgnoreCase()": result = manager.IgnoreCase; return true;
                case "System.Void System.Resources.ResourceManager::set_IgnoreCase(System.Boolean)": manager.IgnoreCase = (bool)args[0]!; return true;
                case "System.Void System.Resources.ResourceManager::ReleaseAllResources()": manager.ReleaseAllResources(); return true;
                case "System.String System.Resources.ResourceManager::GetString(System.String)":
                case "System.String System.Resources.ResourceManager::GetString(System.String,System.Globalization.CultureInfo)":
                    string name = (string?)args[0] ?? throw new ArgumentNullException("name");
                    var culture = args.Length == 2 ? (CultureInfo?)args[1] : null;
                    culture ??= vm.Profile.InvariantGlobalization ? CultureInfo.InvariantCulture : CultureInfo.CurrentUICulture;
                    result = manager.GetString(vm, name, culture);
                    return true;
                default:
                    return false;
            }
        }

        private static (string Name, bool Satellite) ResourceNeutralCulture(ManagedVm vm, AssemblyDefinition? assembly)
        {
            if (vm.Profile.InvariantGlobalization ||
                ResourceAssemblyAttribute(assembly, "System.Resources.NeutralResourcesLanguageAttribute") is not { } attribute)
                return ("", false);

            var (name, location) = ReadNeutralResourceAttribute(attribute);
            if (location is not (0 or 1)) throw new ArgumentException("Invalid neutral resource fallback location.");
            try
            {
                return (CultureInfo.GetCultureInfo(name).Name, location == 1);
            }
            catch (CultureNotFoundException error)
            {
                if (CultureInfo.GetCultures(CultureTypes.NeutralCultures).Length == 1) return ("", false);
                throw new ArgumentException($"Invalid neutral resources language '{name}'.", error);
            }
        }

        private static unsafe (string Culture, int Location) ReadNeutralResourceAttribute(CustomAttribute attribute)
        {
            // The known platform enum is Int32. Decode its metadata without resolving a framework DLL.
            var parameters = attribute.Constructor.Parameters;
            if (parameters.Count is < 1 or > 2 || !CapabilityType(parameters[0].ParameterType, "System.String") ||
                parameters.Count == 2 && !CapabilityType(parameters[1].ParameterType, "System.Resources.UltimateResourceFallbackLocation", ResourceManagerType))
                throw new BadImageFormatException("Invalid neutral resources language constructor.");

            var blob = attribute.GetBlob();
            fixed (byte* data = blob)
            {
                var reader = new BlobReader(data, blob.Length);
                if (reader.ReadUInt16() != 1 || reader.ReadSerializedString() is not { } culture)
                    throw new BadImageFormatException("Invalid neutral resources language attribute.");
                int location = parameters.Count == 2 ? reader.ReadInt32() : 0;
                if (reader.RemainingBytes != sizeof(ushort) || reader.ReadUInt16() != 0)
                    throw new BadImageFormatException("Invalid neutral resources language attribute.");
                return (culture, location);
            }
        }

        private static CustomAttribute? ResourceAssemblyAttribute(AssemblyDefinition? assembly, string name) =>
            assembly?.CustomAttributes.FirstOrDefault(a => CapabilityType(a.AttributeType, name, ResourceManagerType));

        private sealed class TextResourceSet(MemoryStream stream, Dictionary<string, int> positions) : IDisposable
        {
            private static readonly Encoding ResourceNameEncoding = new UnicodeEncoding(false, false, true);
            private static readonly Encoding ResourceTextEncoding = new UTF8Encoding(false, true);
            private Dictionary<string, int>? folded;

            internal static TextResourceSet Read(ManagedVm vm, MemoryStream stream)
            {
                using var reader = new BinaryReader(stream, ResourceTextEncoding, leaveOpen: true);
                try
                {
                    if (reader.ReadInt32() != ResourceManager.MagicNumber)
                        throw new ArgumentException("The resource stream has an invalid header.");

                    int headerVersion = reader.ReadInt32();
                    int headerSize = reader.ReadInt32();
                    long headerEnd = stream.Position + headerSize;
                    if (headerVersion < 1 || headerSize < 0 || headerEnd > stream.Length)
                        throw new BadImageFormatException("Invalid resource header.");
                    string readerType = ReadResourceText(reader, headerEnd, ResourceTextEncoding);
                    string setType = ReadResourceText(reader, headerEnd, ResourceTextEncoding);
                    if (!DefaultResourceType(readerType, "System.Resources.ResourceReader") ||
                        !DefaultResourceType(setType, "System.Resources.RuntimeResourceSet"))
                        throw new NotSupportedException("Custom resource readers and sets are unavailable for mod resources.");
                    stream.Position = headerEnd;

                    if (reader.ReadInt32() != 2)
                        throw new NotSupportedException("Mod resources require the version 2 binary format.");
                    int count = reader.ReadInt32();
                    int typeCount = reader.ReadInt32();
                    CheckLength(count);
                    CheckLength(typeCount);
                    for (int i = 0; i < typeCount; ++i)
                    {
                        vm.Tick();
                        int typeNameLength = ReadResourceLength(reader, stream.Length);
                        stream.Position += typeNameLength;
                    }

                    long offsets = ((stream.Position + 7) & ~7L) + count * 4L;
                    long namesStart = offsets + count * 4L + sizeof(int);
                    if (namesStart > stream.Length) throw new BadImageFormatException("Invalid resource table length.");
                    stream.Position = namesStart - sizeof(int);
                    int dataStart = reader.ReadInt32();
                    if (dataStart < namesStart || dataStart > stream.Length)
                        throw new BadImageFormatException("Invalid resource data section.");

                    var names = new Dictionary<string, int>(count, StringComparer.Ordinal);
                    for (int i = 0; i < count; ++i)
                    {
                        vm.Tick();
                        stream.Position = offsets + i * 4L;
                        int offset = reader.ReadInt32();
                        if (offset < 0 || offset >= dataStart - namesStart)
                            throw new BadImageFormatException("Invalid resource name offset.");
                        stream.Position = namesStart + offset;
                        string name = ReadResourceText(reader, dataStart - sizeof(int), ResourceNameEncoding);
                        int position = reader.ReadInt32();
                        if (position < 0 || position >= stream.Length - dataStart || !names.TryAdd(name, dataStart + position))
                            throw new BadImageFormatException("Invalid resource data offset or duplicate resource name.");
                    }

                    return new(stream, names);
                }
                catch (Exception error) when (error is EndOfStreamException or FormatException or DecoderFallbackException)
                {
                    throw new BadImageFormatException("Malformed mod resource set.", error);
                }
            }

            internal string? GetString(ManagedVm vm, string name, bool ignoreCase)
            {
                if (!positions.TryGetValue(name, out int offset))
                {
                    if (!ignoreCase) return null;
                    if (folded == null)
                    {
                        var index = new Dictionary<string, int>(positions.Count, StringComparer.OrdinalIgnoreCase);
                        foreach (var item in positions)
                        {
                            vm.Tick();
                            index.Add(item.Key, item.Value);
                        }
                        folded = index;
                    }

                    if (!folded.TryGetValue(name, out offset)) return null;
                }

                stream.Position = offset;
                using var reader = new BinaryReader(stream, ResourceTextEncoding, leaveOpen: true);
                try
                {
                    // Only the built-in string and null encodings may be materialized.
                    return PortableHostTextIO.Read7BitInt(reader) switch
                    {
                        0 => null,
                        1 => ReadResourceText(reader, reader.BaseStream.Length, ResourceTextEncoding),
                        _ => throw new InvalidOperationException($"Resource '{name}' is not a string.")
                    };
                }
                catch (Exception error) when (error is EndOfStreamException or FormatException or DecoderFallbackException)
                {
                    throw new BadImageFormatException($"Malformed mod resource '{name}'.", error);
                }
            }

            private static bool DefaultResourceType(string value, string type)
            {
                int separator = value.IndexOf(',');
                if (separator < 0) return value == type;
                if (!value.AsSpan(0, separator).SequenceEqual(type)) return false;
                var name = value.AsSpan(separator + 1);
                int next = name.IndexOf(',');
                if (next >= 0) name = name[..next];
                name = name.Trim();
                return name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("System.Resources.ResourceManager", StringComparison.OrdinalIgnoreCase);
            }

            private static int ReadResourceLength(BinaryReader reader, long end)
            {
                int length = PortableHostTextIO.Read7BitInt(reader);
                if (length < 0 || length > end - reader.BaseStream.Position)
                    throw new BadImageFormatException("Invalid resource string length.");
                return length;
            }

            private static string ReadResourceText(BinaryReader reader, long end, Encoding encoding)
            {
                int length = ReadResourceLength(reader, end);
                CheckLength(length);
                return encoding.GetString(reader.ReadBytes(length));
            }

            public void Dispose() => stream.Dispose();
        }
    }
}
