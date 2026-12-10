using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal sealed partial record RuntimeProfile
    {
        internal bool PackageFileSystem { get; init; }
        internal IlPackage? MountedResources { get; init; }
    }

    internal partial class ManagedVm
    {
        internal ManagedBcl.PackageFiles? Files { get; private set; }
    }

    internal static partial class ManagedBcl
    {
        internal static bool IsPackageFileApi(MethodReference method)
        {
            if (method.ExplicitThis || method.CallingConvention != MethodCallingConvention.Default ||
                method.HasGenericParameters || method is MethodSpecification || method.DeclaringType is TypeSpecification ||
                !(ScalarPlatformType(method.DeclaringType) || PackageAssemblies.Scope(method.DeclaringType) is { Name: "System.IO.FileSystem" } scope &&
                    PackageAssemblies.IsFramework(scope)) ||
                !ScalarPlatformType(method.ReturnType) || !method.Parameters.All(p => ScalarPlatformType(p.ParameterType)))
            {
                return false;
            }

            if (method.HasThis)
            {
                if (method.FullName == "System.Void System.IO.FileStream::.ctor(System.String,System.IO.FileMode,System.IO.FileAccess,System.IO.FileShare,System.Int32)")
                    return true;
                return method.DeclaringType.FullName is "System.IO.DirectoryInfo" or "System.IO.FileSystemInfo" &&
                method.Parameters.Count == 0 && (method.Name, method.ReturnType.FullName) is
                    ("get_Name" or "get_FullName", "System.String") or ("get_Exists", "System.Boolean");
            }

            return method.FullName is
                                        "System.String System.IO.Directory::GetCurrentDirectory()" or
                                        "System.Void System.IO.Directory::SetCurrentDirectory(System.String)" or
                                        "System.Boolean System.IO.Directory::Exists(System.String)" or
                                        "System.IO.DirectoryInfo System.IO.Directory::CreateDirectory(System.String)" or
                                        "System.String[] System.IO.Directory::GetFileSystemEntries(System.String,System.String)" or
                                        "System.String[] System.IO.Directory::GetFiles(System.String,System.String)" or
                                        "System.String[] System.IO.Directory::GetDirectories(System.String,System.String)" or
                                        "System.Char[] System.IO.Path::GetInvalidFileNameChars()" or
                                        "System.String System.IO.Path::GetTempPath()" or
                                        "System.String System.IO.Path::GetFullPath(System.String)" or
                                        "System.String System.IO.Path::GetFullPath(System.String,System.String)" or
                                        "System.String System.IO.Path::Combine(System.String,System.String)" or
                                        "System.String System.IO.Path::Combine(System.String,System.String,System.String)" or
                                        "System.String System.IO.Path::Combine(System.String,System.String,System.String,System.String)" or
                                        "System.String System.IO.Path::GetDirectoryName(System.String)" or
                                        "System.String System.IO.Path::GetFileName(System.String)" or
                                        "System.String System.IO.Path::GetFileNameWithoutExtension(System.String)" or
                                        "System.String System.IO.Path::GetExtension(System.String)" or
                                        "System.String System.IO.Path::GetPathRoot(System.String)" or
                                        "System.Boolean System.IO.Path::IsPathRooted(System.String)" or
                                        "System.IO.FileStream System.IO.File::OpenRead(System.String)" or
                                        "System.Byte[] System.IO.File::ReadAllBytes(System.String)" or
                                        "System.Void System.IO.File::WriteAllBytes(System.String,System.Byte[])" or
                                        "System.String System.IO.File::ReadAllText(System.String)" or
                                        "System.String System.IO.File::ReadAllText(System.String,System.Text.Encoding)" or
                                        "System.Void System.IO.File::WriteAllText(System.String,System.String)" or
                                        "System.Void System.IO.File::WriteAllText(System.String,System.String,System.Text.Encoding)" or
                                        "System.Boolean System.IO.File::Exists(System.String)" or
                                        "System.Void System.IO.File::Delete(System.String)";
        }

        private sealed record VirtualDirectory(TypeReference Type, string Path) : IFrameworkValue;

        internal sealed class PackageFiles
        {
            // Package resources already belong to the immutable IlPackage snapshot. Each VM owns its temp table.
            private const string PackageRoot = "/package";
            private const string TempRoot = "/tmp";
            private const int TempQuota = 4 * MaxCollectionLength;
            private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
            private readonly Dictionary<string, ReadOnlyMemory<byte>> resources = new(StringComparer.Ordinal);
            private readonly Dictionary<string, byte[]> temporary = new(StringComparer.Ordinal);
            private readonly HashSet<string> directories = new(StringComparer.Ordinal) { PackageRoot, TempRoot };
            private string current = PackageRoot;
            private int temporaryBytes;
            private int temporaryDirectories;

            internal PackageFiles(IlPackage package, IlPackage? mounted)
            {
                Mount(package, false);
                if (mounted != null)
                {
                    Mount(mounted, true);
                }

                if (resources.Keys.Any(directories.Contains))
                {
                    throw new InvalidDataException("A package resource cannot also be a directory.");
                }
            }

            private void Mount(IlPackage package, bool includeImages)
            {
                foreach (var path in package.Paths)
                {
                    if (!includeImages && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string name = PackageRoot + "/" + path;
                    resources.Add(name, package.ReadBytes(path));
                    for (int index = name.LastIndexOf('/'); index > PackageRoot.Length; index = name.LastIndexOf('/', index - 1))
                    {
                        directories.Add(name[..index]);
                    }
                }
            }

            internal (string Path, ReadOnlyMemory<byte> Image) ReadAssemblyFile(string? path)
            {
                ArgumentException.ThrowIfNullOrEmpty(path);
                if (!path.StartsWith('/')) throw new ArgumentException("A virtual assembly path must be absolute.", nameof(path));
                string file = FullPath(path, current);
                if (!path.EndsWith('/') && resources.TryGetValue(file, out var bytes)) return (file, bytes);
                if (temporary.ContainsKey(file)) throw new NotSupportedException("Assembly files must be mounted read-only by the game.");
                throw new FileNotFoundException("No such virtual assembly file.", file);
            }

            internal string CurrentPath => current;
            internal string ResolvePath(string path) => FullPath(path, current);
            internal bool IsVirtualDirectory(string path) => directories.Contains(path);

            internal bool TryReadFile(string path, out ReadOnlyMemory<byte> contents)
            {
                if (resources.TryGetValue(path, out contents)) return true;
                if (!temporary.TryGetValue(path, out var data)) return false;
                contents = data;
                return true;
            }

            internal IEnumerable<string> DirectoryChildren(string path)
            {
                string prefix = path + "/";
                return directories.Concat(resources.Keys).Concat(temporary.Keys)
                    .Where(entry => entry.StartsWith(prefix, StringComparison.Ordinal) && entry.IndexOf('/', prefix.Length) < 0)
                    .Order(StringComparer.Ordinal);
            }

            internal object? Invoke(ManagedVm vm, MethodReference method, object? target, object?[] args)
            {
                bool openStream = method.DeclaringType.Name == "FileStream" && method.Name == ".ctor";
                if (openStream)
                {
                    if ((FileMode)(int)args[1]! != FileMode.Open || (FileAccess)(int)args[2]! != FileAccess.Read)
                        throw new NotSupportedException("Package file streams support opening files for reading.");
                    var share = (FileShare)(int)args[3]!;
                    if ((share & ~(FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable)) != 0)
                        throw new ArgumentOutOfRangeException("share");
                    ArgumentOutOfRangeException.ThrowIfNegative((int)args[4]!, "bufferSize");
                }
                else if (method.HasThis)
                {
                    if (target is not VirtualDirectory directory)
                    {
                        throw new VmFaultException("Expected a virtual directory descriptor.");
                    }

                    return method.Name switch
                    {
                        "get_Name" => directory.Path[(directory.Path.LastIndexOf('/') + 1)..],
                        "get_FullName" => directory.Path,
                        "get_Exists" => directories.Contains(directory.Path),
                        _ => throw new MissingMethodException(method.FullName)
                    };
                }
                var path = args.Length == 0 ? null : (string?)args[0];
                switch (method.Name)
                {
                    case "GetCurrentDirectory": return current;
                    case "GetTempPath": return TempRoot + "/";
                    case "GetDirectoryName": return Path.GetDirectoryName(path)?.Replace('\\', '/');
                    case "GetFileName": return Path.GetFileName(path);
                    case "GetFileNameWithoutExtension": return Path.GetFileNameWithoutExtension(path);
                    case "GetExtension": return Path.GetExtension(path);
                    case "GetPathRoot": return Path.GetPathRoot(path);
                    case "IsPathRooted": return Path.IsPathRooted(path);
                    case "GetInvalidFileNameChars":
                        var invalid = new List<char> { '/', '\\', ':' };
                        for (char c = '\0'; c <= '\u009f'; c++)
                        {
                            if (char.IsControl(c))
                            {
                                invalid.Add(c);
                            }
                        }

                        return vm.TrackScalarArray((ArrayType)method.ReturnType, invalid.ToArray());
                    case "CreateDirectory":
                        var directoryPath = FullPath(path, current);
                        CreateDirectory(vm, directoryPath);
                        return new VirtualDirectory(method.ReturnType, directoryPath);
                    case "GetFileSystemEntries" or "GetFiles" or "GetDirectories":
                        return vm.TrackScalarArray((ArrayType)method.ReturnType, ListEntries(vm, path, (string?)args[1], method.Name));
                    case "Combine":
                        string combined = "";
                        foreach (string? part in args)
                        {
                            ArgumentNullException.ThrowIfNull(part);
                            if (part.Length != 0)
                            {
                                combined = part.StartsWith('/') || combined.Length == 0 ? part : combined.TrimEnd('/') + "/" + part;
                            }

                            CheckPathLength(combined);
                        }
                        return combined;
                    case "GetFullPath":
                        if (args.Length == 1)
                        {
                            return FullPath(path, current);
                        }

                        string? basis = (string?)args[1];
                        ArgumentNullException.ThrowIfNull(basis);
                        if (!basis.StartsWith('/'))
                        {
                            throw new ArgumentException("A virtual base path must be absolute.");
                        }

                        return FullPath(path, FullPath(basis, current));
                    case "SetCurrentDirectory":
                        var location = FullPath(path, current);
                        if (!directories.Contains(location))
                        {
                            throw new DirectoryNotFoundException(location);
                        }

                        current = location;
                        return null;
                    case "Exists":
                        try
                        {
                            string name = FullPath(path, current);
                            return method.DeclaringType.Name == "Directory" ? directories.Contains(name) :
                                !path!.EndsWith('/') && (resources.ContainsKey(name) || temporary.ContainsKey(name));
                        }
                        catch (Exception e) when (e is ArgumentException or UnauthorizedAccessException or PathTooLongException) { return false; }
                }

                string file = FullPath(path, current);
                if (directories.Contains(file) || path!.EndsWith('/'))
                {
                    throw new UnauthorizedAccessException(file);
                }

                if (openStream || method.Name is "OpenRead" or "ReadAllBytes" or "ReadAllText")
                {
                    if (!resources.TryGetValue(file, out var data))
                    {
                        if (!temporary.TryGetValue(file, out var bytes))
                        {
                            RequireParent(file);
                            throw new FileNotFoundException("No such virtual file.", file);
                        }
                        data = bytes;
                    }
                    CheckLength(data.Length);
                    vm.ChargeBlock(data.Length);
                    if (openStream || method.Name == "OpenRead")
                    {
                        return new MemoryBuffer(openStream ? method.DeclaringType : method.ReturnType, new MemoryStream(data.ToArray(), writable: false));
                    }
                    if (method.Name == "ReadAllBytes")
                    {
                        return vm.TrackScalarArray((ArrayType)method.ReturnType, data.ToArray());
                    }

                    var encoding = args.Length == 1 ? Encoding.UTF8 : (Encoding?)args[1] ?? throw new ArgumentNullException("encoding");
                    using var reader = new StreamReader(new MemoryStream(data.ToArray(), writable: false), encoding, detectEncodingFromByteOrderMarks: true);
                    return reader.ReadToEnd();
                }
                if (!file.StartsWith(TempRoot + "/", StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException(file);
                }

                RequireParent(file);
                if (method.Name == "Delete")
                {
                    if (temporary.Remove(file, out var old))
                    {
                        temporaryBytes -= old.Length;
                    }

                    return null;
                }
                var previous = temporary.GetValueOrDefault(file);
                var input = method.Name == "WriteAllBytes" ? (byte[]?)args[1] ?? throw new ArgumentNullException("bytes") : null;
                string text = input == null ? (string?)args[1] ?? "" : "";
                var codec = args.Length == 3 ? (Encoding?)args[2] ?? throw new ArgumentNullException("encoding") : Utf8;
                int length = input?.Length ?? checked(codec.Preamble.Length + codec.GetByteCount(text));
                CheckLength(length);
                int size = temporaryBytes - (previous?.Length ?? 0) + length;
                if (size > TempQuota || previous == null && temporary.Count >= 1024)
                {
                    throw new VmLimitException("Virtual temporary file quota exceeded.");
                }

                vm.ChargeBlock(length);
                byte[] contents = new byte[length];
                if (input != null)
                {
                    input.CopyTo(contents, 0);
                }
                else
                {
                    codec.Preamble.CopyTo(contents);
                    codec.GetBytes(text, contents.AsSpan(codec.Preamble.Length));
                }
                temporary[file] = contents;
                temporaryBytes = size;
                return null;
            }

            private string[] ListEntries(ManagedVm vm, string? path, string? pattern, string operation)
            {
                ArgumentNullException.ThrowIfNull(path);
                ArgumentNullException.ThrowIfNull(pattern, "searchPattern");
                CheckPathLength(pattern);
                int separator = pattern.LastIndexOf('/');
                if (separator >= 0)
                {
                    string parent = pattern[..separator];
                    path = pattern.StartsWith('/') ? "/" + parent.TrimStart('/') : path.TrimEnd('/') + "/" + parent;
                    pattern = pattern[(separator + 1)..];
                }

                string directory = FullPath(path, current);
                if (!directories.Contains(directory)) throw new DirectoryNotFoundException(directory);

                var entries = new List<string>();
                string prefix = directory.TrimEnd('/') + "/";
                if (operation != "GetFiles") AddEntries(directories);
                if (operation != "GetDirectories")
                {
                    AddEntries(resources.Keys);
                    AddEntries(temporary.Keys);
                }

                entries.Sort(StringComparer.Ordinal);
                return entries.ToArray();

                void AddEntries(IEnumerable<string> candidates)
                {
                    foreach (string candidate in candidates)
                    {
                        vm.Tick();
                        if (!candidate.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var name = candidate.AsSpan(prefix.Length);
                        if (name.Length != 0 && !name.Contains('/') &&
                            System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: false))
                        {
                            CheckLength(entries.Count + 1);
                            entries.Add(path.TrimEnd('/') + "/" + name.ToString());
                        }
                    }
                }
            }

            private void CreateDirectory(ManagedVm vm, string path)
            {
                if (directories.Contains(path))
                {
                    return;
                }

                if (!path.StartsWith(TempRoot + "/", StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException(path);
                }

                var missing = new List<string>();
                for (string candidate = path; !directories.Contains(candidate); candidate = candidate[..candidate.LastIndexOf('/')])
                {
                    vm.Tick();
                    if (temporary.ContainsKey(candidate))
                    {
                        throw new IOException("A virtual file occupies the directory path.");
                    }

                    if (temporaryDirectories + missing.Count >= 1024)
                    {
                        throw new VmLimitException("Virtual temporary directory quota exceeded.");
                    }

                    missing.Add(candidate);
                }
                directories.UnionWith(missing);
                temporaryDirectories += missing.Count;
            }

            private void RequireParent(string file)
            {
                var parent = file[..file.LastIndexOf('/')];
                if (!directories.Contains(parent))
                {
                    throw new DirectoryNotFoundException(parent);
                }
            }

            private static void CheckPathLength(string path)
            {
                if (path.Length > 4096)
                {
                    throw new PathTooLongException("Virtual paths are limited to 4096 characters.");
                }
            }

            private static string FullPath(string? path, string basis)
            {
                ArgumentException.ThrowIfNullOrEmpty(path);
                CheckPathLength(path);
                if (path.Contains(':') || path.Contains('\\') || path.Any(char.IsControl) || path.StartsWith("//", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Invalid virtual file path.", nameof(path));
                }

                var segments = new List<string>();
                if (!path.StartsWith('/'))
                {
                    segments.AddRange(basis[1..].Split('/'));
                }

                foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part == ".")
                    {
                        continue;
                    }

                    if (part == "..")
                    {
                        if (segments.Count <= 1)
                        {
                            throw new UnauthorizedAccessException("The path escapes its virtual mount.");
                        }

                        segments.RemoveAt(segments.Count - 1);
                    }
                    else
                    {
                        segments.Add(part);
                    }
                }
                if (segments.Count == 0 || segments[0] is not ("package" or "tmp"))
                {
                    throw new UnauthorizedAccessException("Unknown virtual mount.");
                }

                string result = "/" + string.Join('/', segments);
                CheckPathLength(result);
                return result;
            }
        }
    }
}
