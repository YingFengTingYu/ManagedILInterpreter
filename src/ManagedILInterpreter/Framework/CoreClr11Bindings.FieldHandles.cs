using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private sealed record FieldTarget(FieldDefinition Definition, TypeReference Owner);
    private readonly Dictionary<nint, FieldTarget> fieldTargets = [];
    private readonly Dictionary<(FieldDefinition, string), nint> fieldHandles = [];

    private nint FieldHandle(FieldDefinition definition, TypeReference owner)
    {
        var key = (definition, ManagedVm.TypeKey(owner));
        if (!fieldHandles.TryGetValue(key, out nint handle))
        {
            handle = unchecked((nint)Vm.ReserveVirtualAddress(0));
            fieldHandles.Add(key, handle);
            fieldTargets.Add(handle, new(definition, owner));
        }
        return handle;
    }

    private FieldTarget ReflectedField(object? handle)
    {
        if (handle is GuestObject) handle = Field(handle, "m_handle");
        return handle switch
        {
            nint id when fieldTargets.TryGetValue(id, out var field) => field,
            VmPointer { Owner: FieldDefinition definition, Offset: 0 } => new(definition, definition.DeclaringType),
            _ => throw new VmFaultException("Invalid guest field handle.")
        };
    }

    private bool TryFieldHandle(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.Void System.RuntimeFieldHandle::<GetValue>g____PInvoke|30_0(System.IntPtr,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.QCallTypeHandle,System.Int32*,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var access = ReflectedField(args[0]);
                var site = new FieldReference(access.Definition.Name, access.Definition.FieldType, access.Owner);
                var receiver = ((VmReference)Field(args[1], "_ptr")!).Value;
                if (!access.Definition.IsStatic && !Vm.IsInstance(receiver, access.Owner, GenericContext.Empty))
                    throw new System.Reflection.TargetException("Invalid guest field receiver.");
                var content = Vm.ReadField(site, GenericContext.Empty, receiver);
                var fieldType = Vm.ResolveType(site.FieldType, GenericContext.For(access.Owner));
                ((VmReference)Field(args[5], "_ptr")!).Value = fieldType.IsValueType ? Vm.Box(content, fieldType) : content;
                ((VmReference)args[4]!).Value = 1;
                return true;
            case "System.Void System.RuntimeFieldHandle::<SetValue>g____PInvoke|34_0(System.IntPtr,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.QCallTypeHandle,System.Int32*)":
                var assignment = ReflectedField(args[0]);
                if (assignment.Definition.IsLiteral || assignment.Definition.IsStatic && assignment.Definition.IsInitOnly)
                    throw new FieldAccessException("Cannot write the guest field.");
                var assignSite = new FieldReference(assignment.Definition.Name, assignment.Definition.FieldType, assignment.Owner);
                var assignTarget = ((VmReference)Field(args[1], "_ptr")!).Value;
                if (!assignment.Definition.IsStatic && !Vm.IsInstance(assignTarget, assignment.Owner, GenericContext.Empty))
                    throw new System.Reflection.TargetException("Invalid guest field receiver.");
                var assigned = ((VmReference)Field(args[2], "_ptr")!).Value;
                Vm.WriteField(assignSite, GenericContext.Empty, assignTarget, assigned);
                if (Vm.Assemblies.IsFrameworkImage(assignment.Definition.Module)) InvalidateReflectionMemoization();
                ((VmReference)args[5]!).Value = 1;
                return true;
            case "System.Boolean System.RuntimeFieldHandle::IsFastPathSupported(System.Reflection.RtFieldInfo)":
                result = false; // Guest fields have typed storage rather than direct object offsets.
                return true;
            case "Interop/BOOL System.RuntimeTypeHandle::<GetFields>g____PInvoke|67_0(System.Runtime.CompilerServices.MethodTable*,System.IntPtr*,System.Int32*)":
                var owner = (TypeReference)((VmPointer)args[0]!).Owner;
                var filter = IlMachine.CallerSite(Vm, 2) is { Method.Name: "PopulateRtFields", Method.Parameters.Count: 3, Offset: 0x25 } fieldLoop
                    ? OrdinalMemberFilter(fieldLoop) : null;
                var fields = Vm.FindGuestType(owner)?.Fields.Where(f => !f.IsLiteral && (filter == null || f.Name == filter)).ToArray() ?? [];
                var length = (VmReference)args[2]!;
                int available = (int)length.Value!;
                length.Value = fields.Length;
                if (available >= fields.Length && fields.Length != 0)
                {
                    var buffer = Vm.AsPointer(args[1]);
                    for (int i = 0; i < fields.Length; i++)
                    {
                        Vm.Tick();
                        Vm.MemoryAddress(buffer.Add((long)i * PointerSize), method.Module.TypeSystem.IntPtr).Value = FieldHandle(fields[i], owner);
                    }
                }
                result = Vm.ConvertValue(available >= fields.Length ? 1 : 0, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Void* System.RuntimeFieldHandle::GetUtf8NameInternal(System.RuntimeFieldHandleInternal)":
                var namedField = ReflectedField(args[0]).Definition;
                result = MetadataName(namedField.Module, namedField.Name);
                return true;
            case "System.Reflection.FieldAttributes System.RuntimeFieldHandle::GetAttributes(System.RuntimeFieldHandleInternal)":
                result = Vm.ConvertValue((int)ReflectedField(args[0]).Definition.Attributes, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Int32 System.RuntimeFieldHandle::GetToken(System.IntPtr)":
                result = ReflectedField(args[0]).Definition.MetadataToken.ToInt32();
                return true;
            case "System.Runtime.CompilerServices.MethodTable* System.RuntimeFieldHandle::GetApproxDeclaringMethodTable(System.RuntimeFieldHandleInternal)":
                result = Handle(ReflectedField(args[0]).Owner);
                return true;
            case "System.RuntimeFieldHandleInternal System.RuntimeFieldHandle::GetStaticFieldForGenericType(System.RuntimeFieldHandleInternal,System.Runtime.CompilerServices.MethodTable*)":
                var definition = ReflectedField(args[0]).Definition;
                var genericOwner = (TypeReference)((VmPointer)args[1]!).Owner;
                if (!definition.IsStatic || Vm.FindGuestType(genericOwner) != definition.DeclaringType)
                    throw new VmFaultException("Invalid static field declaring type.");
                var value = new GuestObject(Vm.Assemblies.CoreType("System.RuntimeFieldHandleInternal"), true);
                value.Fields.Add(((TypeDefinition)value.Type).Fields.Single(f => f.Name == "m_handle"), FieldHandle(definition, genericOwner));
                result = value;
                return true;
            default: return false;
        }
    }
}
