using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter;

// A closed numeric method can use the same operator bindings as the object
// interpreter, with unboxed arguments, locals and evaluation-stack slots.
// This plan is only built for the VM's validated, bounded FrameCache entries.
internal sealed class WidePlan
{
    private struct Op
    {
        internal Instruction Source;
        internal Code Code;
        internal int Index;
        internal int Slot;
        internal bool StoreBoolean;
        internal WideKind Result;
        internal ManagedBcl.WideOperator? Operator;
        internal WideKind[]? Arguments;
    }

    private readonly Op[] ops;
    private readonly WideKind[] parameters;
    private readonly bool[] booleanParameters;
    private readonly int locals;
    private readonly int stackStart;
    private readonly int stackLimit;
    private readonly WideKind result;
    internal WideKind Result => result;
    private readonly bool returnsBool;

    private WidePlan(MethodDefinition method)
    {
        var body = method.Body;
        ops = new Op[body.Instructions.Count];
        parameters = method.Parameters.Select(p => Storage(p.ParameterType)).ToArray();
        booleanParameters = method.Parameters.Select(p => p.ParameterType.MetadataType == MetadataType.Boolean).ToArray();
        locals = body.Variables.Count;
        stackStart = parameters.Length + locals;
        stackLimit = Math.Max(8, body.MaxStackSize);
        result = Storage(method.ReturnType);
        returnsBool = method.ReturnType.MetadataType == MetadataType.Boolean;
    }

    // Narrow storage would require truncating on every store. It can still
    // occur as an operator input, where the binding performs the conversion.
    private static WideKind Storage(TypeReference type) =>
        type is TypeSpecification or GenericParameter || type.MetadataType is MetadataType.Byte or MetadataType.UInt32 or MetadataType.UInt64
            ? WideKind.None : WideValue.Kind(type);

    private static bool ScalarCall(MethodDefinition method) =>
        method.IsStatic && !method.HasThis && !method.ExplicitThis && !method.HasGenericParameters &&
        !method.IsConstructor && method.CallingConvention == MethodCallingConvention.Default &&
        method.Parameters.Count <= 8 && Storage(method.ReturnType) != WideKind.None;

    internal static WidePlan? Create(ManagedVm vm, MethodDefinition method)
    {
        if (!ScalarCall(method) || method.Body.Instructions.Count == 0 ||
            !method.Parameters.Any(p => Storage(p.ParameterType) is WideKind.Signed or WideKind.Unsigned))
            return null;
        var plan = new WidePlan(method);
        if (plan.parameters.Contains(WideKind.None) || method.Body.Variables.Any(v => Storage(v.VariableType) == WideKind.None))
            return null;
        return plan.Decode(vm, method) ? plan : null;
    }

