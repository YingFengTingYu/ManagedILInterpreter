using Mono.Cecil;
using System.Buffers;
using System.Reflection;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private const int MaximumCachedNames = 65_536;
    private const int MaximumCachedHashes = 8_192;
    private const int MaximumCachedStringLength = 256;
    private const int MaximumIndexedInterfaces = 256;
    private static readonly SearchValues<char> SimpleMemberName =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");

    private readonly record struct ReflectionQuery(GuestObject Type, string? Name, MemberTypes Members, BindingFlags Flags);
    private readonly record struct ReflectionType(bool Framework, HashSet<string>? InterfaceNames);
    private readonly Dictionary<ReflectionQuery, Array> emptyMemberQueries = [];
    private readonly Dictionary<GuestObject, ReflectionType> immutableReflectionTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeDefinition, HashSet<string>?> interfaceMemberNames = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> nonRandomizedHashes = new(StringComparer.Ordinal);
    private int reflectionRevision;

    internal override FrameworkIlMemo MemoizeIl(MethodDefinition method, object? target, object?[] arguments)
    {
        switch (method.Name)
        {
            case "GetNonRandomizedHashCode" when target is string text && text.Length <= MaximumCachedStringLength &&
                BindingSignature(method) == "System.Int32 System.String::GetNonRandomizedHashCode()" &&
                Vm.ImmutableString(text) is { } value:
                // This pinned IL reads only immutable UTF-16 data and returns a deterministic integer.
                if (nonRandomizedHashes.TryGetValue(value, out int hash)) return new(true, hash);
                return nonRandomizedHashes.Count < MaximumCachedHashes
                    ? new(false, null, result => { if (result is int number) nonRandomizedHashes.TryAdd(value, number); }) : default;

            case "GetMember" when target is GuestObject type &&
                arguments is [string { Length: <= MaximumCachedStringLength } name, GuestEnum { Value: int members }, GuestEnum { Value: int flags }] &&
                (MemberTypes)members is MemberTypes.All or MemberTypes.Method && ((BindingFlags)flags & BindingFlags.IgnoreCase) == 0 &&
                BindingSignature(method) == "System.Reflection.MemberInfo[] System.RuntimeType::GetMember(System.String,System.Reflection.MemberTypes,System.Reflection.BindingFlags)" &&
                Vm.ImmutableString(name) is { } key && !key.EndsWith('*'):
                return MemoizeEmptyQuery(new(type, key, (MemberTypes)members, (BindingFlags)flags));

            case "GetNestedTypes" when target is GuestObject type && arguments is [GuestEnum { Value: int flags }] &&
                BindingSignature(method) == "System.Type[] System.RuntimeType::GetNestedTypes(System.Reflection.BindingFlags)":
                return MemoizeEmptyQuery(new(type, null, MemberTypes.NestedType, (BindingFlags)flags));

            default:
                return default;
        }
    }

    private FrameworkIlMemo MemoizeEmptyQuery(ReflectionQuery query)
    {
        if (!immutableReflectionTypes.TryGetValue(query.Type, out var receiver))
        {
            // Emitted types and application types stay on the CoreLib reflection path.
            if (Field(query.Type, "m_handle") is VmPointer { Owner: TypeReference type } &&
                type is not (GenericParameter or TypeSpecification and not GenericInstanceType) &&
                Vm.FindGuestType(type) is { } definition &&
                Vm.Assemblies.IsFrameworkImage(definition.Module))
            {
                receiver = new(true, definition.IsInterface ? InterfaceMemberNames(definition) : null);
            }
            immutableReflectionTypes.Add(query.Type, receiver);
        }
        if (!receiver.Framework) return default;

        // Pinned interface metadata can prove that distinct ordinal names both have no
        // candidates. The first such query still runs IL for this receiver and flag set.
        if (receiver.InterfaceNames is { } names && query.Name is { Length: > 0 } name &&
            !name.AsSpan().ContainsAnyExcept(SimpleMemberName) && !names.Contains(name))
        {
            query = query with { Name = null };
        }

        if (emptyMemberQueries.TryGetValue(query, out var empty))
        {
            // GetMember(All) creates a new MemberInfo[] even for zero items.
            // The typed overloads above return Array.Empty<T>() through ListBuilder<T>.
            return new(true, query.Members == MemberTypes.All ? Vm.ShallowClone(empty) : empty);
        }

        if (emptyMemberQueries.Count >= MaximumCachedNames) return default;
        int revision = reflectionRevision;
        return new(false, null, result =>
        {
            if (revision == reflectionRevision && result is Array { Length: 0 } array)
                emptyMemberQueries.TryAdd(query, array);
        });
    }

    private HashSet<string>? InterfaceMemberNames(TypeDefinition definition)
    {
        if (interfaceMemberNames.TryGetValue(definition, out var known)) return known;
        if (interfaceMemberNames.Count >= MaximumIndexedInterfaces) return null;

        var names = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<TypeDefinition>();
        var visited = new HashSet<TypeDefinition>(ReferenceEqualityComparer.Instance);
        pending.Push(definition);
        // Include Object names as candidates, even though the pinned interface lookup
        // has no class base. For parent interfaces include every member category.
        pending.Push(Vm.Assemblies.CoreType("System.Object"));
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current)) continue;
            foreach (var member in current.Methods.Cast<IMemberDefinition>().Concat(current.Properties)
                .Concat(current.Fields).Concat(current.Events).Concat(current.NestedTypes))
            {
                Vm.Tick();
                names.Add(member.Name);
            }
            foreach (var parent in current.Interfaces)
            {
                Vm.Tick();
                if (Vm.FindGuestType(parent.InterfaceType) is not { IsInterface: true } ancestor ||
                    !Vm.Assemblies.IsFrameworkImage(ancestor.Module))
                {
                    interfaceMemberNames.Add(definition, null);
                    return null;
                }
                pending.Push(ancestor);
            }
        }

        interfaceMemberNames.Add(definition, names);
        return names;
    }

    private void InvalidateReflectionMemoization()
    {
        reflectionRevision++;
        emptyMemberQueries.Clear();
        immutableReflectionTypes.Clear();
    }
}
