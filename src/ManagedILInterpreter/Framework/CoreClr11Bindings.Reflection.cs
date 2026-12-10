using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private readonly Dictionary<TypeReference, TypeReference[]> frameworkInterfaceMaps = new(ReferenceEqualityComparer.Instance);

    private string? OrdinalMemberFilter((MethodDefinition Method, int Offset, object? Argument) site)
    {
        // MemberListType.CaseSensitive is the only filter that matches the ordinal metadata index.
        // Prefix and unfiltered requests use MemberListType.All and case-insensitive names keep the IL scan.
        if (!Vm.Assemblies.IsFrameworkImage(site.Method.Module) ||
            site.Method.DeclaringType.FullName != "System.RuntimeType/RuntimeTypeCache/MemberInfoCache`1" ||
            site.Argument is not GuestObject filter ||
            Field(filter, "m_listType") is not GuestEnum { Value: 1 } ||
            Field(filter, "m_name") is not GuestObject name ||
            Field(name, "m_StringHeapByteLength") is not int length || length is < 0 or > 1024)
            return null;

        // CoreLib passes an empty name to the named constructor search for ordinary member names.
        if (length == 0) return string.Empty;
        var bytes = new byte[length];
        Vm.AsPointer(Field(name, "m_pStringHeap")).Access(bytes, write: false);
        Vm.ChargeBlock(length);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private bool MayDeclareField(TypeReference type, string name)
    {
        Vm.Tick();
        return Vm.FindGuestType(type) is not { } definition || PackageAssemblies.IsEmitModule(definition.Module) ||
            definition.Fields.Any(field => field.Name == name);
    }

    private TypeReference[] InterfaceMap(TypeReference type)
    {
        if (frameworkInterfaceMaps.TryGetValue(type, out var map)) return map;

        map = Vm.ReflectedInterfaces(type).ToArray();
        if (Vm.FindGuestType(type) is { } definition && Vm.Assemblies.IsFrameworkImage(definition.Module))
            frameworkInterfaceMaps.Add(type, map);
        return map;
    }

    internal override MethodReference ArrayInterfaceTarget(MethodDefinition slot, GenericInstanceType contract)
    {
        var element = contract.GenericArguments[0];
        var interfaceContext = GenericContext.For(contract);
        var helperContext = new GenericContext([], [element]);
        IEnumerable<string> Signature(MethodDefinition method, GenericContext context) =>
            method.Parameters.Select(p => p.ParameterType).Prepend(method.ReturnType)
                .Select(t => ManagedVm.TypeKey(Vm.ResolveType(t, context)));
        var target = Vm.Assemblies.CoreType("System.SZArrayHelper").Methods.SingleOrDefault(m =>
            m.HasThis && m.Name == slot.Name && m.GenericParameters.Count == 1 &&
            Signature(m, helperContext).SequenceEqual(Signature(slot, interfaceContext)));
        if (target == null) throw Vm.FrameworkFailure(slot, IlExecutionKind.Unimplemented, "array interface adapter");
        var closed = new GenericInstanceMethod(target);
        closed.GenericArguments.Add(element);
        return closed;
    }

    private readonly Dictionary<(AssemblyDefinition, string), VmPointer> resources = [];

    private GuestObject AssemblyFor(AssemblyDefinition assembly)
    {
        if (reflectedAssemblies.TryGetValue(assembly, out var reflected)) return reflected;
        var type = Vm.Assemblies.CoreType("System.Reflection.RuntimeAssembly");
        reflected = new GuestObject(type, false);
        reflected.Fields.Add(type.Fields.Single(f => f.Name == "m_fullname"), assembly.Name.FullName);
        reflected.Fields.Add(type.Fields.Single(f => f.Name == "m_assembly"),
            new VmPointer(assembly, 0, 0, (_, _, _) => throw new VmFaultException("Opaque assembly handle.")));
        reflectedAssemblies.Add(assembly, reflected);
        return reflected;
    }

    private void LoadAssembly(MethodDefinition method, object?[] args)
    {
        var requested = ((VmReference)args[0]!).Value;
        var requester = ((VmReference)Field(args[1], "_ptr")!).Value;
        var context = ((VmReference)Field(args[4], "_ptr")!).Value;
        string name = ReadLocaleName(Field(requested, "_pName"));
        if (context != null) throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "custom assembly load context");
        var owner = requester is GuestObject manifest ? ((VmPointer)Field(manifest, "m_assembly")!).Owner as AssemblyDefinition : null;
        var culturePointer = Field(requested, "_pCultureName");
        string? culture = culturePointer == null || Equals(culturePointer, (nint)0) ? null : ReadLocaleName(culturePointer);
        int major = (ushort)Field(requested, "_major")!;
        int minor = (ushort)Field(requested, "_minor")!;
        int build = (ushort)Field(requested, "_build")!;
        int revision = (ushort)Field(requested, "_revision")!;
        Version? version = major == ushort.MaxValue ? null : build == ushort.MaxValue ? new Version(major, minor) :
            revision == ushort.MaxValue ? new Version(major, minor, build) : new Version(major, minor, build, revision);
        int length = (int)Field(requested, "_cbPublicKeyOrToken")!;
        bool fullKey = ((int)((GuestEnum)Field(requested, "_flags")!).Value & 1) != 0;
        var keyPointer = Field(requested, "_pPublicKeyOrToken");
        AssemblyDefinition? found;
        if (owner != null && name.Equals(owner.Name.Name + ".resources", StringComparison.OrdinalIgnoreCase))
        {
            var expected = owner.Name.PublicKey ?? [];
            if (length != expected.Length || length > 0 && (!fullKey || !MatchesKey(keyPointer, expected)))
                throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "satellite public key does not match its owner");
            found = culture == null || version == null ? null : Vm.Assemblies.SatelliteAssembly(owner, culture, version);
        }
        else
        {
            var identity = new System.Reflection.AssemblyName { Name = name, Version = version, CultureName = culture };
            if (keyPointer != null && !Equals(keyPointer, (nint)0))
            {
                if ((uint)length > 4096) throw new ArgumentException("Invalid assembly key length.");
                var key = new byte[length];
                Vm.AsPointer(keyPointer).Access(key, false);
                if (fullKey) identity.SetPublicKey(key);
                else identity.SetPublicKeyToken(key);
            }
            found = Vm.Assemblies.ByDisplayName(identity, requester: owner);
        }
        if (found == null && (int)args[3]! != 0) throw new FileNotFoundException($"Missing guest assembly '{name}', culture '{culture}', version '{version}'.");
        ((VmReference)Field(args[5], "_ptr")!).Value = found == null ? null : AssemblyFor(found);
    }

    private bool MatchesKey(object? pointer, byte[] expected)
    {
        var key = new byte[expected.Length];
        Vm.AsPointer(pointer).Access(key, false);
        return key.AsSpan().SequenceEqual(expected);
    }

    private GuestObject ModuleFor(ModuleDefinition module)
    {
        if (modules.TryGetValue(module, out var descriptor)) return descriptor;
        var moduleType = Vm.Assemblies.CoreType("System.Reflection.RuntimeModule");
        descriptor = new GuestObject(moduleType, false);
        descriptor.Fields.Add(moduleType.Fields.Single(f => f.Name == "m_runtimeType"), RuntimeType(module.Types[0]));
        descriptor.Fields.Add(moduleType.Fields.Single(f => f.Name == "m_runtimeAssembly"), AssemblyFor(module.Assembly));
        descriptor.Fields.Add(moduleType.Fields.Single(f => f.Name == "m_pData"),
            new VmPointer(module, 0, 0, (_, _, _) => throw new VmFaultException("Opaque module handle.")));
        modules.Add(module, descriptor);
        return descriptor;
    }

    private string ReadTypeName(object? address, bool utf16)
    {
        if (utf16) return ReadLocaleName(address);
        var pointer = Vm.AsPointer(address);
        var bytes = new byte[Vm.TerminatedLength(pointer, chars: false)];
        Vm.ChargeBlock(bytes.Length);
        pointer.Access(bytes, false);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private void FindReflectedType(MethodDefinition service, object?[] args, bool ignoreCase)
    {
        var assembly = (AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner;
        string name = ReadTypeName(args[1], ignoreCase);
        int nested = (int)args[3]!;
        if ((uint)nested > 64) throw new TypeLoadException("Too many nested type name components.");
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var definition = assembly.Modules.SelectMany(m => m.Types)
            .FirstOrDefault(t => t.FullName.Equals(name, comparison));
        if (definition == null && assembly.MainModule.ExportedTypes.FirstOrDefault(t =>
            t.DeclaringType == null && t.FullName.Equals(name, comparison)) is { } exported)
        {
            definition = Vm.FindGuestType(new TypeReference(exported.Namespace, exported.Name, assembly.MainModule, assembly.Name));
        }
        if (definition != null && nested > 0)
        {
            var names = Vm.AsPointer(args[2]);
            for (int i = 0; i < nested && definition != null; i++)
            {
                var address = Vm.MemoryAddress(names.Add(i * PointerSize), service.Module.TypeSystem.IntPtr).Value;
                name = ReadTypeName(address, ignoreCase);
                definition = definition.NestedTypes.FirstOrDefault(t => t.Name.Equals(name, comparison));
            }
        }
        ((VmReference)Field(args[4], "_ptr")!).Value = definition == null ? null : RuntimeType(definition);
    }

    private static bool IsExportedType(TypeDefinition type) =>
        type.DeclaringType == null ? type.IsPublic : type.IsNestedPublic && IsExportedType(type.DeclaringType);

    private bool IsVisibleType(TypeReference type)
    {
        Vm.Tick();
        return type switch
        {
            GenericParameter => true,
            GenericInstanceType generic => IsVisibleType(generic.ElementType) && generic.GenericArguments.All(IsVisibleType),
            TypeSpecification spec => IsVisibleType(spec.ElementType),
            _ => Vm.FindGuestType(type) is { } definition && IsExportedType(definition)
        };
    }

    private bool TryReflection(MethodDefinition method, object?[] args, out object? result)
    {
        if (TryMetadata(method, args, out result) || TryMethodHandle(method, args, out result) ||
            TryFieldHandle(method, args, out result)) return true;
        switch (BindingSignature(method))
        {
            case "System.Void* System.RuntimeTypeHandle::GetUtf8NameInternal(System.Runtime.CompilerServices.MethodTable*)":
                var namedTypeHandle = (TypeReference)((VmPointer)args[0]!).Owner;
                result = ManagedVm.MetadataPointer(System.Text.Encoding.UTF8.GetBytes(namedTypeHandle.Name + "\0")) with { ReadOnly = true };
                return true;
            case "System.IntPtr System.Runtime.Loader.AssemblyLoadContext::<InitializeAssemblyLoadContext>g____PInvoke|0_0(System.IntPtr,System.Int32,System.Int32)":
                if (!Equals(args[1], 1) || !Equals(args[2], 0) ||
                    args[0] is not AlignedSlot { Tag: 0, Value: GuestObject { Type.FullName: "System.Runtime.Loader.DefaultAssemblyLoadContext" } })
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "only the VM's default assembly load context is available");
                result = OpaqueToken();
                return true;
            case "System.IntPtr System.Runtime.Loader.AssemblyLoadContext::GetLoadContextForAssembly(System.Runtime.CompilerServices.QCallAssembly)":
                if (Field(args[0], "_assembly") is not VmPointer { Owner: AssemblyDefinition })
                    throw new VmFaultException("Invalid assembly load context request.");
                result = (nint)0; // CoreLib uses its default context.
                return true;
            case "System.Void System.Reflection.Assembly::GetEntryAssemblyNative(System.Runtime.CompilerServices.ObjectHandleOnStack)":
                ((VmReference)Field(args[0], "_ptr")!).Value = Vm.EntryAssembly is { } entry ? AssemblyFor(entry) : null;
                return true;
            case "System.Void System.Reflection.Emit.RuntimeAssemblyBuilder::CreateDynamicAssembly(System.Runtime.CompilerServices.ObjectHandleOnStack,System.Reflection.NativeAssemblyNameParts*,System.Configuration.Assemblies.AssemblyHashAlgorithm,System.Reflection.Emit.AssemblyBuilderAccess,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                if (((VmReference)Field(args[0], "_ptr")!).Value is not GuestObject { Type.FullName: "System.Runtime.Loader.DefaultAssemblyLoadContext" } ||
                    Convert.ToInt32(((GuestEnum)args[3]!).Value) != 1)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "only in-memory run-only guest dynamic assemblies are supported");
                var requestedName = ((VmReference)args[1]!).Value;
                var assemblyName = new System.Reflection.AssemblyName { Name = ReadLocaleName(Field(requestedName, "_pName")) };
                if ((int)Field(requestedName, "_cbPublicKeyOrToken")! != 0)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "signed dynamic guest assembly");
                var emitted = Vm.Assemblies.NewEmitAssembly(assemblyName);
                ((VmReference)Field(args[4], "_ptr")!).Value = AssemblyFor(emitted);
                return true;
            case "System.Void System.RuntimeType::GetGuid(System.Runtime.CompilerServices.MethodTable*,System.Guid*)":
                if (args[0] is not VmPointer { Owner: TypeReference guidType, Offset: 0 } ||
                    args[1] is not VmReference destinationGuid ||
                    !ManagedBcl.TryTypeGuid(Vm, guidType, Vm.FindGuestType(guidType), out var guid))
                    throw new VmFaultException("Invalid guest type GUID request.");
                destinationGuid.Value = Vm.Decode(guid.ToByteArray(), Vm.Assemblies.CoreType("System.Guid"));
                return true;
            case "System.Void System.Array::<InternalCreate>g____PInvoke|0_0(System.Runtime.CompilerServices.QCallTypeHandle,System.Int32,System.Int32*,System.Int32*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var descriptor = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                int rank = (int)args[1]!;
                if (rank is < 1 or > 32) throw new TypeLoadException("Invalid array rank.");
                var shape = (int)args[4]! != 0 ? descriptor as ArrayType ?? throw new ArgumentException("Expected array type.") :
                    new ArrayType(descriptor, rank);
                if (shape.Rank != rank) throw new ArgumentException("Mismatched array rank.");
                var element = shape.ElementType;
                if (element.ContainsGenericParameter || ManagedBcl.InvalidGenericArgument(Vm, element))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"array element type {element.FullName}");
                int[] Dimensions(object? pointer)
                {
                    var dimensions = new int[rank];
                    if (pointer == null || Equals(pointer, (nint)0)) return dimensions;
                    var start = Vm.AsPointer(pointer);
                    for (int i = 0; i < rank; i++)
                        dimensions[i] = (int)Vm.MemoryAddress(start.Add(4L * i), method.Module.TypeSystem.Int32).Value!;
                    return dimensions;
                }
                var lengths = Dimensions(args[2]);
                var lower = Dimensions(args[3]);
                object created;
                if (rank == 1 && lower[0] == 0 && (Equals(args[4], 0) || shape.IsVector))
                    created = Vm.NewArray(element, GenericContext.Empty, lengths[0]);
                else
                {
                    if (rank == 1) shape.Dimensions[0] = new ArrayDimension(lower[0], null);
                    created = Vm.AllocateRectangularArray(shape, lengths, lower);
                }
                ((VmReference)Field(args[5], "_ptr")!).Value = created;
                return true;
            case "System.Void System.ModuleHandle::ResolveType(System.Runtime.CompilerServices.QCallModule,System.Int32,System.IntPtr*,System.Int32,System.IntPtr*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var origin = (ModuleDefinition)((VmPointer)Field(args[0], "_module")!).Owner;
                if (origin.LookupToken((int)args[1]!) is not TypeReference reference) throw new ArgumentException("Invalid type token.");
                var context = new GenericContext(ReadHandles(args[2], (int)args[3]!), ReadHandles(args[4], (int)args[5]!));
                var resolved = Vm.ResolveType(reference, context);
                ((VmReference)Field(args[6], "_ptr")!).Value = RuntimeType(resolved);
                return true;
            case "System.Void System.RuntimeTypeHandle::GetActivationInfo(System.Runtime.CompilerServices.ObjectHandleOnStack,method System.Object *(System.Void*)*,System.Void**,method System.Void *(System.Object)*,method System.Void *(System.Byte&)*,Interop/BOOL*)":
                ProvideActivation(method, args);
                return true;
            case "System.Void System.RuntimeType/CreateUninitializedCache::GetCreateUninitializedInfo(System.Runtime.CompilerServices.QCallTypeHandle,method System.Object *(System.Void*)*,System.Void**)":
                ProvideUninitializedAllocator(method, args);
                return true;
            case "System.Byte* System.Reflection.RuntimeAssembly::<GetResource>g____PInvoke|36_0(System.Runtime.CompilerServices.QCallAssembly,System.UInt16*,System.UInt32*)":
                var resourceOwner = (AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner;
                var namePointer = Vm.AsPointer(args[1]);
                var resourceName = Vm.ReadUtf16Memory(namePointer, Vm.TerminatedLength(namePointer, chars: true));
                var length = (VmReference)args[2]!;
                if (!resources.TryGetValue((resourceOwner, resourceName), out var resource))
                {
                    using var stream = Vm.Assemblies.OpenResource(resourceOwner, resourceName);
                    if (stream == null) { length.Value = 0u; result = (nint)0; return true; }
                    Vm.ChargeBlock(checked((int)stream.Length));
                    var block = new VmMemoryBlock((int)stream.Length, "Guest manifest resource has expired.");
                    block.Pointer.Access(stream.ToArray(), true);
                    resource = block.Pointer with { ReadOnly = true };
                    resources.Add((resourceOwner, resourceName), resource);
                }
                length.Value = (uint)resource.Length;
                result = resource;
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::<InternalLoad>g____PInvoke|48_0(System.Reflection.NativeAssemblyNameParts*,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.StackCrawlMarkHandle,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                LoadAssembly(method, args);
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::GetPublicKey(System.Runtime.CompilerServices.QCallAssembly,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var key = ((AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner).Name.PublicKey;
                ((VmReference)Field(args[1], "_ptr")!).Value = key is { Length: > 0 }
                    ? Vm.TrackScalarArray(new ArrayType(method.Module.TypeSystem.Byte), key.ToArray()) : null;
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::GetSimpleName(System.Runtime.CompilerServices.QCallAssembly,System.Runtime.CompilerServices.StringHandleOnStack)":
            case "System.Void System.Reflection.RuntimeAssembly::GetLocale(System.Runtime.CompilerServices.QCallAssembly,System.Runtime.CompilerServices.StringHandleOnStack)":
                var identity = ((AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner).Name;
                ((VmReference)Field(args[1], "_ptr")!).Value = method.Name == "GetSimpleName" ? identity.Name : identity.Culture;
                return true;
            case "System.Reflection.AssemblyNameFlags System.Reflection.RuntimeAssembly::GetFlags(System.Runtime.CompilerServices.QCallAssembly)":
                var flags = ((AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner).Name.Attributes;
                result = Vm.ConvertValue((int)flags, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::<GetVersion>g____PInvoke|71_0(System.Runtime.CompilerServices.QCallAssembly,System.Int32*,System.Int32*,System.Int32*,System.Int32*)":
                var version = ((AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner).Name.Version;
                ((VmReference)args[1]!).Value = version.Major;
                ((VmReference)args[2]!).Value = version.Minor;
                ((VmReference)args[3]!).Value = version.Build;
                ((VmReference)args[4]!).Value = version.Revision;
                return true;
            case "System.Reflection.RuntimeModule System.Reflection.RuntimeAssembly::GetManifestModule(System.Reflection.RuntimeAssembly)":
                var manifestAssembly = reflectedAssemblies.FirstOrDefault(pair => ReferenceEquals(pair.Value, args[0])).Key
                    ?? throw new VmFaultException("Unknown guest assembly descriptor.");
                result = ModuleFor(manifestAssembly.MainModule);
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::GetLocation(System.Runtime.CompilerServices.QCallAssembly,System.Runtime.CompilerServices.StringHandleOnStack)":
                // The package was supplied as bytes and has no backing host filename.
                ((VmReference)Field(args[1], "_ptr")!).Value = string.Empty;
                return true;
            case "System.Void System.RuntimeTypeHandle::RegisterCollectibleTypeDependency(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.QCallAssembly)":
                // Type descriptors and assemblies share the lifetime of their session.
                return true;
            case "System.Int32 System.RuntimeTypeHandle::<_IsVisible>g____PInvoke|84_0(System.Runtime.CompilerServices.QCallTypeHandle)":
                var visibilityType = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                result = IsVisibleType(visibilityType) ? 1 : 0;
                return true;
            case "Interop/BOOL System.RuntimeTypeHandle::IsEquivalentTo(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.QCallTypeHandle)":
                var leftType = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                var rightType = (TypeReference)((VmPointer)Field(args[1], "_handle")!).Owner;
                bool sameType = RuntimeKey(leftType) == RuntimeKey(rightType);
                if (!sameType && new[] { leftType, rightType }.Any(type => Vm.FindGuestType(type)?.CustomAttributes.Any(a =>
                    a.AttributeType.FullName == "System.Runtime.InteropServices.TypeIdentifierAttribute") == true))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "embedded COM type equivalence");
                result = Vm.ConvertValue(sameType ? 1 : 0, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Void System.RuntimeTypeHandle::GetGenericTypeDefinition(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var constructed = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                var genericDefinition = Vm.FindGuestType(constructed.GetElementType());
                ((VmReference)Field(args[1], "_ptr")!).Value = genericDefinition is { HasGenericParameters: true }
                    ? RuntimeType(genericDefinition) : null;
                return true;
            case "System.Void System.RuntimeTypeHandle::MakeSZArray(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.ObjectHandleOnStack)":
            case "System.Void System.RuntimeTypeHandle::MakeArray(System.Runtime.CompilerServices.QCallTypeHandle,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var component = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                if (component is ByReferenceType or FunctionPointerType || component.MetadataType == MetadataType.Void ||
                    ManagedBcl.IsSpanLikeType(component))
                    throw new TypeLoadException($"Invalid guest array element '{component.FullName}'.");
                ArrayType arrayType;
                if (args.Length == 2) arrayType = new ArrayType(component);
                else
                {
                    int arrayRank = (int)args[1]!;
                    if (arrayRank is < 1 or > 32) throw new TypeLoadException("Invalid guest array rank.");
                    arrayType = new ArrayType(component, arrayRank);
                    if (arrayRank == 1) arrayType.Dimensions[0] = new ArrayDimension(0, null);
                }
                ((VmReference)Field(args[^1], "_ptr")!).Value = RuntimeType(arrayType);
                return true;
            case "System.Void System.RuntimeTypeHandle::Instantiate(System.Runtime.CompilerServices.QCallTypeHandle,System.IntPtr*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var definition = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                var typeArguments = ReadHandles(args[1], (int)args[2]!);
                if (definition is not TypeDefinition open || open.GenericParameters.Count != typeArguments.Length ||
                    typeArguments.Any(t => ManagedBcl.InvalidGenericArgument(Vm, t)))
                    throw new ArgumentException("Invalid guest generic type arguments.");
                var instance = new GenericInstanceType(open);
                foreach (var argument in typeArguments) instance.GenericArguments.Add(argument);
                ManagedBcl.ValidateConstraints(Vm, open.GenericParameters, typeArguments, GenericContext.For(instance));
                ((VmReference)Field(args[3], "_ptr")!).Value = RuntimeType(instance);
                return true;
            case "System.Void System.Enum::GetEnumValuesAndNames(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack,Interop/BOOL)":
                var enumHandle = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                if (Vm.FindGuestType(enumHandle) is not { IsEnum: true } enumeration)
                    throw new ArgumentException("Expected an enum type.");
                var declaredStorage = enumeration.Fields.Single(f => f.Name == "value__").FieldType;
                var storage = declaredStorage.MetadataType switch
                {
                    MetadataType.SByte => method.Module.TypeSystem.Byte,
                    MetadataType.Int16 => method.Module.TypeSystem.UInt16,
                    MetadataType.Int32 => method.Module.TypeSystem.UInt32,
                    MetadataType.Int64 => method.Module.TypeSystem.UInt64,
                    MetadataType.IntPtr => method.Module.TypeSystem.UIntPtr,
                    _ => declaredStorage
                };
                var literals = enumeration.Fields.Where(f => f.IsLiteral && f.HasConstant).ToArray();
                var values = Vm.NewArray(storage, GenericContext.Empty, literals.Length);
                var names = Convert.ToInt32(((GuestEnum)args[3]!).Value) == 0 ? null :
                    (string?[])Vm.NewArray(method.Module.TypeSystem.String, GenericContext.Empty, literals.Length);
                for (int i = 0; i < literals.Length; i++)
                {
                    Vm.Tick();
                    values.SetValue(Vm.ConvertValue(literals[i].Constant, storage, GenericContext.Empty), i);
                    if (names != null) names[i] = literals[i].Name;
                }
                ((VmReference)Field(args[1], "_ptr")!).Value = values;
                ((VmReference)Field(args[2], "_ptr")!).Value = names;
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::<GetModules>g____PInvoke|89_0(System.Runtime.CompilerServices.QCallAssembly,System.Int32,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var moduleOwner = (AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner;
                var loadedModules = Vm.NewArray(Vm.Assemblies.CoreType("System.Reflection.RuntimeModule"), GenericContext.Empty, moduleOwner.Modules.Count);
                for (int i = 0; i < loadedModules.Length; i++)
                    loadedModules.SetValue(ModuleFor(moduleOwner.Modules[i]), i);
                ((VmReference)Field(args[3], "_ptr")!).Value = loadedModules;
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::<GetTypeCore>g____PInvoke|25_0(System.Runtime.CompilerServices.QCallAssembly,System.Byte*,System.IntPtr*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                FindReflectedType(method, args, ignoreCase: false);
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::<GetTypeCoreIgnoreCase>g____PInvoke|26_0(System.Runtime.CompilerServices.QCallAssembly,System.UInt16*,System.IntPtr*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                FindReflectedType(method, args, ignoreCase: true);
                return true;
            case "System.Void System.Reflection.RuntimeModule::GetTypes(System.Runtime.CompilerServices.QCallModule,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var typeModule = (ModuleDefinition)((VmPointer)Field(args[0], "_module")!).Owner;
                var definitions = typeModule.GetTypes().Where(t => t.Name != "<Module>").ToArray();
                var declaredTypes = Vm.NewArray(Vm.Assemblies.CoreType("System.RuntimeType"), GenericContext.Empty, definitions.Length);
                for (int i = 0; i < definitions.Length; i++)
                {
                    Vm.Tick();
                    declaredTypes.SetValue(RuntimeType(definitions[i]), i);
                }
                ((VmReference)Field(args[1], "_ptr")!).Value = declaredTypes;
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::GetExportedTypes(System.Runtime.CompilerServices.QCallAssembly,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var exporting = (AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner;
                var visible = exporting.Modules.SelectMany(m => m.GetTypes()).Where(IsExportedType).ToArray();
                var exportedTypes = Vm.NewArray(Vm.Assemblies.CoreType("System.Type"), GenericContext.Empty, visible.Length);
                for (int i = 0; i < visible.Length; i++)
                {
                    Vm.Tick();
                    exportedTypes.SetValue(RuntimeType(visible[i]), i);
                }
                ((VmReference)Field(args[1], "_ptr")!).Value = exportedTypes;
                return true;
            case "System.Void System.Reflection.RuntimeAssembly::GetForwardedType(System.Runtime.CompilerServices.QCallAssembly,System.Reflection.MetadataToken,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var facade = ((AssemblyDefinition)((VmPointer)Field(args[0], "_assembly")!).Owner).MainModule;
                int exportToken = (int)Field(args[1], "Value")!;
                var forward = facade.ExportedTypes.FirstOrDefault(type => type.MetadataToken.ToInt32() == exportToken &&
                    type.IsForwarder && type.DeclaringType == null);
                ((VmReference)Field(args[2], "_ptr")!).Value = forward == null ? null :
                    RuntimeType(Vm.FindGuestType(new TypeReference(forward.Namespace, forward.Name, facade, facade.Assembly.Name))
                        ?? throw new TypeLoadException($"Missing forwarded type '{forward.FullName}'."));
                return true;
            case "System.Void System.Reflection.RuntimeModule::GetScopeName(System.Runtime.CompilerServices.QCallModule,System.Runtime.CompilerServices.StringHandleOnStack)":
                var namedModule = (ModuleDefinition)((VmPointer)Field(args[0], "_module")!).Owner;
                ((VmReference)Field(args[1], "_ptr")!).Value = namedModule.Name;
                return true;
            case "System.Int32 System.Reflection.RuntimeAssembly::GetTokenInternal(System.Reflection.RuntimeAssembly)":
                var asm = reflectedAssemblies.FirstOrDefault(pair => ReferenceEquals(pair.Value, args[0])).Key;
                result = asm?.MetadataToken.ToInt32() ?? throw new VmFaultException("Unknown guest assembly descriptor.");
                return true;
            case "System.Boolean System.RuntimeTypeHandle::ContainsGenericVariables(System.RuntimeType)":
                var contains = (TypeReference)((VmPointer)Field(args[0], "m_handle")!).Owner;
                result = contains.ContainsGenericParameter || contains is TypeDefinition { HasGenericParameters: true };
                return true;
            case "System.Boolean System.RuntimeTypeHandle::IsGenericVariable(System.RuntimeType)":
                result = ((VmPointer)Field(args[0], "m_handle")!).Owner is GenericParameter;
                return true;
            case "System.RuntimeType System.RuntimeTypeHandle::GetRuntimeType(System.Runtime.CompilerServices.MethodTable*)":
                result = RuntimeType((TypeReference)((VmPointer)args[0]!).Owner);
                return true;
            case "System.Reflection.TypeAttributes System.RuntimeTypeHandle::GetAttributes(System.RuntimeType)":
                var described = (TypeReference)((VmPointer)Field(args[0], "m_handle")!).Owner;
                var attributes = described switch
                {
                    ArrayType => TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Serializable,
                    PointerType or ByReferenceType or GenericParameter => TypeAttributes.Public,
                    _ => Vm.FindGuestType(described)?.Attributes ??
                        throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"type attributes for {described}")
                };
                result = Vm.ConvertValue((int)attributes, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Int32 System.RuntimeTypeHandle::GetToken(System.RuntimeType)":
                var metadataType = (TypeReference)((VmPointer)Field(args[0], "m_handle")!).Owner;
                if (Vm.FindGuestType(metadataType.GetElementType()) is not { } tokenType)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "metadata token for a constructed CLI type");
                result = tokenType.MetadataToken.ToInt32();
                return true;
            case "System.IntPtr System.Reflection.MetadataImport::GetMetadataImport(System.Reflection.RuntimeModule)":
                var moduleTypeHandle = (VmPointer)Field(Field(args[0], "m_runtimeType"), "m_handle")!;
                var metadataModule = ((TypeReference)moduleTypeHandle.Owner).Module;
                result = new VmPointer(metadataModule, 0, 0, (_, _, _) => throw new VmFaultException("Opaque metadata import."));
                return true;
            case "System.Int32 System.Reflection.MetadataImport::GetNamespace(System.IntPtr,System.Int32,System.Byte*&)":
                var sourceModule = (ModuleDefinition)((VmPointer)args[0]!).Owner;
                if (sourceModule.LookupToken((int)args[1]!) is not TypeDefinition namedType)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "namespace for unsupported metadata token");
                var utf8 = System.Text.Encoding.UTF8.GetBytes(namedType.Namespace + "\0");
                ((VmReference)args[2]!).Value = new VmPointer(utf8, 0, utf8.Length,
                    (start, bytes, _) => utf8.AsSpan(start, bytes.Length).CopyTo(bytes)) { ReadOnly = true };
                result = 0;
                return true;
            case "System.Void System.RuntimeTypeHandle::GetInterfaces(System.Runtime.CompilerServices.MethodTable*,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                // This reflection loop enumerates only each interface's declared fields.
                var fieldName = IlMachine.CallerSite(Vm, 1) is { Method.Name: "PopulateFields", Method.Parameters.Count: 1, Offset: 0x6e } fields
                    ? OrdinalMemberFilter(fields) : null;
                var implemented = InterfaceMap((TypeReference)((VmPointer)args[0]!).Owner);
                if (fieldName != null) implemented = implemented.Where(type => MayDeclareField(type, fieldName)).ToArray();
                var interfaces = Vm.NewArray(Vm.Assemblies.CoreType("System.Type"), GenericContext.Empty, implemented.Length);
                for (int i = 0; i < implemented.Length; i++) interfaces.SetValue(RuntimeType(implemented[i]), i);
                ((VmReference)Field(args[1], "_ptr")!).Value = interfaces;
                return true;
            case "System.IntPtr System.RuntimeTypeHandle::GetElementTypeHandle(System.IntPtr)":
                var compound = ((VmPointer)args[0]!).Owner;
                result = compound is ArrayType or PointerType or ByReferenceType
                    ? Handle(((TypeSpecification)compound).ElementType) : (object)(nint)0;
                return true;
            case "System.Int32 System.RuntimeTypeHandle::GetArrayRank(System.RuntimeType)":
                result = ((VmPointer)Field(args[0], "m_handle")!).Owner is ArrayType shapeOfArray
                    ? shapeOfArray.Rank : throw new ArgumentException("Expected an array type.");
                return true;
            case "System.IntPtr System.RuntimeTypeHandle::GetDeclaringTypeHandle(System.IntPtr)":
                var nested = (TypeReference)((VmPointer)args[0]!).Owner;
                var enclosing = nested.GetElementType().DeclaringType;
                result = enclosing == null ? (object)(nint)0 : Handle(Vm.ResolveType(enclosing, GenericContext.Empty));
                return true;
            case "System.Reflection.RuntimeAssembly System.RuntimeTypeHandle::GetAssemblyIfExists(System.RuntimeType)":
                var assemblyOwner = (TypeReference)((VmPointer)Field(args[0], "m_handle")!).Owner;
                var assembly = (Vm.FindGuestType(assemblyOwner.GetElementType())?.Module ?? assemblyOwner.Module).Assembly;
                result = AssemblyFor(assembly);
                return true;
            case "System.Reflection.RuntimeModule System.RuntimeTypeHandle::GetModuleIfExists(System.RuntimeType)":
                var requested = (TypeReference)((VmPointer)Field(args[0], "m_handle")!).Owner;
                var module = Vm.FindGuestType(requested.GetElementType())?.Module ?? requested.Module;
                result = ModuleFor(module);
                return true;
            case "System.Void System.RuntimeTypeHandle::ConstructName(System.Runtime.CompilerServices.QCallTypeHandle,System.TypeNameFormatFlags,System.Runtime.CompilerServices.StringHandleOnStack)":
                var named = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                int format = Convert.ToInt32(((GuestEnum)args[1]!).Value);
                ((VmReference)Field(args[2], "_ptr")!).Value = format switch
                {
                    0 => named.Name,
                    1 or 3 when named is not TypeSpecification => named.FullName.Replace('/', '+'),
                    7 when named is TypeDefinition => named.FullName.Replace('/', '+') + ", " + named.Module.Assembly.Name.FullName,
                    _ => throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"unsupported type name formatting flags {format}")
                };
                return true;
            default: return false;
        }
    }
}