    // Each reachable instruction has exactly one incoming stack shape, including
    // signedness. Invalid joins, unsupported calls and prefixes use ordinary IL.
    private bool Decode(ManagedVm vm, MethodDefinition method)
    {
        var body = method.Body;
        var incoming = new WideKind[ops.Length][];
        var pending = new Queue<int>();
        var stack = new List<WideKind>(stackLimit);
        bool Enqueue(int index)
        {
            if ((uint)index >= (uint)ops.Length || stack.Count > stackLimit) return false;
            if (incoming[index] != null) return stack.SequenceEqual(incoming[index]);
            incoming[index] = stack.ToArray();
            pending.Enqueue(index);
            return true;
        }
        bool Pop(WideKind expected)
        {
            if (stack.Count == 0 || stack[^1] != expected) return false;
            stack.RemoveAt(stack.Count - 1);
            return true;
        }

        Enqueue(0);
        while (pending.Count != 0)
        {
            int pc = pending.Dequeue();
            stack.Clear();
            stack.AddRange(incoming[pc]);
            var source = body.Instructions[pc];
            var code = source.OpCode.Code;
            var operand = source.Operand;
            ref var op = ref ops[pc];
            op.Source = source;
            op.Code = code;
            switch (code)
            {
                case Code.Nop: break;
                case >= Code.Ldarg_0 and <= Code.Ldarg_3:
                case Code.Ldarg or Code.Ldarg_S:
                case Code.Starg or Code.Starg_S:
                    op.Index = operand is ParameterDefinition arg ? arg.Index : code - Code.Ldarg_0;
                    if ((uint)op.Index >= (uint)parameters.Length) return false;
                    if (code is Code.Starg or Code.Starg_S)
                    {
                        if (!Pop(parameters[op.Index])) return false;
                        op.Code = Code.Stloc; // Arguments and locals occupy the same slot array.
                        op.StoreBoolean = booleanParameters[op.Index];
                    }
                    else
                    {
                        op.Code = Code.Ldarg;
                        stack.Add(parameters[op.Index]);
                    }
                    break;
                case >= Code.Ldloc_0 and <= Code.Ldloc_3:
                case Code.Ldloc or Code.Ldloc_S:
                case >= Code.Stloc_0 and <= Code.Stloc_3:
                case Code.Stloc or Code.Stloc_S:
                    bool store = code is >= Code.Stloc_0 and <= Code.Stloc_3 or Code.Stloc or Code.Stloc_S;
                    int local = operand is VariableDefinition variable ? variable.Index : code - (store ? Code.Stloc_0 : Code.Ldloc_0);
                    if ((uint)local >= (uint)locals) return false;
                    var type = body.Variables[local].VariableType;
                    op.Index = parameters.Length + local;
                    op.Code = store ? Code.Stloc : Code.Ldarg;
                    if (store)
                    {
                        if (!Pop(Storage(type))) return false;
                        op.StoreBoolean = type.MetadataType == MetadataType.Boolean;
                    }
                    else stack.Add(Storage(type));
                    break;
                case >= Code.Ldc_I4_M1 and <= Code.Ldc_I4_8:
                case Code.Ldc_I4 or Code.Ldc_I4_S:
                    op.Code = Code.Ldc_I4;
                    op.Index = code == Code.Ldc_I4 ? (int)operand :
                        code == Code.Ldc_I4_S ? (sbyte)operand : (int)code - (int)Code.Ldc_I4_0;
                    stack.Add(WideKind.I4);
                    break;
                case Code.Ldsfld:
                    if (operand is not FieldDefinition { IsStatic: true, IsLiteral: false } field ||
                        field.DeclaringType != method.DeclaringType || field.HasConstant || field.RVA != 0) return false;
                    op.Result = Storage(field.FieldType);
                    if (op.Result is not (WideKind.Signed or WideKind.Unsigned)) return false;
                    stack.Add(op.Result);
                    break;
                case Code.Add or Code.Sub or Code.Ceq:
                    if (!Pop(WideKind.I4) || !Pop(WideKind.I4)) return false;
                    stack.Add(WideKind.I4);
                    break;
                case Code.Br or Code.Br_S or Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S:
                    if (operand is not Instruction target) return false;
                    op.Index = body.Instructions.IndexOf(target);
                    if (code is Code.Br or Code.Br_S)
                    {
                        if (!Enqueue(op.Index)) return false;
                        continue;
                    }
                    if (!Pop(WideKind.I4) || !Enqueue(op.Index)) return false;
                    break;
                case Code.Call:
                    if (operand is MethodDefinition callee && callee.DeclaringType == method.DeclaringType && ScalarCall(callee))
                    {
                        op.Arguments = callee.Parameters.Select(p => Storage(p.ParameterType)).ToArray();
                        for (int i = op.Arguments.Length - 1; i >= 0; i--)
                            if (!Pop(op.Arguments[i])) return false;
                        op.Result = Storage(callee.ReturnType);
                    }
                    else if (operand is MethodReference { DeclaringType.Name: "Int128" or "UInt128" } site &&
                        vm.WideBinding(site) is { } binding)
                    {
                        if ((binding.Right != WideKind.None && !Pop(binding.Right)) || !Pop(binding.Left)) return false;
                        op.Operator = binding;
                        op.Result = binding.Result;
                    }
                    else return false;
                    stack.Add(op.Result);
                    break;
                case Code.Ret:
                    if (!Pop(result) || stack.Count != 0) return false;
                    continue;
                default: return false;
            }
            op.Slot = stackStart + stack.Count - 1;
            if (!Enqueue(pc + 1)) return false;
        }
        return true;
    }

