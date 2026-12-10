using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal sealed record VmFunction(MethodReference Method, GenericContext Generics, bool Virtual, string Identity)
    {
        public MethodDefinition? Definition { get; init; }
        // Reflection describes the selected body. A framework static interface adapter also needs
        // the original slot and its implementing type when the pointer is eventually called.
        internal StaticInterfaceCall? StaticSlot { get; init; }
        internal (MethodReference Method, GenericContext Generics, TypeReference? Constraint) InvocationSite =>
            StaticSlot is { } slot ? (slot.Method, slot.Generics, slot.Constraint) : (Method, Generics, null);
    }
    internal sealed record StaticInterfaceCall(MethodReference Method, GenericContext Generics, TypeReference Constraint);
    internal sealed record VmTypedReference(VmReference Address, TypeReference Element)
    {
        internal TypeReference TargetType(ManagedVm vm)
        {
            if (Address is GuestArgumentList.Address argument)
            {
                argument.Lifetime.Count(vm);
            }
            return Element;
        }
    }
    internal readonly record struct VmTypeHandle(TypeReference? Type)
    {
        public bool Equals(VmTypeHandle other) => Type == null || other.Type == null ? Type == other.Type :
            ManagedBcl.ReflectionKey(Type) == ManagedBcl.ReflectionKey(other.Type);

        public override int GetHashCode() => Type == null ? 0 : StringComparer.Ordinal.GetHashCode(ManagedBcl.ReflectionKey(Type));
    }

    internal static partial class IlMachine
    {
        // A linked list of interpreted frames is also used by the first pass of exception
        // handling: a caller's filter must run before any finally in the throwing callee.
        [ThreadStatic] private static Frame? active;

        internal static MethodDefinition? CallerMethod(ManagedVm vm, int ancestors) => active?.CallerMethod(vm, ancestors);

        internal static (MethodDefinition Method, int Offset, object? Argument)? CallerSite(ManagedVm vm, int ancestors) =>
            active?.CallerSite(vm, ancestors);

        internal static object? Execute(ManagedVm vm, MethodDefinition method, GenericContext generics,
            object? target, object?[] args, GuestVariableArgument[]? optional = null)
        {
            vm.CheckHostStack();
            if (!method.HasBody)
            {
                throw new VmFaultException($"No managed method body for '{method.FullName}'.");
            }

            var frame = new Frame(vm, method, generics, target, args, optional);
            return ManagedVm.IsRuntimeAsync(method) ? frame.StartRuntimeAsync() : frame.Run();
        }

        // A boxed scalar is an object reference when the static evaluation-stack type is O.
        // Keeping that distinction makes ceq on two boxes compare identity, while ceq on
        // unboxed numbers compares their values. The marker never crosses a call boundary.
        private sealed record BoxReference(object Value);

        private sealed partial class Frame
        {
            internal readonly ManagedVm Vm;
            internal readonly MethodDefinition Method;
            private readonly GenericContext generics;
            private readonly object?[] arguments;
            private readonly GuestArgumentList? variableArguments;
            private readonly object?[] locals;
            private readonly Stack<object?> stack = new();
            private readonly bool filter;
            private readonly bool emitted;
            private Frame? caller;
            private Instruction? next;
            private Instruction current = null!;
            private bool finished;
            private bool volatileAccess;
            private List<VmMemoryBlock>? stackBlocks;
            private object? result;

            internal MethodDefinition? CallerMethod(ManagedVm vm, int ancestors) =>
                Vm != vm ? null : ancestors == 0 ? Method : caller?.CallerMethod(vm, ancestors - 1);

            internal (MethodDefinition Method, int Offset, object? Argument)? CallerSite(ManagedVm vm, int ancestors) =>
                Vm != vm ? null : ancestors != 0 ? caller?.CallerSite(vm, ancestors - 1) :
                    (Method, current.Offset, Method.HasParameters ? arguments[Method.HasThis ? 1 : 0] : null);

            internal Frame(ManagedVm vm, MethodDefinition method, GenericContext generics, object? target, object?[] args,
                GuestVariableArgument[]? optional)
            {
                Vm = vm;
                Method = method;
                emitted = PackageAssemblies.IsEmitModule(method.Module);
                this.generics = generics;
                variableArguments = optional == null ? null : new GuestArgumentList(vm, optional);
                if (args.Length != method.Parameters.Count)
                {
                    throw new VmFaultException($"Argument count mismatch for '{method.FullName}'.");
                }

                arguments = new object?[args.Length + (method.HasThis ? 1 : 0)];
                if (method.HasThis)
                {
                    arguments[0] = target;
                }

                args.CopyTo(arguments, arguments.Length - args.Length);
                locals = new object?[method.Body.Variables.Count];
                foreach (var local in method.Body.Variables)
                {
                    locals[local.Index] = vm.Default(local.VariableType, generics);
                }

                next = method.Body.Instructions.FirstOrDefault();
            }

            private Frame(Frame owner, Instruction start, object? thrown)
            {
                Vm = owner.Vm;
                Method = owner.Method;
                emitted = owner.emitted;
                generics = owner.generics;
                arguments = owner.arguments;
                variableArguments = owner.variableArguments;
                locals = owner.locals;
                next = start;
                filter = true;
                stack.Push(thrown);
            }

            internal object? Run(ManagedBcl.RuntimeAwait? resumedAwait = null)
            {
                caller = active;
                active = this;
                try
                {
                    if (resumedAwait != null)
                    {
                        try { ReadAwaitResult(resumedAwait); }
                        catch (Exception error) when (Catchable(error))
                        {
                            BeginException(error as Propagation ?? Search(error));
                        }
                    }
                    while (!finished)
                    {
                        if (escaping is not null)
                        {
                            Escape(escaping);
                        }

                        current = next ?? throw Invalid("Control flow falls off the end of the method");
                        next = current.Next;
                        Vm.Tick();
                        if (stack.Count > Math.Max(8, Method.Body.MaxStackSize))
                        {
                            throw Invalid("Evaluation stack exceeds the declared maximum");
                        }

                        try
                        {
                            if (emitted && current.Operand is MemberReference member &&
                                (member is GenericInstanceType or GenericInstanceMethod or GenericParameter || member.DeclaringType is GenericInstanceType))
                            {
                                ManagedBcl.CheckEmitOperandConstraints(Vm, member, generics);
                            }
                            // Keep the large instruction switch off the host stack across nested calls.
                            switch (current.OpCode.Code)
                            {
                                case Code.Call:
                                case Code.Callvirt:
                                case Code.Newobj:
                                    Call((MethodReference)current.Operand, current.OpCode.Code);
                                    break;
                                case Code.Calli:
                                    CallIndirect((CallSite)current.Operand);
                                    break;
                                default:
                                    Step(current);
                                    break;
                            }
                            if (volatileAccess && current.OpCode.OpCodeType != OpCodeType.Prefix)
                            {
                                Thread.MemoryBarrier();
                                volatileAccess = false;
                            }
                        }
                        catch (Exception ex) when (Catchable(ex))
                        {
                            BeginException(ex as Propagation ?? Search(ex));
                        }
                    }
                    return result;
                }
                catch (Exception error) when (error is VmFaultException or VmLimitException && Vm.ExceptionTrace(error) == null)
                {
                    Vm.RememberTrace(error, null, Capture(Vm, this, null), false, false);
                    throw;
                }
                finally
                {
                    if (!filter)
                    {
                        variableArguments?.Close();
                    }
                    if (stackBlocks != null)
                    {
                        foreach (var block in stackBlocks)
                        {
                            Vm.ReleaseStackBlock(block);
                        }
                        stackBlocks = null;
                    }

                    active = caller;
                    caller = null;
                }
            }

            private VmFaultException Invalid(string message) =>
                new($"{message} in '{Method.FullName}' at IL_{current?.Offset ?? 0:X4}.");

            private object? PopRaw() => stack.TryPop(out var value) ? Vm.PublishedString(value) : throw Invalid("Empty evaluation stack");
            private object? Pop() => Unwrap(PopRaw());
            private static object? Unwrap(object? value) => value is BoxReference box ? box.Value : value;
            private static object? AsObject(object? value) => value is ValueType or GuestEnum or GuestObject { IsStruct: true } ||
                ManagedBcl.IsModeledValueType(value) ? new BoxReference(value!) : value;
            private VmReference PopAddress() => Pop() switch
            {
                VmReference address => address,
                null => throw new NullReferenceException(),
                _ => throw Invalid("Expected a managed address")
            };
            private int PopIndex() => Pop() switch
            {
                int value => value,
                nint value => checked((int)value),
                _ => throw Invalid("Expected an array index of type int32 or native int")
            };

            private void Load(object? value, TypeReference type)
            {
                type = Vm.ResolveType(type, generics);
                if (type is FunctionPointerType or PointerType)
                {
                    stack.Push(value ?? (nint)0);
                    return;
                }
                if (type.IsByReference || value is VmReference)
                {
                    stack.Push(value);
                    return;
                }
                if (ManagedVm.NullableElement(type) is not null)
                {
                    // Keep e.g. bool? with Value=false distinct from int? with Value=0.
                    stack.Push(Vm.Copy(value));
                    return;
                }
                if (!type.IsValueType && type.MetadataType is not (MetadataType.Var or MetadataType.MVar))
                {
                    stack.Push(AsObject(value));
                    return;
                }
                stack.Push(Normalize(Vm.Copy(value)));
            }

            private static object? Normalize(object? value) => value switch
            {
                GuestEnum item => Normalize(item.Value),
                bool b => b ? 1 : 0,
                char c => (int)c,
                byte b => (int)b,
                sbyte b => (int)b,
                short s => (int)s,
                ushort s => (int)s,
                uint u => unchecked((int)u),
                ulong u => unchecked((long)u),
                nuint pointer => unchecked((nint)pointer),
                _ => value
            };

            private TypeReference ArgType(int index)
            {
                if (Method.HasThis && index == 0)
                {
                    return Method.DeclaringType;
                }

                return Method.Parameters[index - (Method.HasThis ? 1 : 0)].ParameterType;
            }

            private int ArgumentIndex(Instruction instruction)
            {
                var parameter = (ParameterDefinition)instruction.Operand;
                return parameter.Index + (Method.HasThis ? 1 : 0);
            }

            private void LoadArg(int index) => Load(arguments[index], ArgType(index));
            private void LoadLocal(int index) => Load(locals[index], Method.Body.Variables[index].VariableType);
            private void StoreLocal(int index) =>
                locals[index] = Vm.ConvertValue(Pop(), Method.Body.Variables[index].VariableType, generics);

            private void Step(Instruction instruction)
            {
                var code = instruction.OpCode.Code;
                var operand = instruction.Operand;
                switch (code)
                {
                    case Code.No:
                        // The CLI allows implementations to retain each requested check.
                        ManagedVm.ValidateNoPrefix(Method, instruction);
                        return;
                    case Code.Nop:
                    case Code.Break:
                    case Code.Readonly:
                    case Code.Tail:
                    case Code.Constrained:
                    case Code.Unaligned:
                        return;
                    case Code.Volatile:
                        Thread.MemoryBarrier();
                        volatileAccess = true;
                        return;
                    case Code.Ldnull: stack.Push(null); return;
                    case Code.Ldstr: stack.Push(Vm.InternString((string)operand, add: true, literal: true)); return;
                    case Code.Ldc_I4_M1:
                    case Code.Ldc_I4_0:
                    case Code.Ldc_I4_1:
                    case Code.Ldc_I4_2:
                    case Code.Ldc_I4_3:
                    case Code.Ldc_I4_4:
                    case Code.Ldc_I4_5:
                    case Code.Ldc_I4_6:
                    case Code.Ldc_I4_7:
                    case Code.Ldc_I4_8:
                        stack.Push((int)code - (int)Code.Ldc_I4_0); return;
                    case Code.Ldc_I4_S: stack.Push((int)(sbyte)operand); return;
                    case Code.Ldc_I4: case Code.Ldc_I8: case Code.Ldc_R4: case Code.Ldc_R8: stack.Push(operand); return;
                    case Code.Dup:
                        if (!stack.TryPeek(out var top))
                        {
                            throw Invalid("Cannot duplicate an empty stack");
                        }

                        stack.Push(Vm.Copy(top)); return;
                    case Code.Pop: Pop(); return;
                    case Code.Ldarg_0:
                    case Code.Ldarg_1:
                    case Code.Ldarg_2:
                    case Code.Ldarg_3:
                        LoadArg((int)code - (int)Code.Ldarg_0); return;
                    case Code.Ldarg: case Code.Ldarg_S: LoadArg(ArgumentIndex(instruction)); return;
                    case Code.Starg:
                    case Code.Starg_S:
                        {
                            int index = ArgumentIndex(instruction);
                            arguments[index] = Vm.ConvertValue(Pop(), ArgType(index), generics);
                            return;
                        }
                    case Code.Ldarga:
                    case Code.Ldarga_S:
                        {
                            int index = ArgumentIndex(instruction);
                            stack.Push(new TypedStorageReference(() => arguments[index], v => arguments[index] = Vm.ConvertValue(v, ArgType(index), generics),
                                Vm.ResolveType(ArgType(index), generics), arguments, index));
                            return;
                        }
                    case Code.Ldloc_0:
                    case Code.Ldloc_1:
                    case Code.Ldloc_2:
                    case Code.Ldloc_3:
                        LoadLocal((int)code - (int)Code.Ldloc_0); return;
                    case Code.Ldloc: case Code.Ldloc_S: LoadLocal(((VariableDefinition)operand).Index); return;
                    case Code.Stloc_0:
                    case Code.Stloc_1:
                    case Code.Stloc_2:
                    case Code.Stloc_3:
                        StoreLocal((int)code - (int)Code.Stloc_0); return;
                    case Code.Stloc: case Code.Stloc_S: StoreLocal(((VariableDefinition)operand).Index); return;
                    case Code.Ldloca:
                    case Code.Ldloca_S:
                        {
                            var variable = (VariableDefinition)operand;
                            stack.Push(new TypedStorageReference(() => locals[variable.Index], v =>
                                locals[variable.Index] = Vm.ConvertValue(v, variable.VariableType, generics),
                                Vm.ResolveType(variable.VariableType, generics), locals, variable.Index));
                            return;
                        }
                    case Code.Br: case Code.Br_S: next = (Instruction)operand; return;
                    case Code.Brtrue: case Code.Brtrue_S: if (True(PopRaw())) { next = (Instruction)operand; } return;
                    case Code.Brfalse: case Code.Brfalse_S: if (!True(PopRaw())) { next = (Instruction)operand; } return;
                    case Code.Beq:
                    case Code.Beq_S:
                    case Code.Bne_Un:
                    case Code.Bne_Un_S:
                    case Code.Ble:
                    case Code.Ble_S:
                    case Code.Ble_Un:
                    case Code.Ble_Un_S:
                    case Code.Blt:
                    case Code.Blt_S:
                    case Code.Blt_Un:
                    case Code.Blt_Un_S:
                    case Code.Bge:
                    case Code.Bge_S:
                    case Code.Bge_Un:
                    case Code.Bge_Un_S:
                    case Code.Bgt:
                    case Code.Bgt_S:
                    case Code.Bgt_Un:
                    case Code.Bgt_Un_S:
                        {
                            var right = PopRaw();
                            if (Compare(code, PopRaw(), right))
                            {
                                next = (Instruction)operand;
                            }

                            return;
                        }
                    case Code.Switch:
                        {
                            var table = (Instruction[])operand;
                            int index = PopIndex();
                            if ((uint)index < (uint)table.Length)
                            {
                                next = table[index];
                            }

                            return;
                        }
                    case Code.Jmp:
                        Jump((MethodReference)operand); return;
                    case Code.Ldftn:
                    case Code.Ldvirtftn:
                        {
                            var receiver = code == Code.Ldvirtftn ? Pop() ?? throw new NullReferenceException() : null;
                            stack.Push(Vm.FunctionPointer((MethodReference)operand, generics, receiver, constraint: CallConstraint()));
                            return;
                        }
                    case Code.Mkrefany:
                        {
                            var address = PopAddress();
                            var type = Vm.ResolveType((TypeReference)operand, generics);
                            if (address.ElementType == null || ManagedVm.TypeKey(address.ElementType) != ManagedVm.TypeKey(type))
                            {
                                throw Invalid("Typed reference element does not match the managed address");
                            }

                            stack.Push(new VmTypedReference(address, type)); return;
                        }
                    case Code.Refanytype:
                        stack.Push(Pop() switch
                        {
                            VmTypedReference typed => new VmTypeHandle(typed.TargetType(Vm)),
                            null => new VmTypeHandle(null),
                            _ => throw Invalid("refanytype requires a typed reference")
                        }); return;
                    case Code.Refanyval:
                        {
                            var type = Vm.ResolveType((TypeReference)operand, generics);
                            if (Pop() is not VmTypedReference reference || ManagedVm.TypeKey(reference.TargetType(Vm)) != ManagedVm.TypeKey(type))
                            {
                                throw new InvalidCastException();
                            }

                            stack.Push(reference.Address); return;
                        }
                    case Code.Ldtoken:
                        stack.Push((Vm.Bindings, operand) switch
                        {
                            ({ } runtime, TypeReference token) => runtime.TypeToken(Vm.ResolveType(token, generics)),
                            ({ } runtime, FieldReference field) => runtime.FieldToken(Vm.ResolveField(field, generics)),
                            _ => ManagedBcl.MetadataToken(Vm, operand, generics)
                        });
                        return;
                    case Code.Arglist:
                        stack.Push(new GuestArgumentHandle(1, variableArguments ?? throw Invalid("arglist requires a variable-argument method")));
                        return;
                    case Code.Sizeof: stack.Push(Vm.SizeOf(Vm.ResolveType((TypeReference)operand, generics))); return;
                    case Code.Ret:
                        if (filter)
                        {
                            throw Invalid("ret inside a filter");
                        }

                        var returnType = runtimeAsync == null ? Method.ReturnType : runtimeAsync.ResultType;
                        if (returnType != null && Vm.ResolveType(returnType, generics).MetadataType != MetadataType.Void)
                        {
                            var returned = Pop();
                            // Framework helpers may return fresh storage to another helper before its writes finish.
                            if (returned is string && (!Vm.Assemblies.IsFrameworkImage(Method.Module) ||
                                caller is { } consumer && !Vm.Assemblies.IsFrameworkImage(consumer.Method.Module)))
                                returned = Vm.PublishString(returned);
                            result = Vm.ConvertValue(returned, returnType, generics);
                        }

                        if (stack.Count != 0)
                        {
                            throw Invalid("Invalid evaluation stack at ret");
                        }

                        finished = true; return;
                    case Code.Ldfld:
                    case Code.Ldsfld:
                    case Code.Stfld:
                    case Code.Stsfld:
                    case Code.Ldflda:
                    case Code.Ldsflda:
                        Field((FieldReference)operand, code); return;
                    case Code.Newarr:
                        stack.Push(Vm.NewArray((TypeReference)operand, generics, PopIndex())); return;
                    case Code.Ldlen: stack.Push((nint)PopArray().Length); return;
                    case Code.Ldelema:
                    case Code.Ldelem_Any:
                    case Code.Ldelem_I:
                    case Code.Ldelem_I1:
                    case Code.Ldelem_I2:
                    case Code.Ldelem_I4:
                    case Code.Ldelem_I8:
                    case Code.Ldelem_U1:
                    case Code.Ldelem_U2:
                    case Code.Ldelem_U4:
                    case Code.Ldelem_R4:
                    case Code.Ldelem_R8:
                    case Code.Ldelem_Ref:
                    case Code.Stelem_Any:
                    case Code.Stelem_I:
                    case Code.Stelem_I1:
                    case Code.Stelem_I2:
                    case Code.Stelem_I4:
                    case Code.Stelem_I8:
                    case Code.Stelem_R4:
                    case Code.Stelem_R8:
                    case Code.Stelem_Ref: ArrayInstruction(code, operand as TypeReference); return;
                    case Code.Localloc:
                    case Code.Cpblk:
                    case Code.Initblk: Block(code); return;
                    case Code.Initobj: TypedAddress(Pop(), (TypeReference)operand).Value = Vm.Default((TypeReference)operand, generics); return;
                    case Code.Ldobj: Load(TypedAddress(Pop(), (TypeReference)operand).Value, (TypeReference)operand); return;
                    case Code.Stobj:
                        {
                            var value = Vm.ConvertValue(Pop(), (TypeReference)operand, generics);
                            TypedAddress(Pop(), (TypeReference)operand).Value = value; return;
                        }
                    case Code.Cpobj:
                        {
                            var value = Vm.ConvertValue(TypedAddress(Pop(), (TypeReference)operand).Value, (TypeReference)operand, generics);
                            TypedAddress(Pop(), (TypeReference)operand).Value = value; return;
                        }
                    case Code.Ldind_Ref: stack.Push(AsObject(PopAddress().Value)); return;
                    case Code.Ldind_I: LoadNativeIndirect(); return;
                    case Code.Ldind_I1:
                    case Code.Ldind_U1:
                    case Code.Ldind_I2:
                    case Code.Ldind_U2:
                    case Code.Ldind_I4:
                    case Code.Ldind_U4:
                    case Code.Ldind_I8:
                    case Code.Ldind_R4:
                    case Code.Ldind_R8:
                        {
                            var source = Pop();
                            if (code is Code.Ldind_I1 or Code.Ldind_U1 && source is VmPointer memory && memory.TryReadByte(out var octet))
                            {
                                stack.Push(code == Code.Ldind_U1 ? (int)octet : (sbyte)octet);
                                return;
                            }
                            // Roslyn probes an inline buffer with ldind.u1/pop to check its byref.
                            // Reading the slot validates the location without exposing a byte of a GC reference.
                            if (code == Code.Ldind_U1 && next?.OpCode.Code == Code.Pop &&
                                source is VmReference { Value: GuestObject buffer } && Vm.InlineShape(buffer.Type) != null)
                            {
                                next = next.Next;
                                return;
                            }
                            stack.Push(LoadPrimitive(code, TypedAddress(source, IndirectType(code)).Value)); return;
                        }
                    case Code.Stind_I: StoreNativeIndirect(); return;
                    case Code.Stind_I1:
                    case Code.Stind_I2:
                    case Code.Stind_I4:
                    case Code.Stind_I8:
                    case Code.Stind_R4:
                    case Code.Stind_R8:
                    case Code.Stind_Ref:
                        {
                            var value = Pop();
                            var address = code == Code.Stind_Ref ? PopAddress() : TypedAddress(Pop(), IndirectType(code));
                            address.Value = value; return;
                        }
                    case Code.Box:
                        {
                            var type = Vm.ResolveType((TypeReference)operand, generics);
                            if (ManagedBcl.IsSpanLikeType(type) || ManagedBcl.IsArgumentListType(type))
                            {
                                throw Invalid("Cannot box a span or its enumerator");
                            }

                            if (type.MetadataType == MetadataType.TypedByReference || type is ByReferenceType or PointerType or FunctionPointerType)
                            {
                                throw Invalid("A managed address or typed reference cannot be boxed");
                            }

                            stack.Push(AsObject(Vm.Box(Pop(), type))); return;
                        }
                    case Code.Unbox:
                        var unboxed = Vm.ResolveType((TypeReference)operand, generics);
                        stack.Push(Vm.Unbox(Pop(), unboxed, GenericContext.Empty).Typed(unboxed)); return;
                    case Code.Unbox_Any:
                    case Code.Castclass:
                    case Code.Isinst:
                        {
                            var type = (TypeReference)operand;
                            var value = Pop();
                            var closed = Vm.ResolveType(type, generics);
                            bool matches = value is not null && (code == Code.Unbox_Any && closed.IsValueType
                                ? Vm.CanUnbox(value, closed) : Vm.IsInstance(value, closed, GenericContext.Empty));
                            if (code == Code.Isinst) { stack.Push(matches ? AsObject(value) : null); return; }
                            if (value is null && code == Code.Unbox_Any && closed.IsValueType &&
                                ManagedVm.NullableElement(closed) is null)
                            {
                                throw new NullReferenceException();
                            }

                            if (value is not null && !matches)
                            {
                                throw new InvalidCastException(type.FullName);
                            }

                            if (code == Code.Castclass)
                            {
                                stack.Push(AsObject(value));
                            }
                            else if (Vm.Bindings != null && ManagedVm.NullableElement(closed) is { } element)
                            {
                                Load(Vm.ReconstructNullable(value, closed, element), closed);
                            }
                            else
                            {
                                Load(closed.IsValueType ? Vm.ConvertValue(value, closed, GenericContext.Empty) : value, closed);
                            }

                            return;
                        }
                    case Code.Throw:
                        {
                            var value = Pop() ?? throw new NullReferenceException();
                            throw Vm.ExceptionToThrow(value, Method.Module);
                        }
                    case Code.Rethrow: Rethrow(); return;
                    case Code.Leave: case Code.Leave_S: Leave((Instruction)operand); return;
                    case Code.Endfinally: EndFinally(); return;
                    case Code.Endfilter:
                        if (!filter)
                        {
                            throw Invalid("endfilter outside a filter");
                        }

                        result = True(PopRaw()); finished = true; return;
                    case Code.Ceq:
                    case Code.Clt:
                    case Code.Clt_Un:
                    case Code.Cgt:
                    case Code.Cgt_Un:
                        {
                            var right = PopRaw();
                            stack.Push(Compare(code, PopRaw(), right) ? 1 : 0); return;
                        }
                    default: NumericInstruction(code); return;
                }
            }

            private void Call(MethodReference method, Code code)
            {
                if ((runtimeAsync != null || filter && ManagedVm.IsRuntimeAsync(Method)) &&
                    code == Code.Call && ManagedBcl.IsRuntimeAsyncIntrinsic(method))
                {
                    AwaitRuntimeCall(method);
                    return;
                }
                var args = new object?[method.Parameters.Count];
                for (int i = args.Length - 1; i >= 0; i--)
                {
                    args[i] = Pop();
                }

                if (code == Code.Newobj)
                {
                    stack.Push(Vm.NewObject(method, generics, args, cilCallSite: true));
                    return;
                }
                var target = method.HasThis ? Pop() : null;
                if (code == Code.Callvirt && target is null)
                {
                    throw new NullReferenceException();
                }

                var constraint = CallConstraint();
                if (IsTailCall())
                {
                    Transfer(method, generics, target, args, code == Code.Callvirt, constraint);
                    return;
                }
                var value = Vm.Call(method, generics, target, args, code == Code.Callvirt, constraint);
                var returnType = Vm.ResultType(method, generics);
                if (returnType.MetadataType != MetadataType.Void)
                {
                    Load(value, returnType);
                }
            }

            private TypeReference? CallConstraint()
            {
                for (var prefix = current.Previous; prefix?.OpCode.OpCodeType == OpCodeType.Prefix; prefix = prefix.Previous)
                {
                    if (prefix.OpCode.Code == Code.Constrained)
                    {
                        return (TypeReference)prefix.Operand;
                    }
                }

                return null;
            }

            private void Field(FieldReference field, Code code)
            {
                bool isStatic = code is Code.Ldsfld or Code.Stsfld or Code.Ldsflda;
                bool writing = code is Code.Stfld or Code.Stsfld;
                var value = writing ? Pop() : null;
                var target = isStatic ? null : Pop() ?? throw new NullReferenceException();
                var owner = Vm.ResolveType(field.DeclaringType, generics);
                if (owner.IsValueType && target is VmReference reference)
                    target = reference.ByteView ?? (reference.Value is VmPointer pointed ? pointed : target);
                if (code is Code.Ldflda or Code.Ldsflda && Vm.RuntimeFieldAddress(field, owner, target) is { } boundAddress)
                {
                    stack.Push(boundAddress);
                    return;
                }
                if (target is VmPointer block)
                {
                    var fieldType = Vm.FieldType(field, generics);
                    if (code == Code.Ldfld && Vm.TryReadRuntimeField(field, owner, block, out var contents))
                    {
                        Load(contents, fieldType);
                        return;
                    }
                    var address = Vm.MemoryAddress(block.Add(Vm.MemoryFieldOffset(owner, field.Name)), fieldType);
                    if (writing)
                    {
                        address.Value = value;
                    }
                    else if (code == Code.Ldflda)
                    {
                        stack.Push(address);
                    }
                    else
                    {
                        Load(address.Value, fieldType);
                    }

                    return;
                }
                if (writing)
                {
                    Vm.WriteField(field, generics, target, value, Method);
                }
                else if (code is Code.Ldflda or Code.Ldsflda)
                {
                    if (!isStatic && Vm.InlineShape(owner) is { } shape && shape.Field?.Name == field.Name &&
                        ManagedVm.TypeKey(Vm.FieldType(field, generics)) == ManagedVm.TypeKey(shape.Element))
                    {
                        var source = target as VmReference ?? Vm.Unbox(target, owner, GenericContext.Empty).Typed(owner);
                        stack.Push(new VmInlineBuffer(Vm, source, shape).Address(0));
                        return;
                    }
                    if (isStatic && Vm.RvaFieldAddress(owner, field, Method) is { } data)
                    {
                        stack.Push(data);
                        return;
                    }
                    var info = Vm.FieldAddressInfo(owner, field, Method);
                    var parent = target as VmReference ?? ManagedBcl.TupleAddress(target);
                    stack.Push(new TypedStorageReference(() => Vm.ReadField(field, generics, target), v => Vm.WriteField(field, generics, target, v),
                        info.Element, target ?? Vm, info.Location,
                        parent != null && owner.IsValueType
                            ? () => Vm.AsPointer(parent).Add(Vm.MemoryFieldOffset(owner, field.Name)) : null,
                        readOnly: info.ReadOnly || target is VmReference { IsReadOnly: true } && owner.IsValueType,
                        readNullablePayload: ManagedVm.NullableElement(info.Element) != null && ManagedBcl.IsValueTuple(owner)
                            ? () => ManagedBcl.ReadTupleNullablePayload(target, field.Name) : null));
                }
                else
                {
                    Load(Vm.ReadField(field, generics, target), Vm.FieldType(field, generics));
                }
            }

            private Array PopArray() => Pop() switch
            {
                null => throw new NullReferenceException(),
                Array array => array,
                _ => throw Invalid("Expected an array")
            };

            private void ArrayInstruction(Code code, TypeReference? elementType)
            {
                bool store = code is Code.Stelem_Any or Code.Stelem_I or Code.Stelem_I1 or Code.Stelem_I2
                    or Code.Stelem_I4 or Code.Stelem_I8 or Code.Stelem_R4 or Code.Stelem_R8 or Code.Stelem_Ref;
                var value = store ? Pop() : null;
                int index = PopIndex();
                var array = PopArray();
                if ((uint)index >= (uint)array.Length)
                {
                    throw new IndexOutOfRangeException();
                }

                void Write(object? v)
                {
                    var actual = Vm.ArrayElementType(array) ?? elementType;
                    v = Vm.PublishString(v);
                    StoreElement(array, index, actual is null ? v : Vm.ConvertValue(v, actual, generics));
                }
                if (store)
                {
                    if (value is not null && Vm.ArrayElementType(array) is { } type &&
                        (code == Code.Stelem_Ref || code == Code.Stelem_Any && !type.IsValueType) &&
                        !Vm.IsInstance(value, type, generics))
                    {
                        throw new ArrayTypeMismatchException();
                    }

                    Write(value);
                }
                else if (code == Code.Ldelema)
                {
                    var actual = Vm.ArrayElementType(array);
                    var requested = Vm.ResolveType(elementType!, generics);
                    if (actual != null && ManagedVm.TypeKey(actual) != ManagedVm.TypeKey(requested) &&
                        !(Vm.IntegerArrayElementSize(actual) is > 0 and var size && size == Vm.IntegerArrayElementSize(requested)) &&
                        current.Previous?.OpCode.Code != Code.Readonly)
                    {
                        throw new ArrayTypeMismatchException();
                    }

                    stack.Push(new VmReference(() => array.GetValue(index), Write, requested, array, index,
                        readOnly: current.Previous?.OpCode.Code == Code.Readonly));
                }
                else if (code == Code.Ldelem_Any)
                {
                    Load(array.GetValue(index), elementType!);
                }
                else if (code == Code.Ldelem_Ref)
                {
                    stack.Push(AsObject(array.GetValue(index)));
                }
                else if (code == Code.Ldelem_I && Vm.ArrayElementType(array)?.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr &&
                    array.GetValue(index) is VmPointer or VmReference or VmFunction)
                {
                    stack.Push(array.GetValue(index));
                }
                else
                {
                    stack.Push(LoadPrimitive(code, array.GetValue(index)));
                }
            }

            private static void StoreElement(Array array, int index, object? value)
            {
                // The CLI uses the same stelem.iN opcode for signed and unsigned slots.
                switch (array)
                {
                    case bool[] a: a[index] = Bits(value) != 0; break;
                    case byte[] a: a[index] = (byte)Bits(value); break;
                    case sbyte[] a: a[index] = (sbyte)Bits(value); break;
                    case char[] a: a[index] = (char)Bits(value); break;
                    case short[] a: a[index] = (short)Bits(value); break;
                    case ushort[] a: a[index] = (ushort)Bits(value); break;
                    case int[] a: a[index] = (int)Bits(value); break;
                    case uint[] a: a[index] = (uint)Bits(value); break;
                    case long[] a: a[index] = Bits(value); break;
                    case ulong[] a: a[index] = (ulong)Bits(value); break;
                    case nint[] a: a[index] = (nint)Bits(value); break;
                    case nuint[] a: a[index] = (nuint)Bits(value); break;
                    case float[] a: a[index] = (float)Float(value); break;
                    case double[] a: a[index] = Float(value); break;
                    default: array.SetValue(value, index); break;
                }
            }

            private object LoadPrimitive(Code code, object? value) => code switch
            {
                // Box each stack type explicitly: the common numeric type of these
                // switch arms would otherwise widen every indirect load to double.
                Code.Ldelem_I1 or Code.Ldind_I1 => (object)(int)(sbyte)Bits(value),
                Code.Ldelem_U1 or Code.Ldind_U1 => (object)(int)(byte)Bits(value),
                Code.Ldelem_I2 or Code.Ldind_I2 => (object)(int)(short)Bits(value),
                Code.Ldelem_U2 or Code.Ldind_U2 => (object)(int)(ushort)Bits(value),
                Code.Ldelem_I4 or Code.Ldind_I4 or Code.Ldelem_U4 or Code.Ldind_U4 => (object)(int)Bits(value),
                Code.Ldelem_I8 or Code.Ldind_I8 => (object)Bits(value),
                Code.Ldelem_I or Code.Ldind_I => Vm.NativeInteger(Bits(value), unsigned: false),
                Code.Ldelem_R4 or Code.Ldind_R4 => (object)(float)Float(value),
                Code.Ldelem_R8 or Code.Ldind_R8 => (object)Float(value),
                _ => throw new VmFaultException($"Invalid primitive load '{code}'.")
            };
        }
    }
}
