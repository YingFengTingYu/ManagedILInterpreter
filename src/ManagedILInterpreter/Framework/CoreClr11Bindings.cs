using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings(ManagedVm vm) : CoreClrBindings(vm)
{
    // The pinned win-x64 image contains IL constants for this ABI, including array headers.
    internal override int PointerSize => 8;

    internal override string? Inspect(MethodDefinition method) =>
        method.DeclaringType.FullName == "System.IO.File" ? method.Name switch
        {
            "ReadAllText" when !Vm.Profile.PackageFileSystem => $"'{BindingSignature(method)}' requires the virtual package filesystem.",
            "WriteAllText" => $"'{BindingSignature(method)}' uses an unbound filesystem write backend.",
            _ => null
        } : null;

    internal override bool TryConstruct(TypeDefinition definition, MethodReference ctor, object?[] args, out object? result)
    {
        result = null;
        if (definition.FullName != "System.String" || definition.Module.Assembly.Name.Name != "System.Private.CoreLib") return false;
        var stub = Vm.FindMethod(ctor, definition)?.Method;
        if (stub is not { IsInternalCall: true }) return false;
        var signature = stub.Parameters.Select(p => ManagedVm.TypeKey(p.ParameterType));
        var factory = definition.Methods.SingleOrDefault(m => m.IsStatic && m.Name == "Ctor" && m.HasBody &&
            m.Parameters.Select(p => ManagedVm.TypeKey(p.ParameterType)).SequenceEqual(signature));
        if (factory == null) throw Vm.FrameworkFailure(stub, IlExecutionKind.Unimplemented, "string construction helper");
        Vm.Trace(IlExecutionKind.RuntimeBinding, stub, "dispatch to managed construction helper");
        result = Vm.PublishString(Vm.Call(factory, GenericContext.Empty, null, args));
        return true;
    }

    internal override void InitializeSession()
    {
        var setSwitch = Vm.Assemblies.CoreType("System.AppContext").Methods.Single(m => m.Name == "SetSwitch" && m.IsStatic && m.Parameters.Count == 2);
        Vm.Call(setSwitch, GenericContext.Empty, null, ["System.Diagnostics.Tracing.EventSource.IsSupported", false]);
        Vm.Call(setSwitch, GenericContext.Empty, null, ["System.Diagnostics.StackTrace.IsLineNumberSupported", false]);
        Vm.Call(setSwitch, GenericContext.Empty, null, ["System.Threading.ThreadPool.UseWindowsThreadPool", true]);
        Vm.Call(setSwitch, GenericContext.Empty, null, ["System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", false]);
    }

    private readonly Dictionary<string, GuestObject> runtimeTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VmPointer> handles = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, TypeReference> signatureTypes = [];
    private readonly Dictionary<MemberReference, string> bindingSignatures = new();
    private readonly Dictionary<MethodDefinition, bool> bindingCandidates = new();
    private readonly Dictionary<(ModuleDefinition Module, string Name), VmPointer> metadataNames = new();

    private string BindingSignature(MemberReference member)
    {
        if (!bindingSignatures.TryGetValue(member, out var signature))
        {
            // The pinned definitions are immutable. Cecil otherwise rebuilds the
            // name, declaring type and parameter signature for each lookup.
            bindingSignatures.Add(member, signature = member.FullName);
        }
        return signature;
    }

    private VmPointer MetadataName(ModuleDefinition module, string name)
    {
        var key = (module, name);
        if (!metadataNames.TryGetValue(key, out var pointer))
        {
            pointer = ManagedVm.MetadataPointer(System.Text.Encoding.UTF8.GetBytes(name + "\0"));
            metadataNames.Add(key, pointer);
        }
        return pointer;
    }

    private readonly Dictionary<ModuleDefinition, GuestObject> modules = [];
    private GuestObject? currentThread;
    private int lastSystemError;
    private int lastPInvokeError;
    private int nextHashCode;
    private sealed record IdentityHash(int Value);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, IdentityHash> identityHashes = new();
    private int[]? castCache;
    private sealed record ObjectHeader(object Owner) { internal readonly byte[] SyncBlock = new byte[sizeof(int)]; }
    private sealed record MethodTableAuxiliary(TypeReference Type);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, ObjectHeader> headers = new();
    private readonly Dictionary<AssemblyDefinition, GuestObject> reflectedAssemblies = [];

    private VmPointer RawData(object owner)
    {
        var header = headers.GetValue(owner, key => new ObjectHeader(key));
        var sync = header.SyncBlock;
        var array = owner as Array;
        var element = array == null ? null : Vm.ArrayElementType(array);
        var data = element is { IsValueType: true } && !ManagedBcl.ContainsSpanReferences(Vm, element, 0)
            ? Vm.ArrayPointer(array!, element, 0) : null;
        VmPointer? payload = null;
        if (owner is GuestEnum enumeration)
        {
            var storage = enumeration.Definition.Fields.Single(f => f.Name == "value__").FieldType;
            payload = Vm.AsPointer(Vm.Unbox(enumeration, storage, GenericContext.Empty).Typed(storage));
        }
        int rawStart = 2 * PointerSize;
        int arrayStart = rawStart + PointerSize;
        int syncStart = rawStart - PointerSize - sizeof(int);
        int length = array != null && element != null ? checked(arrayStart + array.Length * Vm.SizeOf(element)) : checked(rawStart + (payload?.Length ?? 0));
        return new VmPointer(header, rawStart, length, (offset, bytes, write) =>
        {
            if (payload != null && offset >= rawStart)
            {
                payload.Add(offset - rawStart).Access(bytes, write);
                return;
            }
            if (data != null && offset >= arrayStart)
            {
                data.Add(offset - arrayStart).Access(bytes, write);
                return;
            }
            if (offset < syncStart || offset + bytes.Length > syncStart + sizeof(int))
                throw new VmFaultException("Unimplemented raw guest object layout outside the sync block.");
            if (write) bytes.CopyTo(sync, offset - syncStart);
            else sync.AsSpan(offset - syncStart, bytes.Length).CopyTo(bytes);
        }) { Alignment = 8 };
    }


    private bool TryCopyRawArray(object?[] args)
    {
        if (args[0] is not VmReference { Owner: ObjectHeader { Owner: Array destination } } dst ||
            args[1] is not VmReference { Owner: ObjectHeader { Owner: Array source } } src) return false;
        var element = Vm.ArrayElementType(source);
        if (element == null || Vm.ArrayElementType(destination) is not { } target || ManagedVm.TypeKey(element) != ManagedVm.TypeKey(target))
            throw new VmFaultException("Incompatible guest array layout.");
        int bytes = checked((int)(nuint)args[2]!);
        Vm.ChargeBlock(bytes);
        var a = Vm.AsPointer(src);
        var b = Vm.AsPointer(dst);
        int start = 3 * PointerSize;
        int skip = checked((int)Math.Max(0, start - a.Offset));
        if (a.Offset != b.Offset || a.Offset < start - PointerSize || skip > bytes || !a.CanAccess(bytes) || !b.CanAccess(bytes))
            throw new VmFaultException("Invalid raw copy of guest array storage.");
        if (skip != 0 && destination.Length != source.Length)
            throw new VmFaultException("Incompatible array length fields.");
        int stride = Vm.SizeOf(element);
        long offset = a.Offset + skip - start;
        if (offset % stride != 0 || (bytes - skip) % stride != 0)
            throw new VmFaultException("Partial element in raw array copy.");
        int first = checked((int)(offset / stride));
        int count = (bytes - skip) / stride;
        if (!element.IsValueType) Array.Copy(source, first, destination, first, count);
        else for (int i = first; i < first + count; i++) destination.SetValue(Vm.Copy(source.GetValue(i)), i);
        return true;
    }

    private static object? Field(object? instance, string name)
    {
        if (instance is GuestObject value)
            foreach (var (field, contents) in value.Fields)
                if (field.Name == name) return contents;
        throw new VmFaultException($"Invalid runtime argument field '{name}'.");
    }

    private GuestObject RuntimeType(TypeReference type)
    {
        var key = RuntimeKey(type);
        if (runtimeTypes.TryGetValue(key, out var result)) return result;
        var definition = Vm.Assemblies.CoreType("System.RuntimeType");
        result = new GuestObject(definition, false);
        result.Fields.Add(definition.Fields.Single(f => f.Name == "m_handle"), Handle(type));
        runtimeTypes.Add(key, result);
        return result;
    }

    private static string RuntimeKey(TypeReference type) => type is GenericParameter p && p.Owner is MemberReference owner
        ? owner.Module.Mvid.ToString() + ":" + owner.MetadataToken.ToInt32() + ":" + ManagedVm.TypeKey(p) : ManagedVm.TypeKey(type);

    private VmPointer Handle(TypeReference type)
    {
        string key = RuntimeKey(type);
        if (!handles.TryGetValue(key, out var handle))
        {
            var header = new byte[8];
            bool primitiveStorage = type.IsPrimitive || type.IsValueType && Vm.FindGuestType(type) is { IsEnum: true };
            uint flags = primitiveStorage ? 0x60000u : type.IsValueType ? 0x40000u : 0;
            if (type is GenericInstanceType) flags |= 0x10;
            else if (type.HasGenericParameters) flags |= 0x30;
            if (type is TypeDefinition { IsInterface: true } || type.GetElementType() is TypeDefinition { IsInterface: true })
                flags |= 0xc0000;
            if (type is ArrayType array)
            {
                int stride = array.ElementType.IsValueType ? Vm.SizeOf(array.ElementType) : PointerSize;
                flags = 0x80080000u | checked((ushort)stride);
                if (ManagedBcl.ContainsSpanReferences(Vm, array.ElementType, 0)) flags |= 0x01000000;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(3 * PointerSize + (array.IsVector ? 0 : 8 * array.Rank)));
            }
            else if (type.MetadataType == MetadataType.String) flags = 0x80000002;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, flags);
            // Only the implemented prefix is addressable. No native pointer enters guest memory.
            handle = new VmPointer(type, 0, header.Length, (offset, bytes, _) => header.AsSpan(offset, bytes.Length).CopyTo(bytes)) { Alignment = 8, SymbolicId = unchecked((nint)Vm.ReserveVirtualAddress(header.Length)), ReadOnly = true };
            handles.Add(key, handle);
            signatureTypes.Add(handle.SymbolicId!.Value, type);
        }
        return handle;
    }

    internal override object FieldToken(FieldDefinition field)
    {
        var stubType = Vm.Assemblies.CoreType("System.RuntimeFieldInfoStub");
        var stub = new GuestObject(stubType, false);
        stub.Fields.Add(stubType.Fields.Single(f => f.Name == "m_fieldHandle"),
            new VmPointer(field, 0, 0, (_, _, _) => throw new VmFaultException("Opaque field handle.")));
        var definition = Vm.Assemblies.CoreType("System.RuntimeFieldHandle");
        var handle = new GuestObject(definition, true);
        handle.Fields.Add(definition.Fields.Single(f => f.Name == "m_ptr"), stub);
        return handle;
    }

    internal override object TypeToken(TypeReference type)
    {
        var definition = Vm.Assemblies.CoreType("System.RuntimeTypeHandle");
        var handle = new GuestObject(definition, true);
        handle.Fields.Add(definition.Fields.Single(f => f.Name == "m_type"), RuntimeType(type));
        return handle;
    }

    private TypeReference[] ReadHandles(object? source, int count)
    {
        if (count == 0) return [];
        if (count is < 0 or > 1024) throw new VmFaultException("Invalid generic type handle count.");
        var arguments = new TypeReference[count];
        var nativeInt = Vm.Assemblies.CoreType("System.IntPtr");
        var buffer = source is VmReference { Owner: Array, Location: int } ? null : Vm.AsPointer(source);
        for (int i = 0; i < count; ++i)
        {
            var slot = source is VmReference { Owner: Array array, Location: int start } ? array.GetValue(checked(start + i)) :
                Vm.MemoryAddress(buffer!.Add(checked((long)i * PointerSize)), nativeInt).Value;
            arguments[i] = slot is VmPointer { Owner: TypeReference type } ? type : throw new VmFaultException("Invalid type handle.");
        }
        return arguments;
    }

    internal override bool TryReadField(FieldDefinition field, object? target, out object? result)
    {
        result = null;
        if (field.Module.Assembly.Name.Name != "System.Private.CoreLib") return false;
        if (target is VmReference reference) target = reference.Value;
        if (TryReadDelegateField(field, target, out result)) return true;
        switch (BindingSignature(field))
        {
            case "System.Runtime.CompilerServices.MethodTable* System.Runtime.CompilerServices.MethodTable::ParentMethodTable"
                    when target is VmPointer { Owner: TypeReference ownerType, Offset: 0 }:
                var parent = ownerType is ArrayType ? Vm.Assemblies.CoreType("System.Array") :
                    Vm.FindGuestType(ownerType)?.BaseType;
                result = parent == null ? (object)(nint)0 : Handle(Vm.ResolveType(parent, GenericContext.For(ownerType)));
                return true;
            case "System.Runtime.CompilerServices.MethodTableAuxiliaryData* System.Runtime.CompilerServices.MethodTable::AuxiliaryData"
                    when target is VmPointer { Owner: TypeReference auxiliaryType, Offset: 0 }:
                result = new VmPointer(new MethodTableAuxiliary(auxiliaryType), 0, 0,
                    (_, _, _) => throw new VmFaultException("Opaque method table auxiliary data."));
                return true;
            case "System.UInt32 System.Runtime.CompilerServices.MethodTable::BaseSize"
                    when target is VmPointer { Owner: TypeReference { IsValueType: true } layout, Offset: 0 } &&
                    IlMachine.CallerMethod(Vm, 0)?.Name == "GetNumInstanceFieldBytesIfContainsGCPointers":
                result = checked((uint)(2 * PointerSize + Vm.SizeOf(layout)));
                return true;
            case "System.UInt32 System.Runtime.CompilerServices.MethodTable::Flags"
                    when target is VmPointer { Owner: TypeReference { IsValueType: true } value, Offset: 0 } table &&
                    IlMachine.CallerMethod(Vm, 0)?.Name == "get_ContainsGCPointers":
                var prefix = new byte[sizeof(uint)];
                table.Access(prefix, false);
                uint flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(prefix);
                result = ManagedBcl.ContainsSpanReferences(Vm, value, 0) ? flags | 0x01000000u : flags;
                return true;
            case "System.Void* System.Runtime.CompilerServices.MethodTable::ElementType"
                    when target is VmPointer { Owner: ArrayType arrayType, Offset: 0 }:
                result = Handle(arrayType.ElementType);
                return true;
            case "System.UInt32 System.Runtime.CompilerServices.MethodTableAuxiliaryData::Flags"
                    when target is VmPointer { Owner: MethodTableAuxiliary, Offset: 0 }:
                result = 2u; // Known typed layout. Raw bitwise matching is unavailable.
                return true;
            case "System.Int32[] System.Runtime.CompilerServices.CastHelpers::s_table":
                if (castCache == null)
                {
                    // Two empty entries. On a miss the IL asks the VM for assignability.
                    castCache = (int[])Vm.NewArray(field.Module.TypeSystem.Int32, GenericContext.Empty, 18);
                    castCache[0] = 63;
                    castCache[1] = 1;
                }
                result = castCache; return true;
            case "System.Int32 System.Threading.ManagedThreadId::t_currentManagedThreadId":
                result = 1; return true;
            case "System.Boolean System.Reflection.Emit.AssemblyBuilder::t_allowDynamicCode"
                    when IlMachine.CallerMethod(Vm, 0)?.FullName == "System.Void System.Reflection.Emit.AssemblyBuilder::EnsureDynamicCodeSupported()" &&
                        IlMachine.CaptureFrames(Vm).Any(frame => frame.Method?.Module == field.Module &&
                            frame.Method.DeclaringType.FullName is "System.Reflection.Emit.DynamicMethod" or "System.Reflection.Emit.DynamicILGenerator"):
                // This runtime can interpret DynamicMethod bodies. JIT-oriented
                // feature detection still selects the managed fallback elsewhere.
                result = true;
                return true;
            case "System.UInt32 System.Runtime.CompilerServices.RawArrayData::Length" when target is GuestObject { FrameworkBase: Array array }:
                result = (uint)array.Length; return true;
            case "System.String System.String::Empty": result = string.Empty; return true;
            case "System.Int32 System.String::_stringLength" when target is string value: result = value.Length; return true;
            case "System.Char System.String::_firstChar" when target is string value:
                result = Vm.MemoryAddress(Vm.StringData(value), field.FieldType).Value;
                return true;
        }
        if (target is not VmPointer && field.DeclaringType.IsPrimitive && !field.IsStatic && field.FieldType.FullName == field.DeclaringType.FullName)
        {
            result = target ?? throw new NullReferenceException();
            return true;
        }
        return false;
    }

    internal override VmReference? FieldAddress(FieldDefinition field, object? target)
    {
        if (BindingSignature(field) == "System.IntPtr System.Runtime.CompilerServices.MethodTableAuxiliaryData::ExposedClassObjectRaw" &&
            target is VmPointer { Owner: MethodTableAuxiliary auxiliary, Offset: 0 })
            return new VmReference(() => RuntimeType(auxiliary.Type),
                _ => throw new VmFaultException("Read-only method table data."), field.FieldType, auxiliary, readOnly: true);

        if (field.Module.Assembly.Name.Name == "System.Private.CoreLib" &&
            BindingSignature(field) == "System.Byte System.Runtime.CompilerServices.RawArrayData::Data" &&
            target is GuestObject { FrameworkBase: Array array } && Vm.ArrayElementType(array) is { } element)
            return new ArrayData(Vm, array, element).Address(field.FieldType, 0, 0);
        if (field.Module.Assembly.Name.Name == "System.Private.CoreLib" &&
            BindingSignature(field) == "System.Byte System.Runtime.CompilerServices.RawData::Data" &&
            target is GuestObject { FrameworkBase: { } original })
        {
            var valueType = ManagedBcl.RuntimeTypeOf(Vm, field.Module, original);
            if (original is not GuestEnum && valueType is { IsValueType: true })
                return new OpaqueByteRef(Vm.Unbox(original, valueType, GenericContext.Empty).Typed(valueType), field.FieldType);
            return Vm.MemoryAddress(RawData(original), field.FieldType);
        }
        return field.Module.Assembly.Name.Name == "System.Private.CoreLib" &&
        BindingSignature(field) == "System.Char System.String::_firstChar" && target is string text
            ? Vm.MemoryAddress(Vm.StringData(text), field.FieldType) : null;
    }

    internal override bool TryCall(MethodDefinition method, GenericContext context, object? target, object?[] args, out object? result)
    {
        if (!bindingCandidates.TryGetValue(method, out bool hasCandidate))
        {
            // Classify definitions before looking at arguments. An intrinsic may use its IL fallback for one receiver.
            hasCandidate = !method.HasBody || method.IsInternalCall || method.IsPInvokeImpl ||
                method.CustomAttributes.Any(attribute => attribute.AttributeType.FullName is
                    "System.Runtime.CompilerServices.IntrinsicAttribute" or "System.Runtime.CompilerServices.UnsafeAccessorAttribute") ||
                method.Name == "get_IsSupported" && method.DeclaringType.FullName.StartsWith("System.Runtime.Intrinsics.", StringComparison.Ordinal) ||
                method.Name is ("GetRuntimeType" or "InternalAllocNoChecks" or "GetTypicalMethodDefinition" or "SleepInternal") &&
                BindingSignature(method) is (
                    "System.RuntimeType System.RuntimeTypeHandle::GetRuntimeType(System.Runtime.CompilerServices.MethodTable*)" or
                    "System.Object System.RuntimeTypeHandle::InternalAllocNoChecks(System.Runtime.CompilerServices.MethodTable*)" or
                    "System.IRuntimeMethodInfo System.RuntimeMethodHandle::GetTypicalMethodDefinition(System.IRuntimeMethodInfo)" or
                    "System.Void System.Threading.Thread::SleepInternal(System.Int32)");
            bindingCandidates.Add(method, hasCandidate);
        }

        if (hasCandidate) return TryRuntimeCall(method, context, target, args, out result);
        result = null;
        return false;
    }

    private bool TryRuntimeCall(MethodDefinition method, GenericContext context, object? target, object?[] args, out object? result)
    {
        result = null;
        if (TryUnsafeAccessor(method, args, out result)) return true;
        if (method.Module.Assembly.Name.Name == "System.Console")
        {
            switch (BindingSignature(method))
            {
                case "System.UInt32 Interop/Kernel32::GetConsoleCP()":
                case "System.UInt32 Interop/Kernel32::GetConsoleOutputCP()":
                    result = 65001u;
                    return true;
                case "System.IntPtr Interop/Kernel32::GetStdHandle(System.Int32)":
                    // CoreLib's console PAL selects Stream.Null when a handle is absent.
                    result = (nint)0;
                    return true;
                case "System.UInt32 Interop/Kernel32::<GetFileType>g____PInvoke|37_0(System.IntPtr)":
                    if (!Equals(args[0], (nint)0))
                        throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "no host console or file handles");
                    lastSystemError = 6;
                    result = 0u;
                    return true;
            }
        }
        if (method.Module.Assembly.Name.Name != "System.Private.CoreLib") return false;
        if (TryExceptionService(method, args, out result) || TryReflection(method, args, out result) || TryDependentHandle(method, args, out result) ||
            TryVirtualFiles(method, args, out result) || TryScheduling(method, args, out result) ||
            TryClockService(method, args, out result) || TryDelegateService(method, args, out result) ||
            TryDynamicMethodService(method, args, out result)) return true;
        if (method.Name == "get_IsSupported" && method.DeclaringType.FullName.StartsWith("System.Runtime.Intrinsics.", StringComparison.Ordinal) &&
            method.HasBody && method.Body.Instructions is [{ Operand: MethodReference recurse }, { OpCode.Code: Mono.Cecil.Cil.Code.Ret }] &&
            recurse.FullName == BindingSignature(method))
        {
            result = false;
            return true;
        }
        switch (BindingSignature(method))
        {
            case "System.UInt32 System.Numerics.BitOperations::RotateLeft(System.UInt32,System.Int32)":
                result = System.Numerics.BitOperations.RotateLeft((uint)args[0]!, (int)args[1]!);
                return true;
            case "System.UInt64 System.Numerics.BitOperations::RotateLeft(System.UInt64,System.Int32)":
                result = System.Numerics.BitOperations.RotateLeft((ulong)args[0]!, (int)args[1]!);
                return true;
            case "System.Int32 System.String::get_Length()":
                result = ((string)target!).Length;
                return true;
            case "System.Boolean System.String::Equals(System.String)":
                if (target == null && args[0] != null) throw new NullReferenceException();
                result = Vm.GuestStringsEqual((string?)target, (string?)args[0]);
                return true;
            case "System.Boolean System.String::Equals(System.String,System.String)":
                result = Vm.GuestStringsEqual((string?)args[0], (string?)args[1]);
                return true;
            case "System.Int32 Interop/NtDll::RtlGetVersion(Interop/NtDll/RTL_OSVERSIONINFOEX*)":
                if (args[0] is not VmReference { Value: GuestObject versionInfo } outputVersion)
                    throw new VmFaultException("Expected a guest OS version buffer.");
                // A constant guest Windows platform descriptor, independent of the host OS.
                var versionType = (TypeDefinition)versionInfo.Type;
                versionInfo.Fields[versionType.Fields.Single(f => f.Name == "dwMajorVersion")] = 10u;
                versionInfo.Fields[versionType.Fields.Single(f => f.Name == "dwPlatformId")] = 2u;
                outputVersion.Value = versionInfo;
                result = 0;
                return true;
            case "System.Void System.GC::AllocateNewArray(System.IntPtr,System.Int32,System.GC/GC_ALLOC_FLAGS,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                if (args[0] is not VmPointer { Owner: ArrayType { IsVector: true } newVector, Offset: 0 })
                    throw new VmFaultException("Expected a guest vector type for array allocation.");
                int flags = Convert.ToInt32(((GuestEnum)args[2]!).Value);
                if ((flags & ~16) != 0) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"guest array allocation flags {flags}");
                ((VmReference)Field(args[3], "_ptr")!).Value = Vm.NewArray(newVector.ElementType, GenericContext.Empty, (int)args[1]!);
                return true;
            case "System.Void System.GC::GetMemoryInfo(System.GCMemoryInfoData,System.Int32)":
                var memoryInfo = (GuestObject)args[0]!;
                var memoryFields = ((TypeDefinition)memoryInfo.Type).Fields;
                // Only session-owned raw allocations contribute to this virtual pressure sample.
                memoryInfo.Fields[memoryFields.Single(f => f.Name == "_memoryLoadBytes")] = (long)Vm.RawHeapBytes;
                memoryInfo.Fields[memoryFields.Single(f => f.Name == "_totalAvailableMemoryBytes")] = (long)ManagedVm.RawHeapLimit;
                memoryInfo.Fields[memoryFields.Single(f => f.Name == "_highMemoryLoadThresholdBytes")] = (long)ManagedVm.RawHeapLimit;
                return true;
            case "System.ValueType/ValueTypeHashCodeStrategy System.ValueType::<GetHashCodeStrategy>g____PInvoke|5_0(System.Runtime.CompilerServices.MethodTable*,System.Runtime.CompilerServices.ObjectHandleOnStack,System.UInt32*,System.UInt32*,System.Runtime.CompilerServices.MethodTable**)":
                result = ValueHashStrategy(method, args);
                return true;
            case "System.Int32 System.RuntimeFieldHandle::<GetRVAFieldInfo>g____PInvoke|24_0(System.RuntimeFieldHandleInternal,System.Void**,System.UInt32*)":
                var field = (FieldDefinition)((VmPointer)Field(args[0], "m_handle")!).Owner;
                if (field.RVA == 0) { result = 0; return true; }
                var rva = Vm.RvaFieldView(field);
                ((VmReference)args[1]!).Value = rva with { Alignment = 1 << Math.Min(3, System.Numerics.BitOperations.TrailingZeroCount((uint)field.RVA)) };
                ((VmReference)args[2]!).Value = (uint)rva.Length;
                result = 1;
                return true;
            case "Interop/BCrypt/NTSTATUS Interop/BCrypt::BCryptGenRandom(System.IntPtr,System.Byte*,System.Int32,System.Int32)":
                if (Vm.Profile.FillRandomBytes == null)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "entropy provider required");
                if (!Equals(args[0], (nint)0) || !Equals(args[3], 2))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "unsupported random provider or flags");
                int byteCount = (int)args[2]!;
                if ((uint)byteCount > ManagedVm.MaxBlockBytes) throw new VmLimitException("Entropy request exceeds guest budget.");
                var buffer = new byte[byteCount];
                var address = Vm.AsPointer(args[1]);
                if (!address.CanAccess(byteCount) || address.ReadOnly) throw new VmFaultException("Invalid entropy destination.");
                Vm.ChargeBlock(byteCount);
                Vm.Profile.FillRandomBytes(buffer);
                address.Access(buffer, true);
                result = Vm.ConvertValue(0, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Boolean System.Runtime.CompilerServices.RuntimeHelpers::TryEnsureSufficientExecutionStack()":
                result = Vm.HasExecutionStack;
                return true;
            case "System.Void System.Threading.Thread::FastPollGC()":
                // Guest references are ordinary managed roots and the interpreter itself reaches host GC safepoints.
                Vm.Tick();
                return true;
            case "System.Void* Interop/Ucrtbase::_aligned_malloc(System.UIntPtr,System.UIntPtr)":
                int alignment = checked((int)(nuint)args[1]!);
                if (!System.Numerics.BitOperations.IsPow2(alignment)) throw new ArgumentOutOfRangeException("alignment");
                var aligned = Vm.AllocateHeap(checked((long)(nuint)args[0]!), false);
                ((VmMemoryBlock)aligned.Owner).Alignment = Math.Max(aligned.Alignment, alignment);
                result = ((VmMemoryBlock)aligned.Owner).Pointer;
                return true;
            case "System.IntPtr Interop/Ole32::CoTaskMemAlloc(System.UIntPtr)":
                result = Vm.AllocateHeap(checked((long)(nuint)args[0]!), coTask: true);
                return true;
            case "System.IntPtr Interop/Kernel32::LocalAlloc(System.UInt32,System.UIntPtr)":
                if ((uint)args[0]! is not (0 or 64))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "movable local allocations");
                result = Vm.AllocateHeap(checked((long)(nuint)args[1]!), coTask: false);
                return true;
            case "System.IntPtr Interop/Kernel32::LocalFree(System.IntPtr)":
                if (!Equals(args[0], (nint)0) && args[0] != null)
                    Vm.FreeHeap(args[0] is nint localAddress ? Vm.AsPointer(localAddress) : args[0], coTask: false);
                result = (nint)0;
                return true;
            case "System.Void Interop/Ole32::CoTaskMemFree(System.IntPtr)":
                if (!Equals(args[0], (nint)0) && args[0] != null)
                    Vm.FreeHeap(args[0] is nint heapAddress ? Vm.AsPointer(heapAddress) : args[0], coTask: true);
                return true;
            case "System.Void Interop/Ucrtbase::_aligned_free(System.Void*)":
                if (args[0] is VmPointer allocation) Vm.FreeHeap(allocation, false);
                else if (!Equals(args[0], (nint)0) && args[0] != null) throw new VmFaultException("Invalid guest allocation.");
                return true;
            case "System.UInt32 Interop/NtDll::NtQuerySystemInformation(System.Int32,System.Void*,System.UInt32,System.UInt32*)":
                // Do not query the host. The guest has no leap-second service.
                if (!Equals(args[0], 206)) throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "guest system information class is not available");
                result = 0xc0000003u; // STATUS_INVALID_INFO_CLASS
                return true;
            case "System.UInt32 Interop/Advapi32::EventRegister(System.Guid*,method System.Void *(System.Guid*,System.Int32,System.Byte,System.Int64,System.Int64,Interop/Advapi32/EVENT_FILTER_DESCRIPTOR*,System.Void*),System.Void*,System.Int64*)":
                // Return the Windows ABI's access-denied result without registering a provider.
                ((VmReference)args[3]!).Value = 0L;
                Vm.Trace(IlExecutionKind.Denied, method, "Host ETW registration is disabled.");
                result = 5u;
                return true;
            case "TTo System.Runtime.CompilerServices.Unsafe::BitCast(TFrom)":
                return TryBitCastWithReferences(context.Methods[0], context.Methods[1], args[0], out result);
            case "System.Boolean System.Runtime.CompilerServices.RuntimeHelpers::IsBitwiseEquatable()":
                var equatable = context.Methods.Single();
                result = equatable.MetadataType is MetadataType.Char or MetadataType.Byte or MetadataType.SByte or
                    MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32 or
                    MetadataType.Int64 or MetadataType.UInt64 or MetadataType.IntPtr or MetadataType.UIntPtr ||
                    Vm.FindGuestType(equatable)?.IsEnum == true;
                return true;
            case "System.UInt32 System.Runtime.CompilerServices.MethodTable::GetNumInstanceFieldBytes()":
                if (target is not VmPointer { Owner: TypeReference { IsValueType: true } valueStorage })
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "reference instance layout");
                result = (uint)Vm.SizeOf(valueStorage);
                return true;
            case "System.Object System.RuntimeTypeHandle::InternalAllocNoChecks_FastPath(System.Runtime.CompilerServices.MethodTable*)":
                if (args[0] is not VmPointer { Offset: 0, Owner: TypeReference { IsValueType: true } allocationType } ||
                    allocationType.ContainsGenericParameter || ManagedVm.NullableElement(allocationType) != null ||
                    ManagedBcl.IsByRefLike(Vm, allocationType))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "unallocated value type");
                result = Vm.Box(Vm.Default(allocationType, GenericContext.Empty), allocationType);
                return true;
            case "T& System.Runtime.InteropServices.MemoryMarshal::GetArrayDataReference(T[])":
            case "System.Byte& System.Runtime.InteropServices.MemoryMarshal::GetArrayDataReference(System.Array)":
                if (args[0] == null) throw new NullReferenceException();
                var storageArray = (Array)args[0]!;
                var actual = Vm.ArrayElementType(storageArray) ?? throw new VmFaultException("Missing guest array type.");
                var viewType = context.Methods.Count == 0 ? method.Module.TypeSystem.Byte : context.Methods[0];
                result = new ArrayData(Vm, storageArray, actual).Address(viewType, 0, 0);
                return true;
            case "System.Void System.Runtime.CompilerServices.Unsafe::SkipInit(T&)":
                // The intrinsic suppresses a store into the caller's slot.
                return true;
            case "System.Void System.Threading.Interlocked::MemoryBarrier()":
                // Session execution is serialized. A barrier preserves guest program order.
                return true;
            case "System.Int32 System.Threading.Interlocked::ExchangeAdd(System.Int32&,System.Int32)":
                var counter = (VmReference)args[0]!;
                result = counter.Value;
                counter.Value = unchecked((int)result! + (int)args[1]!);
                return true;
            case "System.Boolean System.Numerics.Vector::get_IsHardwareAccelerated()":
            case "System.Boolean System.Runtime.Intrinsics.X86.Sse2/X64::get_IsSupported()":
            case "System.Boolean System.Runtime.Intrinsics.X86.Sse2::get_IsSupported()":
            case "System.Boolean System.Runtime.Intrinsics.X86.Sse::get_IsSupported()":
            case "System.Boolean System.Runtime.Intrinsics.X86.Avx2::get_IsSupported()":
            case "System.Boolean System.Runtime.Intrinsics.X86.Avx::get_IsSupported()":
            case "System.Boolean System.Runtime.Intrinsics.Arm.AdvSimd::get_IsSupported()":
                result = false; return true;
            case "System.Int32 System.Runtime.CompilerServices.RuntimeHelpers::TryGetHashCode(System.Object)":
                result = args[0] != null && identityHashes.TryGetValue(args[0]!, out var entry) ? entry.Value : 0;
                return true;
            case "System.Int32 System.Runtime.CompilerServices.RuntimeHelpers::GetHashCodeSlow(System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var hashTarget = ((VmReference)Field(args[0], "_ptr")!).Value ?? throw new NullReferenceException();
                result = identityHashes.GetValue(hashTarget, _ => new IdentityHash(checked(++nextHashCode))).Value;
                return true;
            case "System.Int32 System.Reflection.Metadata.MetadataUpdater::<IsApplyUpdateSupported>g____PInvoke|1_0()":
                result = 0; // Loaded guest metadata is immutable.
                return true;
            case "Interop/BOOL Interop/Kernel32::GetUserPreferredUILanguages(System.UInt32,System.UInt32*,System.Char*,System.UInt32*)":
                // No per-user language list is installed. CultureInfo uses the guest default culture.
                lastSystemError = 1168;
                result = Vm.ConvertValue(0, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Int32 Interop/Globalization::LoadICU()":
                // This runtime pack targets Windows. The virtual environment has no ICU installation.
                result = 0;
                return true;
            case "System.Int32 Interop/Kernel32::<LCMapStringEx>g____PInvoke|27_0(System.UInt16*,System.UInt32,System.Char*,System.Int32,System.Void*,System.Int32,System.Void*,System.Void*,System.IntPtr)":
                result = MapLocaleString(method, args);
                return true;
            case "System.Int32 Interop/Kernel32::CompareStringEx(System.Char*,System.UInt32,System.Char*,System.Int32,System.Char*,System.Int32,System.Void*,System.Void*,System.IntPtr)":
                result = CompareLocaleStrings(method, args);
                return true;
            case "System.Int32 Interop/Kernel32::<GetLocaleInfoEx>g____PInvoke|34_0(System.UInt16*,System.UInt32,System.Void*,System.Int32)":
                result = LocaleInfo(method, args);
                return true;
            case "System.Int32 Interop/Kernel32::<ResolveLocaleName>g____PInvoke|45_0(System.UInt16*,System.Char*,System.Int32)":
                var specific = (string)LocaleTable("GetSpecificCultureName", ReadLocaleName(args[0]))!;
                result = string.IsNullOrEmpty(specific) ? 0 : WriteLocaleName(specific, args[1], (int)args[2]!);
                return true;
            case "System.UInt32 Interop/Kernel32::<GetEnvironmentVariable>g____PInvoke|317_0(System.UInt16*,System.Char*,System.UInt32)":
                // Guest processes start with an empty environment.
                lastSystemError = 203; // ERROR_ENVVAR_NOT_FOUND
                result = 0u;
                return true;
            case "System.Boolean System.Threading.Volatile::Read(System.Boolean&)":
            case "System.Byte System.Threading.Volatile::Read(System.Byte&)":
            case "System.Double System.Threading.Volatile::Read(System.Double&)":
            case "System.Int16 System.Threading.Volatile::Read(System.Int16&)":
            case "System.Int32 System.Threading.Volatile::Read(System.Int32&)":
            case "System.Int64 System.Threading.Volatile::Read(System.Int64&)":
            case "System.IntPtr System.Threading.Volatile::Read(System.IntPtr&)":
            case "System.SByte System.Threading.Volatile::Read(System.SByte&)":
            case "System.Single System.Threading.Volatile::Read(System.Single&)":
            case "System.UInt16 System.Threading.Volatile::Read(System.UInt16&)":
            case "System.UInt32 System.Threading.Volatile::Read(System.UInt32&)":
            case "System.UInt64 System.Threading.Volatile::Read(System.UInt64&)":
            case "System.UIntPtr System.Threading.Volatile::Read(System.UIntPtr&)":
            case "T System.Threading.Volatile::Read(T&)":
                result = ((VmReference)args[0]!).Value;
                return true;
            case "System.Void System.Threading.Volatile::Write(System.Boolean&,System.Boolean)":
            case "System.Void System.Threading.Volatile::Write(System.Byte&,System.Byte)":
            case "System.Void System.Threading.Volatile::Write(System.Double&,System.Double)":
            case "System.Void System.Threading.Volatile::Write(System.Int16&,System.Int16)":
            case "System.Void System.Threading.Volatile::Write(System.Int32&,System.Int32)":
            case "System.Void System.Threading.Volatile::Write(System.Int64&,System.Int64)":
            case "System.Void System.Threading.Volatile::Write(System.IntPtr&,System.IntPtr)":
            case "System.Void System.Threading.Volatile::Write(System.SByte&,System.SByte)":
            case "System.Void System.Threading.Volatile::Write(System.Single&,System.Single)":
            case "System.Void System.Threading.Volatile::Write(System.UInt16&,System.UInt16)":
            case "System.Void System.Threading.Volatile::Write(System.UInt32&,System.UInt32)":
            case "System.Void System.Threading.Volatile::Write(System.UInt64&,System.UInt64)":
            case "System.Void System.Threading.Volatile::Write(System.UIntPtr&,System.UIntPtr)":
            case "System.Void System.Threading.Volatile::Write(T&,T)":
                ((VmReference)args[0]!).Value = args[1];
                return true;
            case "System.Void System.Runtime.InteropServices.Marshal::SetLastPInvokeError(System.Int32)":
                lastPInvokeError = (int)args[0]!; return true;
            case "System.Int32 System.Runtime.InteropServices.Marshal::<IsBuiltInComSupportedInternal>g____PInvoke|31_0()":
                result = 0; // Guest code has no COM runtime.
                return true;
            case "Interop/BOOL Interop/Kernel32::GetCPInfo(System.UInt32,Interop/Kernel32/CPINFO*)":
                if (args[1] is not VmReference { Value: GuestObject codePageInfo } codePageSlot)
                    throw new VmFaultException("Invalid guest code page buffer.");
                bool utf8 = (uint)args[0]! is 0 or 65001;
                if (utf8)
                {
                    codePageInfo.Fields[((TypeDefinition)codePageInfo.Type).Fields.Single(f => f.Name == "MaxCharSize")] = 4;
                    codePageSlot.Value = codePageInfo;
                }
                result = Vm.ConvertValue(utf8 ? 1 : 0, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Int32 System.Runtime.InteropServices.Marshal::GetLastPInvokeError()":
                result = lastPInvokeError; return true;
            case "System.Byte System.Threading.Interlocked::Exchange(System.Byte&,System.Byte)":
            case "System.Int32 System.Threading.Interlocked::Exchange(System.Int32&,System.Int32)":
            case "System.Int64 System.Threading.Interlocked::Exchange(System.Int64&,System.Int64)":
            case "System.IntPtr System.Threading.Interlocked::Exchange(System.IntPtr&,System.IntPtr)":
            case "System.Object System.Threading.Interlocked::Exchange(System.Object&,System.Object)":
                var exchange = (VmReference)args[0]!;
                result = exchange.Value;
                exchange.Value = args[1];
                return true;
            case "System.Void Interop/Kernel32::SetLastError(System.Int32)":
                lastSystemError = (int)args[0]!; return true;
            case "System.Int32 Interop/Kernel32::GetLastError()":
                result = lastSystemError; return true;
            case "System.Int32 System.Runtime.CompilerServices.CastHelpers::<IsInstanceOf_NoCacheLookup>g____PInvoke|4_0(System.Void*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                if (args[0] is not VmPointer { Owner: TypeReference castType, Offset: 0 } ||
                    Field(args[2], "_ptr") is not VmReference castSlot)
                    throw new VmFaultException("Invalid guest cast handle.");
                bool matches = castSlot.Value != null && Vm.IsInstance(castSlot.Value, castType, GenericContext.Empty);
                if (!matches && castSlot.Value != null && (int)args[1]! != 0)
                    throw new InvalidCastException($"Cannot cast the guest object to '{castType.FullName}'.");
                result = matches ? 1 : 0;
                return true;
            case "Interop/BOOL System.Runtime.CompilerServices.TypeHandle::CanCastTo_NoCacheLookup(System.Void*,System.Void*)":
                var from = (TypeReference)((VmPointer)args[0]!).Owner;
                var to = (TypeReference)((VmPointer)args[1]!).Owner;
                result = Vm.ConvertValue(Vm.IsGuestAssignable(from, to) ? 1 : 0, method.ReturnType, GenericContext.Empty);
                return true;
            case "T& System.Runtime.CompilerServices.Unsafe::AddByteOffset(T&,System.IntPtr)":
            case "T& System.Runtime.CompilerServices.Unsafe::AddByteOffset(T&,System.UIntPtr)":
                long distance = args[1] is nuint un ? checked((long)un) : (long)(nint)args[1]!;
                result = HashFieldAddress(args[0], distance, context.Methods[0]) ?? (args[0] is ArrayDataReference byteOffsetSource
                    ? byteOffsetSource.Data.AdvanceBytes(byteOffsetSource, context.Methods[0], distance)
                    : Vm.MemoryAddress(Vm.AsPointer(args[0]).Add(distance), context.Methods[0]));
                return true;
            case "System.Reflection.CorElementType System.Runtime.CompilerServices.MethodTable::GetPrimitiveCorElementType()":
                if (target is not VmPointer { Owner: TypeReference primitiveOwner, Offset: 0 })
                    throw new VmFaultException("Invalid primitive method table.");
                var scalarType = Vm.FindGuestType(primitiveOwner) is { IsEnum: true } enumDefinition
                    ? enumDefinition.Fields.Single(f => f.Name == "value__").FieldType : primitiveOwner;
                if (!scalarType.IsPrimitive) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"primitive classification for {scalarType.FullName}");
                result = Vm.ConvertValue((int)scalarType.MetadataType, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Int32 System.Runtime.CompilerServices.TypeHandle::GetCorElementType(System.Void*)":
                var classified = (TypeReference)((VmPointer)args[0]!).Owner;
                result = classified is ArrayType { IsVector: true } ? 0x1d : (int)classified.MetadataType;
                return true;
            case "System.Int32 System.Diagnostics.Debugger::IsManagedDebuggerAttached()":
                result = 0; return true;
            case "System.Boolean System.Runtime.Intrinsics.Vector128::get_IsHardwareAccelerated()":
            case "System.Boolean System.Runtime.Intrinsics.Vector256::get_IsHardwareAccelerated()":
            case "System.Boolean System.Runtime.Intrinsics.Vector512::get_IsHardwareAccelerated()":
            case "System.Boolean System.Runtime.Intrinsics.Vector64::get_IsHardwareAccelerated()":
                result = false; return true;
            case "System.Void System.Runtime.CompilerServices.RuntimeHelpers::RunClassConstructor(System.Runtime.CompilerServices.QCallTypeHandle)":
                Vm.RunClassConstructor((TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner);
                return true;
            case "System.Void System.RuntimeTypeHandle::GetInstantiation(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.ObjectHandleOnStack,Interop/BOOL)":
                var open = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                var arguments = open is GenericInstanceType generic ? generic.GenericArguments.ToArray() : open.GenericParameters.Cast<TypeReference>().ToArray();
                var types = Vm.NewArray(Vm.Assemblies.CoreType("System.RuntimeType"), GenericContext.Empty, arguments.Length);
                for (int i = 0; i < arguments.Length; ++i) types.SetValue(RuntimeType(arguments[i]), i);
                ((VmReference)Field(args[1], "_ptr")!).Value = types;
                return true;
            case "System.Void System.RuntimeTypeHandle::Instantiate(System.Runtime.CompilerServices.QCallTypeHandle,System.IntPtr*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
            case "System.Void System.RuntimeTypeHandle::CreateInstanceForAnotherGenericParameter(System.Runtime.CompilerServices.QCallTypeHandle,System.IntPtr*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var template = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                var typeArguments = ReadHandles(args[1], (int)args[2]!);
                var definition = Vm.FindGuestType(template.GetElementType())!;
                if (definition.GenericParameters.Count != typeArguments.Length) throw new ArgumentException("Wrong generic arity.");
                var constructed = new GenericInstanceType(definition);
                foreach (var argument in typeArguments) constructed.GenericArguments.Add(argument);
                ManagedBcl.ValidateConstraints(Vm, definition.GenericParameters, typeArguments, GenericContext.For(constructed));
                var destination = (VmReference)Field(args[3], "_ptr")!;
                if (method.Name == "Instantiate") destination.Value = RuntimeType(constructed);
                else
                {
                    var ctor = new MethodReference(".ctor", method.Module.TypeSystem.Void, constructed) { HasThis = true };
                    destination.Value = Vm.NewObject(ctor, GenericContext.Empty, []);
                }
                return true;
            case "System.Void System.Runtime.CompilerServices.Unsafe::WriteUnaligned(System.Void*,T)":
            case "System.Void System.Runtime.CompilerServices.Unsafe::WriteUnaligned(System.Byte&,T)":
                Vm.MemoryAddress(Vm.AsPointer(args[0]), context.Methods.Single()).Value = args[1];
                return true;
            case "T System.Runtime.CompilerServices.Unsafe::ReadUnaligned(System.Void*)":
            case "T System.Runtime.CompilerServices.Unsafe::ReadUnaligned(System.Byte&)":
                result = Vm.MemoryAddress(Vm.AsPointer(args[0]), context.Methods.Single()).Value;
                return true;
            case "System.Void* System.Runtime.CompilerServices.Unsafe::AsPointer(T&)":
                result = args[0];
                return true;
            case "System.Void System.Threading.Thread::GetCurrentThread(System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var threadType = Vm.Assemblies.CoreType("System.Threading.Thread");
                if (currentThread == null)
                {
                    currentThread = new GuestObject(threadType, false);
                    currentThread.Fields.Add(threadType.Fields.Single(f => f.Name == "_managedThreadId"), 1);
                    currentThread.Fields.Add(threadType.Fields.Single(f => f.Name == "_DONT_USE_InternalThread"), ThreadToken(currentThread));
                }
                ((VmReference)Field(args[0], "_ptr")!).Value = currentThread;
                return true;
            case "System.Void System.Threading.Thread::InternalFinalize()":
                if (target is not GuestObject finalizedThread || ReferenceEquals(finalizedThread, currentThread))
                    throw new VmFaultException("Expected a finalizable guest thread.");
                var threadHandle = method.DeclaringType.Fields.Single(f => f.Name == "_DONT_USE_InternalThread");
                // Scheduled worker continuations root the thread until completion.
                // The virtual thread owns no native handles or host thread.
                finalizedThread.Fields[threadHandle] = (nint)0;
                return true;
            case "System.IntPtr System.RuntimeTypeHandle::GetGCHandle(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.InteropServices.GCHandleType)":
            case "System.IntPtr System.Runtime.InteropServices.GCHandle::_InternalAlloc(System.Object,System.Runtime.InteropServices.GCHandleType)":
                var kind = Convert.ToInt32(((GuestEnum)args[1]!).Value);
                if (kind is < 0 or > 2) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"GC handle kind {kind}");
                bool typeHandle = method.DeclaringType.Name == "RuntimeTypeHandle";
                if (typeHandle && kind == 1 && IlMachine.CallerMethod(Vm, 1)?.FullName ==
                    "System.RuntimeType/RuntimeTypeCache System.RuntimeType::InitializeCache()")
                {
                    // This session roots its RuntimeType descriptors. Keep the private
                    // reflection cache alive with them independently of host GC frequency.
                    kind = 2;
                }
                result = Vm.AllocateRuntimeSlot(typeHandle ? null : args[0], kind, method.Module.TypeSystem.Object);
                return true;
            case "System.Boolean System.Runtime.InteropServices.GCHandle::_InternalFree(System.IntPtr)":
                result = Vm.FreeRuntimeSlot(args[0]);
                return true;
            case "System.Object System.Runtime.InteropServices.GCHandle::InternalCompareExchange(System.IntPtr,System.Object,System.Object)":
            case "System.IntPtr System.Threading.Interlocked::CompareExchange(System.IntPtr&,System.IntPtr,System.IntPtr)":
            case "System.Int32 System.Threading.Interlocked::CompareExchange(System.Int32*,System.Int32,System.Int32)":
            case "System.Int32 System.Threading.Interlocked::CompareExchange(System.Int32&,System.Int32,System.Int32)":
            case "System.Int64 System.Threading.Interlocked::CompareExchange(System.Int64&,System.Int64,System.Int64)":
            case "System.Object System.Threading.Interlocked::CompareExchange(System.Object&,System.Object,System.Object)":
                var location = args[0] as VmReference ?? Vm.MemoryAddress(Vm.AsPointer(args[0]), method.ReturnType);
                result = location.Value;
                if (ReferenceEquals(result, args[2]) || result is ValueType && result.Equals(args[2])) location.Value = args[1];
                return true;
            case "System.Runtime.CompilerServices.MethodTable* System.Runtime.CompilerServices.RuntimeHelpers::GetMethodTable(System.Object)":
                if (args[0] == null) throw new NullReferenceException();
                result = Handle(Vm.ResolveType(ManagedBcl.RuntimeTypeOf(Vm, method.Module, args[0])
                    ?? throw new VmFaultException("Unknown method table."), GenericContext.Empty));
                return true;
            case "T System.Runtime.CompilerServices.Unsafe::As(System.Object)":
                var view = context.Methods.Single();
                if (args[0] is Array storage && view.FullName == "System.Runtime.CompilerServices.RawArrayData")
                    result = new GuestObject(view, false) { FrameworkBase = storage };
                else if (args[0] != null && view.FullName == "System.Runtime.CompilerServices.RawData")
                    result = new GuestObject(view, false) { FrameworkBase = args[0] };
                else if (view.FullName == "System.RuntimeMethodInfoStub" && args[0] is GuestObject descriptor &&
                    descriptor.Type.FullName is "System.Reflection.RuntimeMethodInfo" or "System.Reflection.RuntimeConstructorInfo" &&
                    Vm.Assemblies.IsFrameworkImage(descriptor.Type.Module) && Field(descriptor, "m_handle") is VmPointer { Owner: MethodTarget } mt)
                {
                    var stub = new GuestObject(view, false);
                    stub.Fields[Vm.FindGuestType(view)!.Fields.Single(f => f.Name == "m_value")] = mt;
                    result = stub;
                }
                else if (args[0] == null || Vm.IsInstance(args[0], view, GenericContext.Empty)) result = args[0];
                else throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"unsupported guest layout view '{view}'");
                return true;
            case "System.Boolean System.Runtime.CompilerServices.Unsafe::AreSame(T&,T&)":
                if (args[0] is VmReference left && args[1] is VmReference right)
                    result = left.SameLocation(right) || Vm.SameByteAddress(left, right);
                else if (args[0] is VmPointer or VmReference && args[1] is VmPointer or VmReference)
                {
                    var first = Vm.AsPointer(args[0]);
                    var second = Vm.AsPointer(args[1]);
                    result = first.SameRegion(second) && first.Offset == second.Offset;
                }
                else result = Equals(args[0], args[1]);
                return true;
            case "System.IntPtr System.Runtime.CompilerServices.Unsafe::ByteOffset(T&,T&)":
                result = Vm.ByteOffset((VmReference)args[0]!, (VmReference)args[1]!, allowDisjointRegions: true);
                return true;
            case "System.Boolean System.Runtime.CompilerServices.Unsafe::IsAddressLessThan(T&,T&)":
                result = Vm.ByteOffset((VmReference)args[0]!, (VmReference)args[1]!) > 0;
                return true;
            case "System.Boolean System.Runtime.CompilerServices.Unsafe::IsAddressGreaterThan(T&,T&)":
                result = Vm.ByteOffset((VmReference)args[0]!, (VmReference)args[1]!) < 0;
                return true;
            case "T& System.Runtime.CompilerServices.Unsafe::AsRef(T&)":
                result = args[0]; return true;
            case "T& System.Runtime.CompilerServices.Unsafe::AsRef(System.Void*)":
                var elementType = context.Methods.Single();
                if (args[0] is VmReference addressSlot && addressSlot.ElementType is { } addressType &&
                    ManagedVm.TypeKey(addressType) == ManagedVm.TypeKey(elementType)) result = addressSlot;
                else if (args[0] != null && !Equals(args[0], (nint)0))
                    result = Vm.MemoryAddress(Vm.AsPointer(args[0]), elementType);
                return true;
            case "System.Void System.Runtime.GCFrameRegistration::RegisterForGCReporting(System.Runtime.GCFrameRegistration*)":
            case "System.Void System.Runtime.GCFrameRegistration::UnregisterForGCReporting(System.Runtime.GCFrameRegistration*)":
                if (args[0] is not VmReference { Value: GuestObject { Type.FullName: "System.Runtime.GCFrameRegistration" } })
                    throw new VmFaultException("Invalid guest GC frame.");
                // The bounded VM frame stores managed roots in typed slots.
                return true;
            case "System.String System.String::FastAllocateString(System.Runtime.CompilerServices.MethodTable*,System.IntPtr)":
                if (args[0] is not VmPointer { Owner: TypeReference { FullName: "System.String" } })
                    throw new VmFaultException("Expected a guest string method table.");
                int length = checked((int)(nint)args[1]!);
                if ((uint)length > ManagedVm.MaxBlockBytes / sizeof(char)) throw new VmLimitException("String allocation exceeds guest budget.");
                Vm.ChargeBlock(length);
                result = Vm.TrackConstructedString(new string('\0', length));
                return true;
            case "T& System.Runtime.CompilerServices.Unsafe::Subtract(T&,System.Int32)":
            case "T& System.Runtime.CompilerServices.Unsafe::Add(T&,System.Int32)":
            case "T& System.Runtime.CompilerServices.Unsafe::Add(T&,System.IntPtr)":
            case "T& System.Runtime.CompilerServices.Unsafe::Add(T&,System.UIntPtr)":
                var element = context.Methods.Single();
                var offset = args[1] switch { int i => i, nint n => checked((int)n), nuint n => checked((int)n), _ => throw new InvalidProgramException() };
                if (method.Name == "Subtract") offset = checked(-offset);
                if (offset == 0 && args[0] == null) return true;
                if (offset == 0 && args[0] is VmReference currentSlot &&
                    currentSlot.ElementType is { } slotElement && ManagedVm.TypeKey(element) == ManagedVm.TypeKey(slotElement))
                {
                    result = currentSlot;
                    return true;
                }
                if (args[0] is VmReference { Owner: VmInlineBuffer inline, Location: int index } inlineSlot &&
                    ManagedVm.TypeKey(element) == ManagedVm.TypeKey(inline.Element))
                {
                    result = inline.Address(checked(index + offset), inlineSlot.IsReadOnly, allowEnd: true);
                    return true;
                }
                result = args[0] is ArrayDataReference array
                    ? array.Data.Advance(array, element, offset)
                    : Vm.MemoryAddress(Vm.AsPointer(args[0]).Add(checked((long)offset * Vm.SizeOf(element))), element);
                return true;
            case "System.Boolean System.Runtime.CompilerServices.RuntimeHelpers::IsReferenceOrContainsReferences()":
                result = ManagedBcl.ContainsSpanReferences(Vm, context.Methods.Single(), 0);
                return true;
            case "TTo& System.Runtime.CompilerServices.Unsafe::As(TFrom&)":
                if (args[0] == null) return true;
                var fromType = context.Methods[0];
                var toType = context.Methods[1];
                if (args[0] is VmReference slot && ManagedVm.TypeKey(fromType) == ManagedVm.TypeKey(toType))
                { result = slot; return true; }
                if (args[0] is OpaqueByteRef erased && erased.Source.ElementType is { } originalType &&
                    ManagedVm.TypeKey(originalType) == ManagedVm.TypeKey(toType))
                { result = erased.Source; return true; }
                if (args[0] is VmReference inlineSource && Vm.InlineShape(fromType) is { } shape &&
                    ManagedVm.TypeKey(shape.Element) == ManagedVm.TypeKey(toType))
                {
                    result = new VmInlineBuffer(Vm, inlineSource, shape).Address(0);
                    return true;
                }
                if (args[0] is ArrayDataReference elementAddress)
                {
                    result = elementAddress.Data.Address(toType, elementAddress.Index, elementAddress.Displacement);
                    return true;
                }
                if (toType.MetadataType == MetadataType.Byte && args[0] is VmReference typedSource &&
                    ManagedBcl.ContainsSpanReferences(Vm, fromType, 0))
                { result = new OpaqueByteRef(typedSource, toType); return true; }
                if (!fromType.IsValueType && !toType.IsValueType && args[0] is VmReference objectSlot)
                {
                    result = new VmReference(() => objectSlot.Value, value =>
                    {
                        if (value != null && !Vm.IsInstance(value, fromType, GenericContext.Empty))
                            throw new VmFaultException("Incompatible reference stored through Unsafe.As.");
                        objectSlot.Value = value;
                    }, toType, objectSlot, readOnly: objectSlot.IsReadOnly);
                    return true;
                }
                if (args[0] is VmReference wrapper && ReferenceWrapperView(wrapper, fromType, toType) is { } refView)
                { result = refView; return true; }
                result = Vm.MemoryAddress(Vm.AsPointer(args[0]), toType);
                return true;
            case "System.Void System.Runtime.CompilerServices.RuntimeHelpers::AllocateUninitializedClone(System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var clone = (VmReference)Field(args[0], "_ptr")!;
                if (clone.Value is not Array original || Vm.ArrayElementType(original) is not { } originalElement)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "uninitialized clone for this object layout");
                clone.Value = Vm.NewArray(originalElement, GenericContext.Empty, original.Length);
                return true;
            case "System.Object System.Object::MemberwiseClone()" when target is GuestObject:
                // The intrinsic copies CLR object storage. Ordinary guest objects
                // keep typed field slots instead of a transferable object payload.
                result = Vm.ShallowClone(target);
                return true;
            case "System.Void System.Buffer::BulkMoveWithWriteBarrierInternal(System.Byte&,System.Byte&,System.UIntPtr)":
                if (TryCopyRawArray(args) || TryCopyManagedSlots(args)) return true;
                if (args[0] is not ArrayDataReference { Displacement: 0, Owner: Array dest } destinationRef ||
                    args[1] is not ArrayDataReference { Displacement: 0, Owner: Array source } sourceRef ||
                    Vm.ArrayElementType(dest) is not { } destinationElement || Vm.ArrayElementType(source) is not { } sourceElement ||
                    ManagedVm.TypeKey(sourceElement) != ManagedVm.TypeKey(destinationElement) &&
                    (sourceElement.IsValueType || destinationElement.IsValueType || !Vm.IsGuestAssignable(sourceElement, destinationElement)))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "bulk reference move requires compatible array storage");
                int total = checked((int)(nuint)args[2]!);
                int stride = Vm.SizeOf(destinationElement);
                if (total < 0 || total > ManagedVm.MaxBlockBytes || total % stride != 0)
                    throw new VmFaultException("Invalid bulk reference move size.");
                int elements = total / stride;
                if (elements > source.Length - sourceRef.Index || elements > dest.Length - destinationRef.Index)
                    throw new VmFaultException("Bulk reference move exceeds array bounds.");
                Vm.ChargeBlock(total);
                if (!destinationElement.IsValueType) Array.Copy(source, sourceRef.Index, dest, destinationRef.Index, elements);
                else
                {
                    var snapshot = new object?[elements];
                    for (int i = 0; i < elements; i++) snapshot[i] = Vm.Copy(source.GetValue(sourceRef.Index + i));
                    for (int i = 0; i < elements; i++) dest.SetValue(snapshot[i], destinationRef.Index + i);
                }
                return true;
            case "System.Void System.SpanHelpers::Memmove(System.Byte&,System.Byte&,System.UIntPtr)":
                if (TryCopyRawArray(args)) return true;
                goto case "System.Void System.Runtime.CompilerServices.Unsafe::CopyBlockUnaligned(System.Byte&,System.Byte&,System.UInt32)";
            case "System.Void System.Runtime.CompilerServices.Unsafe::CopyBlock(System.Byte&,System.Byte&,System.UInt32)":
            case "System.Void System.Runtime.CompilerServices.Unsafe::CopyBlock(System.Void*,System.Void*,System.UInt32)":
            case "System.Void System.Runtime.CompilerServices.Unsafe::CopyBlockUnaligned(System.Byte&,System.Byte&,System.UInt32)":
            case "System.Void System.Runtime.CompilerServices.Unsafe::CopyBlockUnaligned(System.Void*,System.Void*,System.UInt32)":
                int count = args[2] is uint bytesToCopy ? checked((int)bytesToCopy) : checked((int)(nuint)args[2]!);
                if (count > ManagedVm.MaxBlockBytes) throw new VmLimitException("Memory copy exceeds guest budget.");
                if (count == 0) return true;
                Vm.ChargeBlock(count);
                var bytes = new byte[count];
                Vm.AsPointer(TransferableByteView(args[1])).Access(bytes, false);
                Vm.AsPointer(TransferableByteView(args[0])).Access(bytes, true);
                return true;
            case "System.Int32 System.Environment::GetProcessorCount()":
                if (!Vm.Profile.SystemInformation && Vm.Profile.ProcessorCountProvider == null)
                {
                    result = 1; // The session scheduler has one logical processor.
                    return true;
                }
                if (!Vm.Profile.SystemInformation)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Denied, "SystemInformation permission required");
                result = Vm.Profile.ProcessorCountProvider?.Invoke() ?? Environment.ProcessorCount;
                return true;
            case "System.Type System.Object::GetType()":
                if (target == null) throw new NullReferenceException();
                var type = ManagedBcl.RuntimeTypeOf(Vm, method.Module, target)
                    ?? throw new VmFaultException("Unknown guest runtime type.");
                result = RuntimeType(Vm.ResolveType(type, GenericContext.Empty));
                return true;
        }
        return false;
    }
}
