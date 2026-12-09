using Mono.Cecil;

namespace ManagedILInterpreter;

internal partial class ManagedVm
{
    // Only these NuGet implementation images have the lookup semantics below.
    private static readonly byte[] Dlr135 = PortableHostHex.FromHexString("F360F3D511F79FA7AE3405AF079CDE22AFD17B43D924816E7D91E70B029E0B17");
    private static readonly byte[] Python342 = PortableHostHex.FromHexString("F4241CB57E9F1418286CDE29B4D3B386C63983C5CA5DC70215A2992F41684A61");

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDefinition, HashSet<string>> extensionNames = new();

    // Guest standard I/O is buffered/redirected. On Unix this pinned IronPython
    // method would otherwise probe native file descriptors via Mono.Unix.
    // Do not run or authorize any native import to answer the virtual terminal query.
    private bool IsVirtualPythonTerminalProbe(MethodDefinition method) =>
        profile.SystemInformation && Environment.OSVersion.Platform == PlatformID.Unix &&
        method.HasThis && !method.HasParameters &&
        method.FullName == "System.Boolean IronPython.Runtime.StreamBox::IsConsoleStream()" &&
        assemblies.HasImageSha256(method.Module, Python342);

    private bool MayDeclareExtension(TypeReference type, string name)
    {
        for (int depth = 0; depth < 256; depth++)
        {
            Tick();
            if (type is TypeSpecification and not GenericInstanceType or GenericParameter ||
                (FindGuestType(type) ?? ManagedBcl.FrameworkTypeDefinition(type)) is not { } definition ||
                PackageAssemblies.IsEmitModule(definition.Module)) return true;
            if (!extensionNames.TryGetValue(definition, out var names))
            {
                names = new(StringComparer.Ordinal);
                foreach (var member in definition.Methods.Cast<IMemberDefinition>().Concat(definition.Properties)
                    .Concat(definition.Fields).Concat(definition.Events).Concat(definition.NestedTypes))
                {
                    Tick();
                    names.Add(member.Name);
                    if (member is MethodDefinition)
                    {
                        if (member.Name.StartsWith("Get", StringComparison.Ordinal) || member.Name.StartsWith("Set", StringComparison.Ordinal))
                            names.Add(member.Name[3..]);
                        else if (member.Name.StartsWith("Delete", StringComparison.Ordinal)) names.Add(member.Name[6..]);
                    }
                }
                extensionNames.Add(definition, names);
            }
            if (names.Contains(name)) return true;
            if (definition.BaseType == null) return false;
            type = ResolveType(definition.BaseType, GenericContext.For(type));
        }
        return true;
    }

    private bool TryOperatorLookup(MethodDefinition method, object? receiver, object?[] args, out object? result)
    {
        result = null;
        if (method.Name == "GetExtensionMembers" && method.DeclaringType.FullName == "Microsoft.Scripting.Actions.ActionBinder" &&
            args is [ManagedBcl.BclType, string memberName] && !memberName.EndsWith('*') && !memberName.Contains('.') &&
            receiver is GuestObject binder && binder.Type.FullName == "IronPython.Runtime.Binding.PythonBinder" &&
            FindGuestType(binder.Type) is { } binderType && assemblies.HasImageSha256(binderType.Module, Python342) &&
            assemblies.HasImageSha256(method.Module, Dlr135))
        {
            // Ask the actual binder for its current extension registrations. Only
            // immutable metadata is indexed, never a binder's answer or a miss.
            var getter = binderType.Methods.First(m => m.Name == "GetExtensionTypes");
            var extensions = Call(getter, GenericContext.Empty, binder, [args[0]]);
            if (ManagedBcl.ExtensionTypes(extensions) is { } entries &&
                entries.All(entry => entry is ManagedBcl.BclType ext && !MayDeclareExtension(ext.Metadata, memberName)))
            {
                var empty = method.Module.GetType("Microsoft.Scripting.Actions.MemberGroup").Fields.First(f => f.Name == "EmptyGroup");
                result = ReadField(empty, GenericContext.Empty, null);
                return true;
            }
            return false;
        }
        if (method.Name == "GetExtensionOperator" && args is [ManagedBcl.BclType reflected, string name] &&
            method.DeclaringType.FullName == "Microsoft.Scripting.Actions.ActionBinder" &&
            assemblies.HasImageSha256(method.Module, Dlr135) && !name.EndsWith('*'))
        {
            // A named property operator cannot exist if no ancestor declares any
            // method with that name. Positive matches still run the DLR's predicate.
            var type = reflected.Metadata;
            for (int depth = 0; depth < 256; depth++)
            {
                Tick();
                if (type is TypeSpecification or GenericParameter ||
                    (FindGuestType(type) ?? ManagedBcl.FrameworkTypeDefinition(type)) is not { } definition ||
                    PackageAssemblies.IsEmitModule(definition.Module) || MethodCandidates(definition, name).Any()) return false;
                if (definition.BaseType == null) return true;
                type = definition.BaseType;
            }
            return false;
        }

        if (method.DeclaringType.FullName != "IronPython.Runtime.Types.OperatorMapping" ||
            args is not [string key] || !assemblies.HasImageSha256(method.Module, Python342)) return false;

        // The name overload is an ordinal scan of the current array and two
        // readonly string fields. Read live entries to preserve order and updates.
        var fields = method.DeclaringType.Fields;
        var table = (Array)ReadField(fields[0], GenericContext.Empty, null)!;
        var primary = StorageField(fields[2]);
        var alternate = StorageField(fields[3]);
        foreach (var value in table)
        {
            Tick();
            if (value == null) throw new NullReferenceException();
            var row = ((GuestObject)value).Fields;
            if ((string?)row.GetValueOrDefault(primary) == key || (string?)row.GetValueOrDefault(alternate) == key)
            {
                result = value;
                break;
            }
        }
        return true;
    }
}

internal static partial class ManagedBcl
{
    internal static List<object?>? ExtensionTypes(object? collection) => (collection as BclList)?.Items;
}