    private static WideValue Read(object? value, WideKind kind)
    {
        if (kind == WideKind.I4 && value is bool flag) return flag ? 1 : 0;
        if (WideValue.TryRead(value, kind, out var word)) return word;
        throw new VmFaultException("Unexpected numeric slot representation.");
    }

    internal object? Run(ManagedVm vm, object?[] args, ref WideValue[]? storage, ref Instruction current,
        WideValue[]? caller, int slot)
    {
        var data = storage ??= new WideValue[stackStart + stackLimit];
        for (int i = 0; i < parameters.Length; i++)
        {
            if (caller == null) data[i] = Read(args[i], parameters[i]);
            else if (booleanParameters[i]) data[i] = caller[slot + i].I4 != 0 ? 1 : 0;
            else data[i] = caller[slot + i];
        }
        if (locals != 0) Array.Clear(data, parameters.Length, locals);
        int pc = 0;
        while (true)
        {
            ref readonly var op = ref ops[pc++];
            current = op.Source;
            vm.Tick();
            int s = op.Slot;
            switch (op.Code)
            {
                case Code.Nop: break;
                case Code.Ldarg: data[s] = data[op.Index]; break;
                case Code.Stloc:
                    data[op.Index] = op.StoreBoolean ? (data[s + 1].I4 != 0 ? 1 : 0) : data[s + 1];
                    break;
                case Code.Ldc_I4: data[s] = op.Index; break;
                case Code.Ldsfld:
                    data[s] = Read(vm.ReadWideStatic((FieldDefinition)current.Operand), op.Result);
                    break;
                case Code.Add: data[s] = unchecked(data[s].I4 + data[s + 1].I4); break;
                case Code.Sub: data[s] = unchecked(data[s].I4 - data[s + 1].I4); break;
                case Code.Ceq: data[s] = data[s].I4 == data[s + 1].I4 ? 1 : 0; break;
                case Code.Br or Code.Br_S: pc = op.Index; break;
                case Code.Brfalse or Code.Brfalse_S: if (data[s + 1].I4 == 0) pc = op.Index; break;
                case Code.Brtrue or Code.Brtrue_S: if (data[s + 1].I4 != 0) pc = op.Index; break;
                case Code.Call:
                    if (op.Operator is { } binding)
                    {
                        vm.CheckHostStack();
                        vm.Tick(); // Normal dispatch charges a second tick.
                        data[s] = binding.Apply(data[s], binding.Right == WideKind.None ? default : data[s + 1]);
                    }
                    else if (!vm.TryWideCall((MethodDefinition)current.Operand, data, s))
                    {
                        // Cold and non-numeric callees use normal VM dispatch.
                        var kinds = op.Arguments!;
                        var values = new object?[kinds.Length];
                        for (int i = 0; i < values.Length; i++) values[i] = data[s + i].Box(kinds[i]);
                        var returned = vm.Call((MethodDefinition)current.Operand, GenericContext.Empty, null, values, ownsArguments: true);
                        data[s] = Read(returned, op.Result);
                    }
                    break;
                case Code.Ret:
                    var value = data[stackStart];
                    if (caller == null) return returnsBool ? value.I4 != 0 : value.Box(result);
                    caller[slot] = returnsBool ? (value.I4 != 0 ? 1 : 0) : value;
                    return null;
                default: throw new VmFaultException("Invalid numeric instruction.");
            }
        }
    }
}
