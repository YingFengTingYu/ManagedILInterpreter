using Mono.Cecil;
using Mono.Cecil.Cil;
using BlobReader = System.Reflection.Metadata.BlobReader;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private readonly Dictionary<MethodDefinition, GuestObject> dynamicMethods = [];
    private int dynamicMethodId;

    private bool TryDynamicMethodService(MethodDefinition method, object?[] args, out object? result)
    {
        result = null;
        switch (BindingSignature(method))
        {
            case "System.Void System.ModuleHandle::<GetDynamicMethod>g____PInvoke|9_0(System.Runtime.CompilerServices.QCallModule,System.Byte*,System.Byte*,System.Int32,System.Runtime.CompilerServices.ObjectHandleOnStack,System.Runtime.CompilerServices.ObjectHandleOnStack)":
                MaterializeDynamicMethod(method, args);
                return true;
            case "System.Void System.Runtime.CompilerServices.RuntimeHelpers::CompileMethod(System.RuntimeMethodHandleInternal)":
                var requested = (MethodTarget)((VmPointer)Field(args[0], "m_handle")!).Owner;
                Vm.CheckReachableMethods([requested.Definition]);
                return true;
            default: return false;
        }
    }

    private void MaterializeDynamicMethod(MethodDefinition service, object?[] args)
    {
        var module = (ModuleDefinition)((VmPointer)Field(args[0], "_module")!).Owner;
        var author = IlMachine.CaptureFrames(Vm).Select(f => f.Method?.Module).FirstOrDefault(m => m != null && m != service.Module);
        if (author == null || !PackageAssemblies.IsEmitModule(module) && module != author)
            throw Vm.FrameworkFailure(service, IlExecutionKind.Denied, "dynamic methods cannot target another package's module");
        if (((VmReference)Field(args[4], "_ptr")!).Value is not GuestObject { Type: TypeDefinition resolverType } resolver ||
            resolverType.FullName != "System.Reflection.Emit.DynamicResolver")
            throw new VmFaultException("Invalid guest dynamic resolver.");

        var dynamicMethod = (GuestObject)Field(resolver, "m_method")!;
        var ownerField = ((TypeDefinition)dynamicMethod.Type).Fields.Single(f => f.Name == "_typeOwner");
        var declaredOwner = Vm.ReadField(ownerField, GenericContext.Empty, dynamicMethod) is GuestObject typeOwner &&
            Field(typeOwner, "m_handle") is VmPointer { Owner: TypeDefinition typeDefinition } ? typeDefinition : null;
        if (declaredOwner != null && declaredOwner.Module != author)
            throw Vm.FrameworkFailure(service, IlExecutionKind.Denied, "dynamic method owner outside the emitting module");
        var returnType = (TypeReference)((VmPointer)Field(Field(dynamicMethod, "_returnType"), "m_handle")!).Owner;
        var argumentTypes = (Array)Field(dynamicMethod, "_parameterTypes")!;
        string name = ReadTypeName(args[1], utf16: false);
        if (name != (string)Field(dynamicMethod, "_name")! || name.Length > 1024)
            throw new InvalidProgramException("Invalid guest dynamic method name.");

        int stack = 0, initLocals = 0, exceptions = 0;
        var byRefType = service.Module.TypeSystem.Int32;
        var codeReader = resolverType.Methods.Single(m => m.Name == "GetCodeInfo");
        var code = (byte[])Vm.Call(codeReader, GenericContext.Empty, resolver,
            [new VmReference(() => stack, value => stack = (int)value!, byRefType),
             new VmReference(() => initLocals, value => initLocals = (int)value!, byRefType),
             new VmReference(() => exceptions, value => exceptions = (int)value!, byRefType)])!;
        if (exceptions != 0) throw Vm.FrameworkFailure(service, IlExecutionKind.Unimplemented, "dynamic method exception clauses");
        if (code.Length is 0 or > ManagedVm.MaxBlockBytes || (uint)stack > 65535)
            throw new InvalidProgramException("Invalid guest dynamic method body size.");
        Vm.ChargeBlock(code.Length);
        Vm.Assemblies.EnsureEmitTokenCapacity(2);
        var owner = PackageAssemblies.IsEmitModule(module)
            ? Vm.Assemblies.NewEmitType(module, $"DynamicMethod_{++dynamicMethodId}", TypeAttributes.Public, Vm.Assemblies.CoreType("System.Object"))
            : Vm.Assemblies.NewDynamicMethodOwner();
        var definition = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Static, returnType);
        owner.Methods.Add(definition);
        foreach (var parameter in argumentTypes)
            definition.Parameters.Add(new ParameterDefinition((TypeReference)((VmPointer)Field(parameter, "m_handle")!).Owner));
        definition.Body.MaxStackSize = stack;
        definition.Body.InitLocals = initLocals != 0;
        AddDynamicLocals(service, (byte[])Field(resolver, "m_localSignature")!, definition);
        ReadDynamicInstructions(service, resolver, resolverType, definition, code);
        Vm.CheckDynamicMethodVisibility(definition, declaredOwner, author, null);
        Vm.Assemblies.AllocateEmitToken(definition);
        dynamicMethods.Add(definition, resolver);
        var stubType = Vm.Assemblies.CoreType("System.RuntimeMethodInfoStub");
        var stub = new GuestObject(stubType, false);
        stub.Fields.Add(stubType.Fields.Single(f => f.Name == "m_value"), MethodAddress(definition, owner, null));
        stub.Fields.Add(stubType.Fields.Single(f => f.Name == "m_keepalive"), resolver);
        ((VmReference)Field(args[5], "_ptr")!).Value = stub;
    }

    private unsafe void AddDynamicLocals(MethodDefinition service, byte[] signature, MethodDefinition definition)
    {
        fixed (byte* data = signature)
        {
            var reader = new BlobReader(data, signature.Length);
            if (reader.ReadByte() != 7) throw new BadImageFormatException("Invalid guest local signature.");
            int count = reader.ReadCompressedInteger();
            if ((uint)count > (uint)reader.RemainingBytes) throw new BadImageFormatException("Invalid guest local count.");
            for (int i = 0; i < count; i++)
                definition.Body.Variables.Add(new VariableDefinition(ReadLocalType(service, ref reader)));
            if (reader.RemainingBytes > 1 || reader.RemainingBytes == 1 && reader.ReadByte() != 0)
                throw new BadImageFormatException("Trailing data in guest local signature.");
        }
    }

    private TypeReference ReadLocalType(MethodDefinition service, ref BlobReader reader, int depth = 0)
    {
        Vm.Tick();
        if (depth >= 32) throw new BadImageFormatException("Overly nested guest local type.");
        var system = service.Module.TypeSystem;
        var element = reader.ReadByte();
        return element switch
        {
            2 => system.Boolean, 3 => system.Char, 4 => system.SByte, 5 => system.Byte,
            6 => system.Int16, 7 => system.UInt16, 8 => system.Int32, 9 => system.UInt32,
            10 => system.Int64, 11 => system.UInt64, 12 => system.Single, 13 => system.Double,
            14 => system.String, 24 => system.IntPtr, 25 => system.UIntPtr, 28 => system.Object,
            16 => new ByReferenceType(ReadLocalType(service, ref reader, depth + 1)),
            29 => new ArrayType(ReadLocalType(service, ref reader, depth + 1)),
            33 when signatureTypes.TryGetValue(checked((nint)reader.ReadInt64()), out var type) => type,
            _ => throw Vm.FrameworkFailure(service, IlExecutionKind.Unimplemented, $"local signature element 0x{element:X}")
        };
    }

    private void ReadDynamicInstructions(MethodDefinition service, GuestObject resolver, TypeDefinition resolverType,
        MethodDefinition definition, byte[] code)
    {
        using var reader = new BinaryReader(new MemoryStream(code, writable: false));
        var source = reader.BaseStream;
        var offsets = new Dictionary<int, Instruction>();
        var labels = new List<(Instruction Instruction, int Target)>();
        var switches = new List<(Instruction Instruction, int[] Targets)>();
        var resolve = resolverType.Methods.Single(m => m.Name == "ResolveToken");
        var strings = resolverType.Methods.Single(m => m.Name == "GetStringLiteral");
        while (source.Position < source.Length)
        {
            Vm.Tick();
            int offset = checked((int)source.Position);
            ushort value = reader.ReadByte();
            if (value == 0xfe) value = (ushort)((value << 8) | reader.ReadByte());
            if (!ManagedBcl.TryEmittedOpcode(value, out var opcode))
                throw Vm.FrameworkFailure(service, IlExecutionKind.Unimplemented, $"dynamic IL opcode 0x{value:X}");
            var instruction = Instruction.Create(OpCodes.Nop);
            instruction.OpCode = opcode;
            instruction.Offset = offset;
            instruction.Operand = opcode.OperandType switch
            {
                OperandType.InlineNone => null,
                OperandType.ShortInlineI => reader.ReadSByte(),
                OperandType.InlineI => reader.ReadInt32(),
                OperandType.InlineI8 => reader.ReadInt64(),
                OperandType.ShortInlineR => reader.ReadSingle(),
                OperandType.InlineR => reader.ReadDouble(),
                OperandType.ShortInlineVar or OperandType.InlineVar or OperandType.ShortInlineArg or OperandType.InlineArg =>
                    ReadDynamicVariable(definition, opcode, reader),
                OperandType.InlineString => Vm.Call(strings, GenericContext.Empty, resolver, [reader.ReadInt32()]),
                OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineField or OperandType.InlineTok =>
                    ResolveDynamicOperand(service, resolver, resolve, reader.ReadInt32(), opcode.OperandType),
                OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget or OperandType.InlineSwitch => null,
                _ => throw Vm.FrameworkFailure(service, IlExecutionKind.Unimplemented, $"dynamic IL operand {opcode.OperandType}")
            };
            if (opcode.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
            {
                int relative = opcode.OperandType == OperandType.InlineBrTarget ? reader.ReadInt32() : reader.ReadSByte();
                labels.Add((instruction, checked((int)source.Position + relative)));
            }
            if (opcode.OperandType == OperandType.InlineSwitch)
            {
                int count = reader.ReadInt32();
                if ((uint)count > (uint)((source.Length - source.Position) / sizeof(int))) throw new BadImageFormatException();
                int end = checked((int)source.Position + count * sizeof(int));
                var targets = new int[count];
                for (int i = 0; i < count; i++) targets[i] = checked(end + reader.ReadInt32());
                switches.Add((instruction, targets));
            }
            definition.Body.Instructions.Add(instruction);
            offsets.Add(offset, instruction);
        }
        Instruction Target(int offset) => offsets.GetValueOrDefault(offset) ?? throw new BadImageFormatException("Invalid dynamic IL branch target.");
        foreach (var label in labels) label.Instruction.Operand = Target(label.Target);
        foreach (var table in switches) table.Instruction.Operand = table.Targets.Select(Target).ToArray();
    }

    private static object ReadDynamicVariable(MethodDefinition definition, OpCode opcode, BinaryReader reader)
    {
        int index = opcode.OperandType is OperandType.ShortInlineVar or OperandType.ShortInlineArg ? reader.ReadByte() : reader.ReadUInt16();
        return opcode.OperandType is OperandType.InlineArg or OperandType.ShortInlineArg
            ? definition.Parameters[index] : definition.Body.Variables[index];
    }

    private object ResolveDynamicOperand(MethodDefinition service, GuestObject resolver, MethodDefinition resolve, int token, OperandType kind)
    {
        object? owner = null, method = null, field = null;
        var address = service.Module.TypeSystem.IntPtr;
        Vm.Call(resolve, GenericContext.Empty, resolver,
            [token, new VmReference(() => owner, value => owner = value, address),
             new VmReference(() => method, value => method = value, address),
             new VmReference(() => field, value => field = value, address)]);
        var context = (owner as VmPointer)?.Owner as TypeReference;
        if (method is VmPointer { Owner: MethodTarget target } && kind is OperandType.InlineMethod or OperandType.InlineTok)
        {
            var site = ManagedBcl.MemberSite(target.Definition, context ?? target.Owner);
            if (target.Arguments == null) return site;
            var closed = new GenericInstanceMethod(site);
            foreach (var argument in target.Arguments) closed.GenericArguments.Add(argument);
            return closed;
        }
        if (field is VmPointer or nint and not 0 && kind is OperandType.InlineField or OperandType.InlineTok)
        {
            var targetField = ReflectedField(field);
            return new FieldReference(targetField.Definition.Name, targetField.Definition.FieldType, context ?? targetField.Owner);
        }
        if (context != null && kind is OperandType.InlineType or OperandType.InlineTok) return context;
        throw new BadImageFormatException($"Invalid dynamic IL token 0x{token:X8}.");
    }
}
