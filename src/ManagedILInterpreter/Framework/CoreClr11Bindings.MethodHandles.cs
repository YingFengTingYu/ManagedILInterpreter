using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private sealed record MethodTarget(MethodDefinition Definition, TypeReference Owner, TypeReference[]? Arguments = null);
    private readonly Dictionary<(MethodDefinition Method, string Owner, string Arguments), VmPointer> methodHandles = [];

    private VmPointer MethodAddress(MethodDefinition definition, TypeReference owner, TypeReference[]? arguments)
    {
        var key = (definition, ManagedVm.TypeKey(owner), arguments == null ? "" : string.Join(";", arguments.Select(ManagedVm.TypeKey)));
        if (!methodHandles.TryGetValue(key, out var handle))
        {
            handle = new VmPointer(new MethodTarget(definition, owner, arguments), 0, 0, (_, _, _) => throw new VmFaultException("Opaque method handle."))
                { SymbolicId = unchecked((nint)Vm.ReserveVirtualAddress(0)), Alignment = 16 };
            methodHandles.Add(key, handle);
        }
        return handle;
    }

    private GuestObject MethodHandle(MethodDefinition definition, TypeReference owner, TypeReference[]? arguments = null)
    {
        var type = Vm.Assemblies.CoreType("System.RuntimeMethodHandleInternal");
        var value = new GuestObject(type, true);
        value.Fields.Add(type.Fields.Single(f => f.Name == "m_handle"), MethodAddress(definition, owner, arguments));
        return value;
    }

    private void InitializeSignature(MethodDefinition service, object?[] args)
    {
        var signature = (GuestObject)((VmReference)Field(args[0], "_ptr")!).Value!;
        var handle = (GuestObject)args[4]!;
        var owner = (TypeReference)((VmPointer)Field(Field(signature, "_declaringType"), "m_handle")!).Owner;
        var context = GenericContext.For(owner);
        IList<ParameterDefinition> inputs;
        TypeReference output;
        byte[] bytes;
        int convention;
        if (Equals(args[1], (nint)0) && Equals(args[2], 0) &&
            handle.Fields.Values.OfType<VmPointer>().SingleOrDefault()?.Owner is MethodTarget method)
        {
            var definition = method.Definition;
            context = context with { Methods = method.Arguments ?? definition.GenericParameters.Cast<TypeReference>().ToArray() };
            inputs = definition.Parameters;
            output = definition.ReturnType;
            convention = (definition.CallingConvention == MethodCallingConvention.VarArg ? 2 : 1) |
                (definition.HasThis ? 32 : 0) | (definition.ExplicitThis ? 64 : 0);
            bytes = Vm.Assemblies.ReadMetadata(definition.Module, reader =>
                reader.GetBlobBytes(reader.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(
                    checked((int)definition.MetadataToken.RID))).Signature));
        }
        else if (args[1] is VmPointer { Owner: byte[] blob, Offset: 0 } && Equals(args[2], blob.Length) &&
            propertySignatures.TryGetValue(blob, out var token) && Vm.FindGuestType(owner) is { } declaring && token.Module == declaring.Module &&
            declaring.Properties.FirstOrDefault(p => p.MetadataToken.ToInt32() == token.Token) is { } property)
        {
            bytes = blob;
            inputs = property.Parameters;
            output = property.PropertyType;
            convention = 1 | (property.HasThis ? 32 : 0);
        }
        else if (args[3] is GuestObject fieldHandle && Field(fieldHandle, "m_handle") is { } fieldValue &&
            !Equals(fieldValue, (nint)0))
        {
            var definition = ReflectedField(fieldHandle).Definition;
            inputs = [];
            output = definition.FieldType;
            convention = 6;
            bytes = Vm.Assemblies.ReadMetadata(definition.Module, reader =>
                reader.GetBlobBytes(reader.GetFieldDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.FieldDefinitionHandle(
                    checked((int)definition.MetadataToken.RID))).Signature));
        }
        else throw Vm.FrameworkFailure(service, IlExecutionKind.Unimplemented, "field or standalone signature");
        var parameters = Vm.NewArray(Vm.Assemblies.CoreType("System.RuntimeType"), GenericContext.Empty, inputs.Count);
        for (int i = 0; i < parameters.Length; i++)
            parameters.SetValue(RuntimeType(Vm.ResolveType(inputs[i].ParameterType, context)), i);
        void Set(string name, object? value) => signature.Fields[service.DeclaringType.Fields.Single(f => f.Name == name)] = value;
        Set("_arguments", parameters);
        Set("_returnTypeORfieldType", RuntimeType(Vm.ResolveType(output, context)));
        Set("_pMethod", handle);
        Set("_sig", ManagedVm.MetadataPointer(bytes) with { ReadOnly = true });
        Set("_csig", bytes.Length);
        Set("_managedCallingConventionAndArgIteratorFlags", convention);
    }

    private void InvokeReflectedMethod(MethodDefinition service, object?[] args)
    {
        var signature = ((VmReference)Field(args[2], "_ptr")!).Value;
        var method = (MethodTarget)((VmPointer)Field(Field(signature, "_pMethod"), "m_handle")!).Owner;
        var target = ((VmReference)Field(args[0], "_ptr")!).Value;
        if (method.Owner.ContainsGenericParameter || method.Definition.HasGenericParameters && method.Arguments == null)
            throw new InvalidOperationException("Reflected method has unbound generic parameters.");
        var site = ManagedBcl.MemberSite(method.Definition, method.Owner);
        var context = GenericContext.For(method.Owner);
        if (method.Arguments is { } methodArguments)
        {
            var closed = new GenericInstanceMethod(site);
            foreach (var argument in methodArguments) closed.GenericArguments.Add(argument);
            site = closed;
            context = context with { Methods = methodArguments };
        }
        var parameters = new object?[site.Parameters.Count];
        for (int i = 0; i < parameters.Length; i++)
        {
            var input = ReflectedArgument(service, args[1], i);
            parameters[i] = site.Parameters[i].ParameterType.IsByReference ? input : input.Value;
        }
        bool construct = Convert.ToInt32(((GuestEnum)args[3]!).Value) != 0;
        if (construct && !method.Definition.IsConstructor) throw new InvalidProgramException();
        if (!construct && !method.Definition.IsStatic && !Vm.IsInstance(target, method.Owner, GenericContext.Empty))
            throw new System.Reflection.TargetException("Invalid receiver for reflected call.");
        object? value = construct ? Vm.NewObject(site, GenericContext.Empty, parameters) :
            Vm.Call(site, GenericContext.Empty, target, parameters, method.Definition.IsVirtual, reflectedDefinition: method.Definition);
        var returns = Vm.ResolveType(site.ReturnType, context);
        if (!construct && returns.IsValueType && returns.MetadataType != MetadataType.Void) value = Vm.Box(value, returns);
        ((VmReference)Field(args[4], "_ptr")!).Value = value;
    }

    private readonly Dictionary<string, List<MethodTarget>> virtualSlots = [];

    private List<MethodTarget> Slots(TypeReference owner)
    {
        string key = ManagedVm.TypeKey(owner);
        if (virtualSlots.TryGetValue(key, out var existing)) return existing;
        var slots = new List<MethodTarget>();
        foreach (var (declaring, definition) in Vm.Ancestors(owner).Reverse())
        {
            foreach (var method in definition.Methods)
            {
                Vm.Tick();
                if (!method.IsVirtual || method.IsStatic && !definition.IsInterface || !method.IsNewSlot) continue;
                var effective = definition.IsInterface ? (Method: method, Type: declaring) : Vm.ResolveClosedDelegateMethod(method, declaring, owner);
                slots.Add(new(effective.Method, effective.Type));
            }
        }
        virtualSlots.Add(key, slots);
        return slots;
    }

    private bool TryMethodHandle(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.IRuntimeMethodInfo System.RuntimeMethodHandle::GetTypicalMethodDefinition(System.IRuntimeMethodInfo)":
                result = args[0];
                return true;
            case "System.Void System.RuntimeTypeHandle::VerifyInterfaceIsImplemented(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.QCallTypeHandle)":
                var instanceType = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                var contract = (TypeReference)((VmPointer)Field(args[1], "_handle")!).Owner;
                if (Vm.FindGuestType(contract) is not { IsInterface: true } || !Vm.IsGuestAssignable(instanceType, contract))
                    throw new ArgumentException("The type does not implement the supplied interface.");
                return true;
            case "System.Int32 System.RuntimeTypeHandle::GetNumVirtualsAndStaticVirtuals(System.Runtime.CompilerServices.QCallTypeHandle)":
                result = Slots((TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner).Count;
                return true;
            case "System.RuntimeMethodHandleInternal System.RuntimeTypeHandle::GetInterfaceMethodImplementation(System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.QCallTypeHandle,System.RuntimeMethodHandleInternal)":
                var implementing = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
                var interfaceType = (TypeReference)((VmPointer)Field(args[1], "_handle")!).Owner;
                var interfaceMethod = (MethodTarget)((VmPointer)Field(args[2], "m_handle")!).Owner;
                var implementation = interfaceMethod.Definition.IsStatic
                    ? Vm.StaticInterfaceTarget(interfaceMethod.Definition, interfaceType, implementing)
                    : Vm.ResolveInterfaceMappingSlot(interfaceMethod.Definition, interfaceType, implementing);
                result = implementation is { } found
                    ? MethodHandle(found.Method, found.Type, interfaceMethod.Arguments) : Vm.Default(method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Boolean System.RuntimeMethodHandle::IsCollectible(System.RuntimeMethodHandleInternal)":
                if (Field(args[0], "m_handle") is not VmPointer { Owner: MethodTarget, Offset: 0 })
                    throw new VmFaultException("Invalid guest method handle.");
                result = false;
                return true;
            case "System.Void System.RuntimeMethodHandle::InvokeMethod(System.Runtime.CompilerServices.ObjectHandleOnStack,System.Void**,System.Runtime.CompilerServices.ObjectHandleOnStack,Interop/BOOL,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                InvokeReflectedMethod(method, args);
                return true;
            case "System.Void System.Signature::Init(System.Runtime.CompilerServices.ObjectHandleOnStack,System.Void*,System.Int32,System.RuntimeFieldHandleInternal,System.RuntimeMethodHandleInternal)":
                InitializeSignature(method, args);
                return true;
            case "System.RuntimeMethodHandleInternal System.RuntimeTypeHandle::GetFirstIntroducedMethod(System.RuntimeType)":
                var owner = (TypeReference)((VmPointer)Field(args[0], "m_handle")!).Owner;
                var first = IntroducedMethods(owner, first: true).FirstOrDefault();
                result = first == null ? Vm.Default(method.ReturnType, GenericContext.Empty) : MethodHandle(first, owner);
                return true;
            case "System.Void System.RuntimeTypeHandle::GetNextIntroducedMethod(System.RuntimeMethodHandleInternal&)":
                var cursor = (VmReference)args[0]!;
                var current = (MethodTarget)((VmPointer)Field(cursor.Value, "m_handle")!).Owner;
                var next = NextIntroducedMethod(current);
                cursor.Value = next == null ? Vm.Default(Vm.Assemblies.CoreType("System.RuntimeMethodHandleInternal"), GenericContext.Empty) :
                    MethodHandle(next, current.Owner);
                return true;
            case "System.Int32 System.RuntimeTypeHandle::GetNumVirtuals(System.RuntimeType)":
                result = Slots((TypeReference)((VmPointer)Field(args[0], "m_handle")!).Owner).Count;
                return true;
            case "System.IntPtr System.RuntimeTypeHandle::GetMethodAt(System.Runtime.CompilerServices.MethodTable*,System.Int32)":
                var slot = Slots((TypeReference)((VmPointer)args[0]!).Owner)[(int)args[1]!];
                result = Field(MethodHandle(slot.Definition, slot.Owner), "m_handle");
                return true;
            case "System.RuntimeMethodHandleInternal System.RuntimeMethodHandle::GetStubIfNeededInternal(System.RuntimeMethodHandleInternal,System.RuntimeType)":
            case "System.RuntimeMethodHandleInternal System.RuntimeMethodHandle::GetMethodFromCanonical(System.RuntimeMethodHandleInternal,System.RuntimeType)":
            case "System.RuntimeMethodHandleInternal System.RuntimeMethodHandle::GetStubIfNeededSlow(System.RuntimeMethodHandleInternal,System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                var source = (MethodTarget)((VmPointer)Field(args[0], "m_handle")!).Owner;
                var closed = (TypeReference)((VmPointer)Field(args[1], args.Length == 3 ? "_handle" : "m_handle")!).Owner;
                if (Vm.FindGuestType(closed) != source.Definition.DeclaringType)
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "stub for a different declaring type");
                var closedArguments = args.Length == 3 && ((VmReference)Field(args[2], "_ptr")!).Value is Array items
                    ? items.Cast<object>().Select(item => (TypeReference)((VmPointer)Field(item, "m_handle")!).Owner).ToArray()
                    : source.Arguments;
                if (closedArguments is { } genericArguments)
                {
                    if (source.Definition.GenericParameters.Count != genericArguments.Length)
                        throw new ArgumentException("Incorrectly sized method type arguments.");
                    ManagedBcl.ValidateConstraints(Vm, source.Definition.GenericParameters, genericArguments,
                        GenericContext.For(closed) with { Methods = genericArguments });
                }
                result = MethodHandle(source.Definition, closed, closedArguments);
                return true;
            case "System.Void System.RuntimeMethodHandle::GetMethodInstantiation(System.RuntimeMethodHandleInternal,System.Runtime.CompilerServices.ObjectHandleOnStack,Interop/BOOL)":
                var instantiation = (MethodTarget)((VmPointer)Field(args[0], "m_handle")!).Owner;
                var arguments = instantiation.Arguments ?? instantiation.Definition.GenericParameters.Cast<TypeReference>().ToArray();
                var instantiationTypes = Vm.NewArray(Vm.Assemblies.CoreType("System.RuntimeType"), GenericContext.Empty, arguments.Length);
                for (int i = 0; i < arguments.Length; i++) instantiationTypes.SetValue(RuntimeType(arguments[i]), i);
                ((VmReference)Field(args[1], "_ptr")!).Value = instantiationTypes;
                return true;
        }
        if (BindingSignature(method) == "System.RuntimeMethodHandleInternal System.ModuleHandle::ResolveMethod(System.Runtime.CompilerServices.QCallModule,System.Int32,System.IntPtr*,System.Int32,System.IntPtr*,System.Int32)")
        {
            var module = (ModuleDefinition)((VmPointer)Field(args[0], "_module")!).Owner;
            if (module.LookupToken((int)args[1]!) is not MethodReference member) throw new ArgumentException("Invalid method token.");
            if (member is GenericInstanceMethod) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "instantiated method handles");
            var context = new GenericContext(ReadHandles(args[2], (int)args[3]!), ReadHandles(args[4], (int)args[5]!));
            var owner = Vm.ResolveType(member.DeclaringType, context);
            var selected = Vm.FindMethod(member, owner) ?? throw new MissingMethodException(owner.FullName, member.Name);
            result = MethodHandle(selected.Method, selected.Type);
            return true;
        }
        if (BindingSignature(method) == "Interop/BOOL System.RuntimeMethodHandle::IsCAVisibleFromDecoratedType(System.Runtime.CompilerServices.QCallTypeHandle,System.RuntimeMethodHandleInternal,System.Runtime.CompilerServices.QCallTypeHandle,System.Runtime.CompilerServices.QCallModule)")
        {
            var attr = (TypeReference)((VmPointer)Field(args[0], "_handle")!).Owner;
            var decoratedModule = (ModuleDefinition)((VmPointer)Field(args[3], "_module")!).Owner;
            var definition = Vm.FindGuestType(attr)!;
            bool sameAssembly = definition.Module.Assembly == decoratedModule.Assembly;
            bool visible = true;
            for (var type = definition; type != null; type = type.DeclaringType)
                visible &= type.IsPublic || type.IsNestedPublic || sameAssembly && (type.IsNotPublic || type.IsNestedAssembly);
            var ctorHandle = args[1] as GuestObject;
            var constructor = ctorHandle?.Fields.Values.OfType<VmPointer>().SingleOrDefault()?.Owner as MethodTarget;
            if (!visible || constructor != null && !(constructor.Definition.IsPublic || sameAssembly && constructor.Definition.IsAssembly))
                throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "nonpublic attribute visibility");
            result = Vm.ConvertValue(1, method.ReturnType, GenericContext.Empty);
            return true;
        }
        if (method.DeclaringType.FullName != "System.RuntimeMethodHandle" || args.Length != 1 ||
            args[0] is not GuestObject { Type.FullName: "System.RuntimeMethodHandleInternal" } value ||
            Field(value, "m_handle") is not VmPointer { Owner: MethodTarget target }) return false;
        switch (BindingSignature(method))
        {
            case "System.Runtime.CompilerServices.MethodTable* System.RuntimeMethodHandle::GetMethodTable(System.RuntimeMethodHandleInternal)":
                result = Handle(target.Owner);
                return true;
            case "System.Void* System.RuntimeMethodHandle::GetUtf8NameInternal(System.RuntimeMethodHandleInternal)":
                result = MetadataName(target.Definition.Module, target.Definition.Name);
                return true;
            case "System.Int32 System.RuntimeMethodHandle::GetSlot(System.RuntimeMethodHandleInternal)":
                var table = Slots(target.Owner);
                int index = target.Definition.IsVirtual && !target.Definition.IsStatic ? table.IndexOf(target) :
                    table.Count + target.Definition.DeclaringType.Methods.IndexOf(target.Definition);
                if (index < 0) throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "method has no mapped virtual slot");
                result = index;
                return true;
            case "System.Reflection.LoaderAllocator System.RuntimeMethodHandle::GetLoaderAllocatorInternal(System.RuntimeMethodHandleInternal)":
                // All loaded package types belong to this session's common lifetime.
                return true;
            case "System.Reflection.MethodAttributes System.RuntimeMethodHandle::GetAttributes(System.RuntimeMethodHandleInternal)":
                result = Vm.ConvertValue((int)target.Definition.Attributes, method.ReturnType, GenericContext.Empty);
                return true;
            case "System.Int32 System.RuntimeMethodHandle::GetMethodDef(System.RuntimeMethodHandleInternal)":
                result = target.Definition.MetadataToken.ToInt32(); return true;
            case "System.Boolean System.RuntimeMethodHandle::IsAsyncMethod(System.RuntimeMethodHandleInternal)":
                result = ManagedVm.IsRuntimeAsync(target.Definition);
                return true;
            case "System.Boolean System.RuntimeMethodHandle::HasMethodInstantiation(System.RuntimeMethodHandleInternal)":
            case "System.Boolean System.RuntimeMethodHandle::IsGenericMethodDefinition(System.RuntimeMethodHandleInternal)":
                result = target.Definition.HasGenericParameters && target.Arguments == null;
                return true;
            case "System.Boolean System.RuntimeMethodHandle::IsDynamicMethod(System.RuntimeMethodHandleInternal)":
                result = dynamicMethods.ContainsKey(target.Definition);
                return true;
            case "System.Resolver System.RuntimeMethodHandle::GetResolver(System.RuntimeMethodHandleInternal)":
                result = dynamicMethods.GetValueOrDefault(target.Definition);
                return true;
            case "System.Boolean System.RuntimeMethodHandle::IsConstructor(System.RuntimeMethodHandleInternal)":
                result = target.Definition.IsConstructor; return true;
            default: return false;
        }
    }

    private IEnumerable<MethodDefinition> IntroducedMethods(TypeReference owner, bool first)
    {
        if (Vm.FindGuestType(owner) is not { } definition) return [];
        return Vm.MethodCandidates(definition, IntroducedMethodName(first));
    }

    private MethodDefinition? NextIntroducedMethod(MethodTarget current)
    {
        var definition = current.Definition.DeclaringType;
        if (IntroducedMethodName(first: false) is { } name && !PackageAssemblies.IsEmitModule(definition.Module))
            return Vm.MethodCandidates(definition, name)
                .SkipWhile(candidate => candidate != current.Definition).Skip(1).FirstOrDefault();
        var methods = definition.Methods;
        int next = methods.IndexOf(current.Definition) + 1;
        return next < methods.Count ? methods[next] : null;
    }

    private string? IntroducedMethodName(bool first)
    {
        // In this pinned IL both named method loops compare the name before
        // checking attributes, tracking virtual slots or constructing members.
        // The private constructor loop tests the name before its attribute check.
        var caller = IlMachine.CallerSite(Vm, first ? 2 : 1);
        if (caller is not { Method.Parameters.Count: 1 } site) return null;
        bool filteredLoop = (site.Method.Name, first, site.Offset) is
            ("PopulateMethods", true, 0x1b or 0x134) or ("PopulateMethods", false, 0xc7 or 0x257) or
            ("PopulateConstructors", true, 0x23) or ("PopulateConstructors", false, 0xd3);
        return filteredLoop ? OrdinalMemberFilter(site) : null;
    }
}
