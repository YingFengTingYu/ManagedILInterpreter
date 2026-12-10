using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private uint threadErrorMode;
    private sealed class GuestFile(ReadOnlyMemory<byte> contents)
    {
        internal ReadOnlyMemory<byte> Contents { get; } = contents;
        internal long Position;
        internal bool Closed;
    }
    private sealed class GuestDirectory(ManagedBcl.PackageFiles files, string path)
    {
        internal ManagedBcl.PackageFiles Files { get; } = files;
        internal string Path { get; } = path;
        internal IEnumerator<string>? Entries;
        internal bool Closed;
    }

    private ManagedBcl.PackageFiles RequireFiles(MethodDefinition method) => Vm.Files ??
        throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "virtual package filesystem permission required");

    private static string WindowsPath(string path) => "R:" + path.Replace('/', '\\');

    private static string PackagePath(ManagedBcl.PackageFiles files, string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (path.StartsWith("R:", StringComparison.OrdinalIgnoreCase)) path = path[2..];
        return files.ResolvePath(path.Replace('\\', '/'));
    }

    private uint WritePath(string path, object? output, uint capacity)
    {
        int required = checked(path.Length + 1);
        if (capacity < required) return (uint)required;
        var bytes = new byte[checked(required * sizeof(char))];
        for (int i = 0; i < path.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * sizeof(char)), path[i]);
        Vm.AsPointer(output).Access(bytes, true);
        return (uint)path.Length;
    }

    private bool TryVirtualFiles(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.Int32 Interop/Kernel32::<SetThreadErrorMode>g____PInvoke|265_0(System.UInt32,System.UInt32*)":
                if (args[1] is VmReference oldMode) oldMode.Value = threadErrorMode;
                threadErrorMode = (uint)args[0]!;
                result = 1;
                return true;
            case "System.UInt32 Interop/Kernel32::<GetCurrentDirectory>g____PInvoke|168_0(System.UInt32,System.Char*)":
                result = WritePath(WindowsPath(RequireFiles(method).CurrentPath), args[1], (uint)args[0]!);
                return true;
            case "System.UInt32 Interop/Kernel32::<GetFullPathNameW>g____PInvoke|181_0(System.Char*,System.UInt32,System.Char*,System.IntPtr)":
                var mount = RequireFiles(method);
                if (!Equals(args[3], (nint)0)) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "file path part output");
                result = WritePath(WindowsPath(PackagePath(mount, ReadLocaleName(args[0]))), args[2], (uint)args[1]!);
                return true;
            case "System.Int32 Interop/Kernel32::<GetFileAttributesExPrivate>g____PInvoke|173_0(System.UInt16*,Interop/Kernel32/GET_FILEEX_INFO_LEVELS,Interop/Kernel32/WIN32_FILE_ATTRIBUTE_DATA*)":
                var metadataFiles = RequireFiles(method);
                string metadataPath = PackagePath(metadataFiles, ReadLocaleName(args[0]));
                bool directory = metadataFiles.IsVirtualDirectory(metadataPath);
                if (!metadataFiles.TryReadFile(metadataPath, out var fileContents) && !directory)
                {
                    lastSystemError = 2;
                    result = 0;
                    return true;
                }
                var attributeSlot = (VmReference)args[2]!;
                var attributes = (GuestObject)attributeSlot.Value!;
                var fields = ((TypeDefinition)attributes.Type).Fields;
                attributes.Fields[fields.Single(f => f.Name == "dwFileAttributes")] = directory ? 0x10 : 0x81;
                attributes.Fields[fields.Single(f => f.Name == "nFileSizeLow")] = (uint)fileContents.Length;
                attributeSlot.Value = attributes;
                lastSystemError = 0;
                result = 1;
                return true;
            case "System.IntPtr Interop/Kernel32::<CreateFilePrivate>g____PInvoke|72_0(System.UInt16*,System.Int32,System.IO.FileShare,Interop/Kernel32/SECURITY_ATTRIBUTES*,System.IO.FileMode,System.Int32,System.IntPtr)":
                var files = RequireFiles(method);
                if (unchecked((uint)(int)args[1]!) != 0x80000000u || Convert.ToInt32(((GuestEnum)args[4]!).Value) != 3 ||
                    !Equals(args[6], (nint)0))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "only read-only virtual file opens are implemented");
                string path = PackagePath(files, ReadLocaleName(args[0]));
                if (!files.TryReadFile(path, out var contents))
                {
                    lastSystemError = files.IsVirtualDirectory(path) ? 5 : 2;
                    result = (nint)(-1);
                    return true;
                }
                var opened = new GuestFile(contents);
                result = new VmPointer(opened, 0, 0, (_, _, _) => throw new VmFaultException("Opaque virtual file handle."));
                lastSystemError = 0;
                return true;
            case "System.IntPtr Interop/Kernel32::<CreateFilePrivate_IntPtr>g____PInvoke|109_0(System.UInt16*,System.Int32,System.IO.FileShare,Interop/Kernel32/SECURITY_ATTRIBUTES*,System.IO.FileMode,System.Int32,System.IntPtr)":
                var directoryFiles = RequireFiles(method);
                if (!Equals(args[1], 1) || !Equals(args[5], 0x02000000) ||
                    Convert.ToInt32(((GuestEnum)args[4]!).Value) != 3 || !Equals(args[6], (nint)0))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "only virtual directory enumeration is registered for this open");
                string directoryPath = PackagePath(directoryFiles, ReadLocaleName(args[0]));
                if (!directoryFiles.IsVirtualDirectory(directoryPath))
                {
                    lastSystemError = 2;
                    result = (nint)(-1);
                    return true;
                }
                var directoryHandle = new GuestDirectory(directoryFiles, directoryPath);
                result = new VmPointer(directoryHandle, 0, 0, (_, _, _) => throw new VmFaultException("Opaque virtual directory handle."));
                lastSystemError = 0;
                return true;
            case "System.Int32 Interop/NtDll::NtQueryDirectoryFile(System.IntPtr,System.IntPtr,System.IntPtr,System.IntPtr,Interop/NtDll/IO_STATUS_BLOCK*,System.IntPtr,System.UInt32,Interop/NtDll/FILE_INFORMATION_CLASS,Interop/BOOLEAN,Interop/UNICODE_STRING*,Interop/BOOLEAN)":
                result = QueryDirectory(method, args);
                return true;
            case "System.Int32 Interop/Kernel32::<GetFileType>g____PInvoke|177_0(System.IntPtr)":
                if (args[0] is not VmPointer { Owner: GuestFile { Closed: false } })
                {
                    lastSystemError = 6;
                    result = 0;
                }
                else result = 1; // FILE_TYPE_DISK
                return true;
            case "System.Int32 Interop/Kernel32::<ReadFile>g____PInvoke|238_0(System.IntPtr,System.Byte*,System.Int32,System.Int32*,System.Threading.NativeOverlapped*)":
                if (args[0] is not VmPointer { Owner: GuestFile { Closed: false } file })
                    throw new VmFaultException("Invalid virtual file handle.");
                long position = file.Position;
                if (args[4] is VmReference { Value: GuestObject { Type: TypeDefinition { FullName: "System.Threading.NativeOverlapped" } recordType } record })
                {
                    object? Read(string name) => Vm.ReadField(recordType.Fields.Single(f => f.Name == name), GenericContext.Empty, record);
                    if (!Equals(Read("EventHandle"), (nint)0))
                        throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "asynchronous virtual file reads");
                    position = ((long)(int)Read("OffsetHigh")! << 32) | (uint)(int)Read("OffsetLow")!;
                }
                else if (!Equals(args[4], (nint)0))
                    throw new VmFaultException("Invalid virtual file offset.");
                int requested = (int)args[2]!;
                ArgumentOutOfRangeException.ThrowIfNegative(requested);
                ArgumentOutOfRangeException.ThrowIfNegative(position);
                int count = position < file.Contents.Length ? Math.Min(requested, file.Contents.Length - (int)position) : 0;
                if (count > 0)
                {
                    Vm.ChargeBlock(count);
                    Vm.AsPointer(args[1]).Access(file.Contents.Slice((int)position, count).ToArray(), true);
                }
                file.Position = position + count;
                ((VmReference)args[3]!).Value = count;
                lastSystemError = 0;
                result = 1;
                return true;
            case "System.Int32 Interop/Kernel32::<CloseHandle>g____PInvoke|49_0(System.IntPtr)"
                    when args[0] is VmPointer { Owner: GuestFile closing }:
                result = closing.Closed ? 0 : 1;
                lastSystemError = closing.Closed ? 6 : 0;
                closing.Closed = true;
                return true;
            case "System.Int32 Interop/Kernel32::<CloseHandle>g____PInvoke|49_0(System.IntPtr)"
                    when args[0] is VmPointer { Owner: GuestDirectory closingDirectory }:
                result = closingDirectory.Closed ? 0 : 1;
                lastSystemError = closingDirectory.Closed ? 6 : 0;
                closingDirectory.Closed = true;
                closingDirectory.Entries?.Dispose();
                return true;
            default: return false;
        }
    }

    private int QueryDirectory(MethodDefinition method, object?[] args)
    {
        if (args[0] is not VmPointer { Owner: GuestDirectory { Closed: false } directory } ||
            !Equals(args[1], (nint)0) || !Equals(args[2], (nint)0) || !Equals(args[3], (nint)0) ||
            Convert.ToInt32(((GuestEnum)args[7]!).Value) != 2)
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "unsupported virtual directory query");
        if (directory.Entries == null)
        {
            var names = directory.Files.DirectoryChildren(directory.Path);
            if (args[9] is VmReference { Value: GuestObject expression })
            {
                int length = (ushort)Field(expression, "Length")! / sizeof(char);
                string filter = Vm.ReadUtf16Memory(Vm.AsPointer(Field(expression, "Buffer")), length);
                names = names.Where(path => System.IO.Enumeration.FileSystemName.MatchesWin32Expression(filter,
                    path.AsSpan(directory.Path.Length + 1), ignoreCase: true));
            }
            directory.Entries = names.GetEnumerator();
        }
        if (!directory.Entries.MoveNext()) return unchecked((int)0x80000006); // STATUS_NO_MORE_FILES

        string path = directory.Entries.Current;
        var name = path.AsSpan(directory.Path.Length + 1);
        // FILE_FULL_DIR_INFORMATION ends with an inline UTF-16 filename at byte 68.
        const int nameOffset = 68;
        int nameBytes = checked(name.Length * sizeof(char));
        int size = nameOffset + nameBytes;
        if ((uint)size > (uint)args[6]!) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "virtual directory record exceeds buffer");
        Vm.ChargeBlock(size);
        var record = new byte[size];
        directory.Files.TryReadFile(path, out var contents);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(40), contents.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(56), directory.Files.IsVirtualDirectory(path) ? 0x10 : 0x81);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(60), nameBytes);
        for (int i = 0; i < name.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(nameOffset + i * sizeof(char)), name[i]);
        Vm.AsPointer(args[5]).Access(record, true);
        return 0;
    }
}
