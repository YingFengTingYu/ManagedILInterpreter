using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    // CoreLib transports typed references as byte refs. Only the typed target can
    // be accessed when the original slot contains a managed reference.
    private sealed class OpaqueByteRef(VmReference source, TypeReference bytes) : VmReference(
        () => throw new VmFaultException("Cannot read a managed reference as bytes."),
        _ => throw new VmFaultException("Cannot overwrite a managed reference as bytes."),
        bytes, source, readOnly: source.IsReadOnly)
    {
        internal VmReference Source => source;
    }

    internal override VmReference? TypedAddress(VmPointer pointer, TypeReference type, bool readOnly)
    {
        if (pointer.Owner is VmMemoryBlock memory && !type.IsPrimitive && type is not (PointerType or ByReferenceType or FunctionPointerType))
        {
            if (type.IsValueType && Vm.FindGuestType(type) is { FullName: "System.ByReference" } storedType &&
                Vm.Assemblies.IsFrameworkImage(storedType.Module))
                return MemoryReferenceSlot(pointer, memory, type, readOnly, storedType.Fields.Single(f => !f.IsStatic));
            if (!type.IsValueType)
                return MemoryReferenceSlot(pointer, memory, type, readOnly);
        }
        if (pointer.Owner is not VmInlineBuffer { Element: ByReferenceType element } buffer ||
            Vm.FindGuestType(type) is not { FullName: "System.ByReference" } wrapper ||
            !Vm.Assemblies.IsFrameworkImage(wrapper.Module)) return null;

        var field = wrapper.Fields.Single(f => !f.IsStatic);
        if (ManagedVm.TypeKey(field.FieldType) != ManagedVm.TypeKey(element) ||
            !pointer.CanAccess(PointerSize) || pointer.Offset % PointerSize != 0)
            throw new VmFaultException("Invalid guest byref buffer address.");
        var slot = buffer.Address((int)(pointer.Offset / PointerSize), readOnly || pointer.ReadOnly);
        return new VmReference(() =>
        {
            var value = new GuestObject(wrapper, true);
            value.Fields[field] = slot.Value;
            return value;
        }, value => slot.Value = Field(value, field.Name), type, buffer, slot.Location, readOnly: slot.IsReadOnly);
    }

    private VmReference MemoryReferenceSlot(VmPointer pointer, VmMemoryBlock block, TypeReference type, bool readOnly,
        FieldDefinition? wrapperField = null)
    {
        if (pointer.Offset % PointerSize != 0 || !pointer.CanAccess(PointerSize))
            throw new VmFaultException("Invalid managed reference slot in a guest buffer.");
        if (readOnly) pointer = pointer with { ReadOnly = true };
        int offset = checked((int)pointer.Offset);
        return new VmReference(() =>
        {
            block.TryReadNativeSlot<object>(offset, PointerSize, out var value);
            if (wrapperField == null)
            {
                if (value != null && !Vm.IsInstance(value, type, GenericContext.Empty))
                    throw new VmFaultException("Invalid type in a guest reference slot.");
                return value;
            }
            var wrapper = new GuestObject(type, true);
            wrapper.Fields[wrapperField] = value as VmReference;
            return wrapper;
        }, value =>
        {
            if (wrapperField == null && value != null && !Vm.IsInstance(value, type, GenericContext.Empty))
                throw new VmFaultException("Incompatible value for a guest reference slot.");
            object? stored = wrapperField == null ? value : Field(value, wrapperField.Name) as VmReference;
            pointer.Access(new byte[PointerSize], write: true);
            if (stored != null) block.RememberNativeSlot(offset, PointerSize, stored);
        }, type, block, offset, () => pointer, pointer.ReadOnly);
    }

    private VmReference ReflectedArgument(MethodDefinition service, object? address, int index)
    {
        if (address is VmReference { ElementType: { } type } incoming &&
            Vm.InlineShape(type) is { Element: ByReferenceType })
            address = Vm.AsPointer(incoming);

        if (address is VmPointer { Owner: VmInlineBuffer { Element: ByReferenceType } buffer } pointer &&
            pointer.Offset % PointerSize == 0 && pointer.CanAccess(checked((index + 1L) * PointerSize)) &&
            buffer.Address(checked((int)(pointer.Offset / PointerSize) + index), readOnly: true).Value is VmReference slot)
            return RecoverTypedReference(slot);

        if (address is VmPointer { Owner: VmMemoryBlock memory } native &&
            native.Offset % PointerSize == 0 && native.CanAccess(checked((index + 1L) * PointerSize)) &&
            memory.TryReadNativeSlot<VmReference>(checked((int)(native.Offset + (long)index * PointerSize)), PointerSize, out var byref))
            return RecoverTypedReference(byref!);

        if (index == 0 && address is VmReference { Value: VmReference direct })
            return RecoverTypedReference(direct);

        throw Vm.FrameworkFailure(service, IlExecutionKind.Unimplemented, "reflection argument buffer layout");
    }

    private VmReference RecoverTypedReference(VmReference slot) => slot switch
    {
        OpaqueByteRef opaque => opaque.Source,
        ArrayDataReference { Displacement: 0, Owner: Array storage } address when Vm.ArrayElementType(storage) is { } element =>
            address.Data.Address(element, address.Index, 0),
        _ => slot
    };

    private object? TransferableByteView(object? slot) =>
        slot is OpaqueByteRef { Source: { ElementType: { } type } source } &&
        !ManagedBcl.ContainsSpanReferences(Vm, type, 0) ? source : slot;

    private bool TryCopyManagedSlots(object?[] args)
    {
        if (args[0] is not VmReference destination || args[1] is not VmReference source ||
            source is not OpaqueByteRef && destination is not OpaqueByteRef)
            return false;
        var input = RecoverTypedReference(source);
        var output = RecoverTypedReference(destination);
        if (input.ElementType is not { } inputType || output.ElementType is not { } outputType ||
            ManagedVm.TypeKey(inputType) != ManagedVm.TypeKey(outputType) &&
                (inputType.IsValueType || outputType.IsValueType || !Vm.IsGuestAssignable(inputType, outputType)))
            return false;

        int bytes = checked((int)(nuint)args[2]!);
        int stride = Vm.SizeOf(inputType);
        if (bytes % stride != 0) return false;
        int count = bytes / stride;
        if (count == 0) return true;
        if (output.IsReadOnly) throw new VmFaultException("Cannot copy into a read-only managed address.");
        Vm.ChargeBlock(bytes);
        var read = SlotRange(input, inputType, count, stride);
        var write = SlotRange(output, outputType, count, stride);
        if (read == null || write == null) return false;
        var values = new object?[count];
        for (int i = 0; i < count; i++) values[i] = Vm.Copy(read(i).Value);
        for (int i = 0; i < count; i++) write(i).Value = Vm.ConvertValue(values[i], outputType, GenericContext.Empty);
        return true;
    }

    private Func<int, VmReference>? SlotRange(VmReference origin, TypeReference type, int count, int stride)
    {
        if (count == 1) return _ => origin;
        switch (origin)
        {
            case { Owner: Array array, Location: int index } when Vm.ArrayElementType(array) is { } actual &&
                index >= 0 && count <= array.Length - index:
                var storage = new ArrayData(Vm, array, actual);
                return i => storage.Address(type, index + i, 0);
            case { Owner: VmInlineBuffer inline, Location: int index } when index >= 0 && count <= inline.Length - index:
                return i => inline.Address(index + i, origin.IsReadOnly);
            case { Owner: VmMemoryBlock } when origin.Pointer is { } pointer && pointer.CanAccess((long)count * stride):
                return i => Vm.MemoryAddress(pointer.Add((long)i * stride), type, origin.IsReadOnly);
            default: return null;
        }
    }
}
