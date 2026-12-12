using Mono.Cecil;
using Mono.Cecil.Cil;
#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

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

        internal static object? Execute(ManagedVm vm, MethodDefinition method, GenericContext generics,
            object? target, object?[] args, GuestVariableArgument[]? optional = null, FrameCache? cache = null)
        {
            vm.CheckHostStack();
            if (!method.HasBody)
            {
                throw new VmFaultException($"No managed method body for '{method.FullName}'.");
            }

            if (cache != null) return cache.Execute(vm, method, target, args);
            var frame = new Frame(vm, method, generics, target, args, optional);
            return ManagedVm.IsRuntimeAsync(method) ? frame.StartRuntimeAsync() : frame.Run();
        }

        // One idle frame per eligible closed, synchronous MethodDef in this VM.
        // An executing frame is never available to recursive or reentrant calls.
        internal sealed class FrameCache(WidePlan? wide)
        {
            private Frame? idle;
            internal bool HasIdleWideFrame => wide != null && idle != null;
            internal bool ReadsFieldOnly { get; private init; }
            internal FieldDefinition? ScalarField { get; private init; }
            internal WideKind ScalarKind { get; private init; }
            private WideKind[]? stackParameters;
            internal bool CanTakeStack => idle != null && stackParameters != null;

            internal static FrameCache? Create(ManagedVm vm, MethodDefinition method)
            {
                var body = method.Body;
                if (body.HasExceptionHandlers || body.Instructions.Count > 128 || body.MaxStackSize > 32 || body.Variables.Count > 16 ||
                    method.Parameters.Count > 8 || method.ReturnType.IsByReference)
                    return null;
                foreach (var instruction in body.Instructions)
                {
                    if (instruction.OpCode.Code is Code.Localloc or Code.Arglist or Code.Jmp or Code.Tail)
                        return null;
                    // Only consider addresses immediately consumed by a direct call.
                    // Verify the binding at execution before reusing the frame.
                    if (instruction.OpCode.Code is (Code.Ldarga or Code.Ldarga_S or Code.Ldloca or Code.Ldloca_S) &&
                        instruction.Next is not { OpCode.Code: Code.Call, Operand: MethodDefinition { HasThis: true, Parameters.Count: 0 }
                            or MethodReference { Name: "BigMul", HasThis: false } } &&
                        !IsComparison(instruction.Next))
                        return null;
                }
                var getter = !method.IsStatic && method.DeclaringType.IsValueType &&
                    method.Parameters.Count == 0 && method.ReturnType.IsValueType &&
                    body.Instructions is [
                        { OpCode.Code: Code.Ldarg_0 },
                        { OpCode.Code: Code.Ldfld, Operand: FieldDefinition { IsStatic: false } field },
                        { OpCode.Code: Code.Ret }] && field.DeclaringType == method.DeclaringType &&
                    field.FieldType == method.ReturnType;
                var scalar = ScalarAccess(method, getter);
                var cache = new FrameCache(WidePlan.Create(vm, method))
                {
                    ReadsFieldOnly = getter,
                    ScalarField = scalar,
                    ScalarKind = scalar == null ? WideKind.None : WideValue.Kind(scalar.FieldType)
                };
                // Keep Int32Plan dispatch and non-value signatures on the normal path.
                if (method.IsStatic && !method.HasThis && !method.ExplicitThis && method.Parameters.Count != 0 &&
                    method.CallingConvention == MethodCallingConvention.Default &&
                    !Int32Plan.HasSignature(method) && method.Parameters.All(p =>
                        p.ParameterType is TypeDefinition { IsValueType: true, IsEnum: false, IsExplicitLayout: false } ||
                        WideValue.Kind(p.ParameterType) is WideKind.Signed or WideKind.Unsigned))
                    cache.stackParameters = method.Parameters.Select(p => WideValue.Kind(p.ParameterType)).ToArray();
                return cache;
            }

            private static FieldDefinition? ScalarAccess(MethodDefinition method, bool getter)
            {
                var owner = method.DeclaringType;
                if (!method.HasThis || method.IsStatic || method.ExplicitThis || method.Body.HasVariables ||
                    method.CallingConvention != MethodCallingConvention.Default ||
                    !owner.IsValueType || owner.IsEnum || owner.IsExplicitLayout || method.IsSynchronized)
                    return null;

                FieldDefinition field;
                if (getter && !method.IsConstructor)
                    field = (FieldDefinition)method.Body.Instructions[1].Operand;
                else if (method.IsConstructor && method.Name == ".ctor" && method.ReturnType.MetadataType == MetadataType.Void &&
                    method.Parameters.Count == 1 && method.Body.Instructions is [
                        { OpCode.Code: Code.Ldarg_0 }, { OpCode.Code: Code.Ldarg_1 },
                        { OpCode.Code: Code.Stfld, Operand: FieldDefinition { IsStatic: false } output },
                        { OpCode.Code: Code.Ret }] && output.DeclaringType == owner &&
                    output.FieldType == method.Parameters[0].ParameterType)
                    field = output;
                else return null;

                return !field.IsLiteral && !field.HasConstant && field.RVA == 0 &&
                    WideValue.Kind(field.FieldType) is (WideKind.Signed or WideKind.Unsigned) &&
                    !owner.CustomAttributes.Any(a => a.AttributeType.Name == "InlineArrayAttribute")
                    ? field : null;
            }

            internal object? Execute(ManagedVm vm, MethodDefinition method, object? target, object?[] args)
            {
                var frame = idle;
                idle = null;
                var plan = vm.CanEnterWideCall ? wide : null;
                if (frame == null)
                    frame = new Frame(vm, method, GenericContext.Empty, target, args, null) { Reusable = true };
                else
                    frame.Restart(target, args, plan != null);

                return Run(frame, plan);
            }

            internal object? ExecuteStack(ManagedVm vm, EvaluationStack stack, out bool pushed)
            {
                var plan = vm.CanEnterWideCall ? wide : null;
                if (plan != null && stack.TryTakeWide(stackParameters!, out var buffer, out int slot))
                {
                    ExecuteWide(buffer, slot);
                    stack.PushNumber(buffer[slot], plan.Result);
                    pushed = true;
                    return null;
                }
                pushed = false;
                var frame = idle!;
                idle = null;
                frame.RestartFromStack(stack, stackParameters!, plan != null);
                return Run(frame, plan);
            }

            private object? Run(Frame frame, WidePlan? plan)
            {
                // Exceptions discard the frame with all its unwinding state.
                var value = frame.Run(wide: plan);
                if (!frame.Reusable) return value;
                frame.ReleaseValues();
                idle = frame;
                return value;
            }

            internal void ExecuteWide(WideValue[] caller, int slot)
            {
                var frame = idle!;
                idle = null;
                frame.Run(wide: wide, numericCaller: caller, slot: slot);
                frame.ReleaseValues();
                idle = frame;
            }
        }

        private static bool IsComparison(Instruction? load) =>
            load is { OpCode.Code: >= Code.Ldarg_0 and <= Code.Ldarg_3,
                Next: { OpCode.Code: Code.Call, Operand: MethodReference { Name: "CompareTo", HasThis: true } } };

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
            internal bool Reusable;
            private VmReference?[]? addresses;
            private readonly EvaluationStack stack = new();
            private readonly bool filter;
            private readonly bool emitted;
            private readonly int maxStack;
            private Frame? caller;
            private Instruction? next;
            private Instruction current = null!;
            private bool finished;
            private bool volatileAccess;
            private bool stackReturn;
            private List<VmMemoryBlock>? stackBlocks;
            private object? result;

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

                // Dispatch already owns a converted copy of the parameters.
                arguments = args;
                if (method.HasThis)
                {
                    arguments = new object?[args.Length + 1];
                    arguments[0] = target;
                    args.CopyTo(arguments, 1);
                }

                var body = method.Body;
                maxStack = Math.Max(8, body.MaxStackSize);
                locals = body.HasVariables ? new object?[body.Variables.Count] : [];
                StartBody(body);
            }

            internal void Restart(object? target, object?[] args, bool numeric)
            {
                if (Method.HasThis) arguments[0] = target;
                if (args.Length != 0) args.CopyTo(arguments, Method.HasThis ? 1 : 0);
                if (!numeric) StartBody(Method.Body);
            }

            internal void RestartFromStack(EvaluationStack source, WideKind[] kinds, bool numeric)
            {
                stackReturn = true;
                // A body that needs addressable argument slots can still take
                // exact numeric operands directly. Box once per independent slot.
                if (!numeric && kinds[0] != WideKind.None && source.TryTakeWide(kinds, out var words, out int slot))
                {
                    for (int i = 0; i < arguments.Length; i++)
                        arguments[i] = words[slot + i].Box(kinds[i]);
                    StartBody(Method.Body);
                    return;
                }
                // Preserve IL pop order, then convert parameters left to right.
                // WidePlan immediately transfers exact arguments into value slots.
                for (int i = arguments.Length - 1; i >= 0; i--)
                {
                    var value = source.Pop();
                    arguments[i] = value is GuestObject.ScalarValue ? value : Unwrap(Vm.PublishedString(value));
                }
                for (int i = 0; i < arguments.Length; i++)
                {
                    var item = arguments[i];
                    var type = Method.Parameters[i].ParameterType;
                    if (item is GuestObject.ScalarValue snapshot)
                    {
                        if (snapshot.Field.DeclaringType == type) continue;
                        item = new GuestObject(snapshot);
                    }
                    if (kinds[i] != WideKind.None && WideValue.TryRead(item, kinds[i], out var word))
                        arguments[i] = numeric ? item : word.Box(kinds[i]);
                    else if (item is GuestObject { IsStruct: true } value && value.Type == type)
                        arguments[i] = Vm.Copy(value);
                    else
                        arguments[i] = Vm.ConvertValue(item, type, GenericContext.Empty);
                }
                if (!numeric) StartBody(Method.Body);
            }

            internal void ReleaseValues()
            {
                Array.Clear(arguments, 0, arguments.Length);
                Array.Clear(locals, 0, locals.Length);
                result = null;
                current = null!;
                finished = false;
                stackReturn = false;
                volatileAccess = false;
                // A successful ret already checked that the evaluation stack is empty.
            }

            private void StartBody(MethodBody body)
            {
                if (body.HasVariables)
                {
                    foreach (var local in body.Variables)
                        locals[local.Index] = Vm.Default(local.VariableType, generics);
                }

                next = body.Instructions.Count == 0 ? null : body.Instructions[0];
            }

            private Frame(Frame owner, Instruction start, object? thrown)
            {
                Vm = owner.Vm;
                Method = owner.Method;
                emitted = owner.emitted;
                maxStack = owner.maxStack;
                generics = owner.generics;
                arguments = owner.arguments;
                variableArguments = owner.variableArguments;
                locals = owner.locals;
                next = start;
                filter = true;
                stack.Push(thrown);
            }

            private WideValue[]? wideSlots;

            internal object? Run(ManagedBcl.RuntimeAwait? resumedAwait = null, WidePlan? wide = null,
                WideValue[]? numericCaller = null, int slot = 0)
            {
                caller = active;
                active = this;
                try
                {
                    if (wide != null)
                    {
                        try { return wide.Run(Vm, arguments, ref wideSlots, ref current, numericCaller, slot); }
                        catch (Exception error) when (Catchable(error))
                        {
                            BeginException(error as Propagation ?? Search(error));
                        }
                    }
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
                        if (stack.Count > maxStack)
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
                            Vm.ReleaseMarshalOwner(block);
                            block.Release();
                        }
                        stackBlocks = null;
                    }

                    active = caller;
                    caller = null;
                }
            }

            private VmFaultException Invalid(string message) =>
                new($"{message} in '{Method.FullName}' at IL_{current?.Offset ?? 0:X4}.");

            // Immutable snapshots may move between IL slots. Every general IL
            // consumer gets its own mutable object, including box and unbox.
            private object? PopRaw()
            {
                if (stack.Count == 0) throw Invalid("Empty evaluation stack");
                var value = stack.Pop();
                return value is GuestObject.ScalarValue snapshot ? new GuestObject(snapshot) : Vm.PublishedString(value);
            }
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

            private void Load(object? value, TypeReference type, bool resolved = false)
            {
                // Closed scalar slots need no conversion. Numeric loads copy
                // bits and only materialize a box for general IL consumers.
                if (type.IsValueType && type is not (TypeSpecification or GenericParameter))
                {
                    if (value is GuestObject.ScalarValue)
                    {
                        stack.Push(value);
                        return;
                    }
                    if (value is GuestObject { IsStruct: true } item && item.Type == type && item.Snapshot is { } snapshot)
                    {
                        stack.Push(snapshot);
                        return;
                    }
                    if (value is int or long or float or double)
                    {
                        stack.Push(value);
                        return;
                    }
                    if (value is Int128 signed) { stack.PushNumber(signed, WideKind.Signed); return; }
                    if (value is UInt128 unsigned) { stack.PushNumber(unsigned, WideKind.Unsigned); return; }
                }
                if (!resolved) type = Vm.ResolveType(type, generics);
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
                locals[index] = PopForStorage(Method.Body.Variables[index].VariableType);

            private object? PopForStorage(TypeReference type)
            {
                if (stack.HoldsNumber(type)) return stack.Pop();
                if (stack.Snapshot is { } snapshot && snapshot.Field.DeclaringType == type)
                {
                    stack.Drop();
                    return new GuestObject(snapshot);
                }
                return Vm.ConvertValue(Pop(), type, generics);
            }

            private void PushSlotAddressOrRead(object?[] storage, int index, TypeReference type)
            {
                // Consume the address and argument only when both are exact
                // Int128 slots and the instance call was bound previously.
                if (!emitted && stack.Count + 2 <= maxStack && !volatileAccess && IsComparison(next) &&
                    current.Previous?.OpCode.OpCodeType != OpCodeType.Prefix && storage[index] is Int128 left &&
                    Vm.ScalarBinding((MethodReference)next!.Next.Operand)?.Op == ScalarOp.Compare)
                {
                    int arg = next.OpCode.Code - Code.Ldarg_0;
                    if (arg < arguments.Length && arguments[arg] is Int128 right &&
                        WideValue.Kind(type) == WideKind.Signed && WideValue.Kind(ArgType(arg)) == WideKind.Signed &&
                        Vm.CanFuseCall(3))
                    {
                        next = next.Next.Next;
                        Vm.Tick(); // ldarg
                        Vm.Tick(); // call
                        Vm.Tick(); // dispatch
                        stack.Push(left.CompareTo(right));
                        return;
                    }
                }
                if (!emitted && type.MetadataType == MetadataType.Int64 && stack.Count < maxStack && !volatileAccess &&
                    current.Previous?.OpCode.OpCodeType != OpCodeType.Prefix &&
                    next is { OpCode.Code: Code.Call, Operand: MethodReference { Name: "BigMul" } site } &&
                    TryBigMul(site, storage, index, out var high))
                {
                    next = next.Next;
                    stack.Push(high);
                    return;
                }
                // ldarga/ldloca followed by a proven getter consumes the address
                // immediately. A branch to the call still uses ordinary dispatch.
                if (!emitted && stack.Count < maxStack && !volatileAccess && current.Previous?.OpCode.OpCodeType != OpCodeType.Prefix &&
                    next is { OpCode.Code: Code.Call, Operand: MethodDefinition read } &&
                    read.DeclaringType == type && Vm.TryScalarAccess(read, storage[index], false, stack))
                {
                    next = next.Next;
                    return;
                }
                // A real managed address can expose adjacent slots via a pointer.
                // Materialize the whole argument array before publishing it.
                if (stackReturn && storage == arguments)
                    for (int i = 0; i < arguments.Length; i++)
                        if (arguments[i] is GuestObject.ScalarValue snapshot)
                            arguments[i] = new GuestObject(snapshot);
                if (Reusable && next?.Operand is MethodDefinition getter && Vm.IsDirectFieldRead(getter))
                {
                    addresses ??= new VmReference?[arguments.Length + locals.Length];
                    int slot = storage == arguments ? index : arguments.Length + index;
                    stack.Push(addresses[slot] ??= CreateAddress(storage, index, type));
                    return;
                }
                // The address can outlive this call. Do not clear or reuse its storage.
                Reusable = false;
                stack.Push(CreateAddress(storage, index, type));
            }

            private VmReference CreateAddress(object?[] storage, int index, TypeReference type) =>
                new TypedStorageReference(() => storage[index], v => storage[index] = Vm.ConvertValue(v, type, generics),
                    Vm.ResolveType(type, generics), storage, index);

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
                        if (stack.Count == 0)
                        {
                            throw Invalid("Cannot duplicate an empty stack");
                        }

                        if (stack.TryDuplicateNumber()) return;
                        var top = stack.Peek();
                        stack.Push(top is GuestObject.ScalarValue ? top : Vm.Copy(top)); return;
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
                            arguments[index] = PopForStorage(ArgType(index));
                            return;
                        }
                    case Code.Ldarga:
                    case Code.Ldarga_S:
                        {
                            int index = ArgumentIndex(instruction);
                            PushSlotAddressOrRead(arguments, index, ArgType(index));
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
                            PushSlotAddressOrRead(locals, variable.Index, variable.VariableType);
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
                        stack.Push(ManagedBcl.MetadataToken(Vm, operand, generics)); return;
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
                            if (stack.Snapshot is { } snapshot && snapshot.Field.DeclaringType == returnType)
                            {
                                stack.Drop();
                                result = stackReturn ? snapshot : new GuestObject(snapshot);
                            }
                            else if (stack.HoldsNumber(returnType)) result = stack.Pop();
                            else result = Vm.ConvertValue(Vm.PublishString(Pop()), returnType, generics);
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
                if (code == Code.Newobj && !emitted && current.Previous?.OpCode.OpCodeType != OpCodeType.Prefix &&
                    method is MethodDefinition ctor && Vm.TryScalarAccess(ctor, null, true, stack)) return;
                if (code == Code.Call && !method.HasThis && current.Previous?.OpCode.OpCodeType != OpCodeType.Prefix &&
                    method.DeclaringType.Name is "Int128" or "UInt128" && Vm.TryWideOperator(method, stack))
                    return;
                if (code == Code.Call && !emitted && method is not MethodDefinition &&
                    current.Previous?.OpCode.OpCodeType != OpCodeType.Prefix && TryScalarCall(method))
                    return;
                if ((runtimeAsync != null || filter && ManagedVm.IsRuntimeAsync(Method)) &&
                    code == Code.Call && ManagedBcl.IsRuntimeAsyncIntrinsic(method))
                {
                    AwaitRuntimeCall(method);
                    return;
                }
                if (code == Code.Call && !emitted && current.Previous?.OpCode.OpCodeType != OpCodeType.Prefix &&
                    method is MethodDefinition { IsStatic: true } callee &&
                    Vm.TryStackCall(callee, stack, out var returned, out var pushed))
                {
                    if (pushed) return;
                    if (returned is GuestObject.ScalarValue) stack.Push(returned);
                    else LoadResult(method, returned, directCall: true);
                    return;
                }
                var args = method.Parameters.Count == 0 ? Array.Empty<object?>() : new object?[method.Parameters.Count];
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
                var value = Vm.Call(method, generics, target, args, code == Code.Callvirt, constraint, ownsArguments: true);
                LoadResult(method, value, code == Code.Call && constraint == null &&
                    (method is MethodDefinition { IsStatic: true } || target is VmReference));
            }

            private void LoadResult(MethodReference method, object? value, bool directCall)
            {
                var returnType = Vm.ResultType(method, generics);
                if (returnType.MetadataType != MetadataType.Void)
                {
                    // A cached direct body already copied its result at ret. Transfer
                    // that copy only for exact stack representations without nested
                    // storage, where another copy cannot incur a block charge.
                    if (directCall && method is MethodDefinition direct && returnType.MetadataType == MetadataType.ValueType &&
                        (value is Int128 or UInt128 && ManagedBcl.IsWideNumericType(returnType) ||
                         value is GuestObject { IsStruct: true, HasSingleScalar: true } item && item.Type == returnType) &&
                        Vm.HasCachedBody(direct))
                        stack.Push(value);
                    else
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
                if (code is Code.Ldfld or Code.Stfld or Code.Ldsfld && !emitted)
                {
                    if (field is FieldDefinition direct && direct.IsStatic == isStatic &&
                        Vm.TryDirectField(direct, target, writing, ref value, out var resolved))
                    {
                        if (!writing) Load(value, resolved!, resolved: true);
                        return;
                    }
                    if (code == Code.Ldfld && target is ManagedBcl.GuestTuple tuple &&
                        ManagedBcl.DirectTupleIndex(field, tuple) is int index)
                    {
                        Load(tuple.GetItem(index), tuple.Fields[index]);
                        return;
                    }
                }
                if (target is VmPointer block)
                {
                    var owner = Vm.ResolveType(field.DeclaringType, generics);
                    var fieldType = Vm.FieldType(field, generics);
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
                    FieldAddress(field, target, isStatic);
                }
                else
                {
                    Load(Vm.ReadField(field, generics, target), Vm.FieldType(field, generics));
                }
            }

            // Only address-taking instructions need a closure over the receiver.
            private void FieldAddress(FieldReference field, object? target, bool isStatic)
            {
                var owner = Vm.ResolveType(field.DeclaringType, generics);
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

            private static object LoadPrimitive(Code code, object? value) => code switch
            {
                // Box each stack type explicitly: the common numeric type of these
                // switch arms would otherwise widen every indirect load to double.
                Code.Ldelem_I1 or Code.Ldind_I1 => (object)(int)(sbyte)Bits(value),
                Code.Ldelem_U1 or Code.Ldind_U1 => (object)(int)(byte)Bits(value),
                Code.Ldelem_I2 or Code.Ldind_I2 => (object)(int)(short)Bits(value),
                Code.Ldelem_U2 or Code.Ldind_U2 => (object)(int)(ushort)Bits(value),
                Code.Ldelem_I4 or Code.Ldind_I4 or Code.Ldelem_U4 or Code.Ldind_U4 => (object)(int)Bits(value),
                Code.Ldelem_I8 or Code.Ldind_I8 => (object)Bits(value),
                Code.Ldelem_I or Code.Ldind_I => (object)(nint)Bits(value),
                Code.Ldelem_R4 or Code.Ldind_R4 => (object)(float)Float(value),
                Code.Ldelem_R8 or Code.Ldind_R8 => (object)Float(value),
                _ => throw new VmFaultException($"Invalid primitive load '{code}'.")
            };
        }
    }
}
