using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter;

// The same interpreter is compiled against the phone SDK and the regular host.
// No dynamic code, reflection dispatch, or per-instruction boxing.
internal interface IInt32Budget
{
    void Tick();
    void EnterCall();
    void Fault(MethodDefinition method, int instruction);
}

internal sealed class Int32Plan
{
    private struct Op
    {
        internal Code Code;
        internal int Operand;
        internal Int32Plan? Target;
    }

    private readonly MethodDefinition method;
    private readonly Op[] code;
    private readonly int arguments;
    private readonly int locals;
    internal int Slots { get; private set; }
    internal int Depth { get; private set; } = 1;

    private Int32Plan(MethodDefinition method)
    {
        this.method = method;
        arguments = method.Parameters.Count;
        locals = method.Body.Variables.Count;
        code = new Op[method.Body.Instructions.Count];
    }

    internal static bool HasSignature(MethodDefinition method)
    {
        if (!method.IsStatic || method.HasThis || method.ExplicitThis || method.HasGenericParameters ||
            method.DeclaringType.HasGenericParameters || method.CallingConvention != MethodCallingConvention.Default ||
            method.ReturnType.MetadataType != MetadataType.Int32 || method.Parameters.Count > 32) return false;
        foreach (var parameter in method.Parameters)
            if (parameter.ParameterType.MetadataType != MetadataType.Int32) return false;
        return true;
    }

    internal static Int32Plan? TryCreate(MethodDefinition root, Func<MethodDefinition, bool> allowed)
    {
        // Bound both preparation and the host stack. A pending null entry rejects cycles.
        var seen = new Dictionary<MethodDefinition, Int32Plan?>();
        int remaining = 2048;
        return Visit(root, 1);

        Int32Plan? Visit(MethodDefinition method, int depth)
        {
            if (depth > 8 || method.DeclaringType != root.DeclaringType) return null;
            if (seen.TryGetValue(method, out var cached)) return cached;
            if (!HasSignature(method) || !method.IsIL || !method.IsManaged || method.IsInternalCall ||
                method.IsPInvokeImpl || method.IsSynchronized || method.IsAbstract || method.IsConstructor ||
                ((int)method.ImplAttributes & 0x2000) != 0 || !method.HasBody || !allowed(method)) return null;
            var body = method.Body;
            if (body.HasExceptionHandlers || body.MaxStackSize > 128 || body.Variables.Count > 128 ||
                body.Instructions.Count == 0 || body.Instructions.Count > remaining) return null;
            foreach (var local in body.Variables)
                if (local.VariableType.MetadataType != MetadataType.Int32) return null;
            remaining -= body.Instructions.Count;
            seen.Add(method, null);
            var plan = new Int32Plan(method);
            if (!plan.Decode(target => Visit(target, depth + 1)) || plan.Depth > 8) return null;
            return seen[method] = plan;
        }
    }

    // Each reachable instruction has one proven stack height. All slots have
    // the same type. Reject inconsistent joins, bad targets and fall-through.
    private bool Decode(Func<MethodDefinition, Int32Plan?> resolve)
    {
        var body = method.Body;
        int limit = Math.Max(8, body.MaxStackSize);
        var indexes = new Dictionary<Instruction, int>();
        var heights = new int[code.Length];
        var pending = new Queue<int>();
        for (int i = 0; i < code.Length; i++)
        {
            indexes.Add(body.Instructions[i], i);
            heights[i] = -1;
        }
        bool Enqueue(int index, int height)
        {
            if (index >= code.Length || height > limit) return false;
            if (heights[index] >= 0) return heights[index] == height;
            heights[index] = height;
            pending.Enqueue(index);
            return true;
        }

        int first = arguments + locals;
        Slots = first + limit;
        Enqueue(0, 0);
        while (pending.Count != 0)
        {
            int pc = pending.Dequeue();
            int height = heights[pc];
            var source = body.Instructions[pc];
            var operand = source.Operand;
            var kind = source.OpCode.Code;
            var op = new Op { Code = kind };
            int pop = 0, push = 0;
            switch (kind)
            {
                case Code.Nop: break;
                case >= Code.Ldc_I4_M1 and <= Code.Ldc_I4_8:
                case Code.Ldc_I4_S:
                case Code.Ldc_I4:
                    op.Code = Code.Ldc_I4;
                    op.Operand = kind == Code.Ldc_I4 ? (int)operand :
                        kind == Code.Ldc_I4_S ? (sbyte)operand : kind - Code.Ldc_I4_0;
                    push = 1;
                    break;
                case >= Code.Ldarg_0 and <= Code.Ldarg_3:
                case Code.Ldarg: case Code.Ldarg_S: case Code.Starg: case Code.Starg_S:
                    op.Operand = operand is ParameterDefinition arg ? arg.Index : kind - Code.Ldarg_0;
                    if ((uint)op.Operand >= (uint)arguments) return false;
                    if (kind is Code.Starg or Code.Starg_S) { op.Code = Code.Stloc; pop = 1; }
                    else { op.Code = Code.Ldloc; push = 1; }
                    break;
                case >= Code.Ldloc_0 and <= Code.Stloc_3:
                case Code.Ldloc: case Code.Ldloc_S: case Code.Stloc: case Code.Stloc_S:
                    bool store = kind is Code.Stloc or Code.Stloc_S or (>= Code.Stloc_0 and <= Code.Stloc_3);
                    int slot = operand is VariableDefinition local ? local.Index :
                        kind - (store ? Code.Stloc_0 : Code.Ldloc_0);
                    if ((uint)slot >= (uint)locals) return false;
                    op.Operand = arguments + slot;
                    if (store) { op.Code = Code.Stloc; pop = 1; }
                    else { op.Code = Code.Ldloc; push = 1; }
                    break;
                case Code.Pop: pop = 1; break;
                case Code.Dup: pop = 1; push = 2; break;
                case Code.Neg: case Code.Not: pop = push = 1; break;
                case Code.Add: case Code.Sub: case Code.Mul:
                case Code.And: case Code.Or: case Code.Xor:
                case Code.Shl: case Code.Shr: case Code.Shr_Un:
                case Code.Ceq: case Code.Clt: case Code.Cgt: case Code.Clt_Un: case Code.Cgt_Un:
                    pop = 2;
                    push = 1;
                    break;
                case >= Code.Br_S and <= Code.Blt_Un_S:
                case >= Code.Br and <= Code.Blt_Un:
                    if (operand is not Instruction target || !indexes.TryGetValue(target, out op.Operand)) return false;
                    // ECMA-335 lists the short and long branch families in matching order.
                    if (kind <= Code.Blt_Un_S) op.Code = Code.Br + (kind - Code.Br_S);
                    pop = op.Code == Code.Br ? 0 : op.Code is Code.Brtrue or Code.Brfalse ? 1 : 2;
                    if (height < pop || !Enqueue(op.Operand, height - pop)) return false;
                    break;
                case Code.Call:
                    if (operand is not MethodDefinition callee || resolve(callee) is not { } child) return false;
                    op.Target = child;
                    pop = child.arguments;
                    push = 1;
                    Depth = Math.Max(Depth, 1 + child.Depth);
                    Slots = Math.Max(Slots, first + height - pop + child.Slots);
                    break;
                case Code.Ret:
                    if (height != 1) return false;
                    break;
                default: return false;
            }
            if (height < pop || op.Code is not (Code.Br or Code.Ret) && !Enqueue(pc + 1, height - pop + push))
                return false;
            code[pc] = op;
        }
        foreach (int height in heights)
            if (height < 0) return false;
        return true;
    }

    // The caller's top N operands already occupy the child's argument slots.
    // Locals must be cleared on every call even when reusing this same window.
    internal int Run<T>(ref T budget, int[] data, int start = 0) where T : struct, IInt32Budget
    {
        int pc = 0, sp = start + arguments + locals;
        if (locals != 0) Array.Clear(data, start + arguments, locals);
        try
        {
            unchecked
            {
                while (true)
                {
                    budget.Tick();
                    var op = code[pc];
                    int n = op.Operand;
                    switch (op.Code)
                    {
                        case Code.Nop: break;
                        case Code.Ldc_I4: data[sp++] = n; break;
                        case Code.Ldloc: data[sp++] = data[start + n]; break;
                        case Code.Stloc: data[start + n] = data[--sp]; break;
                        case Code.Dup: data[sp] = data[sp - 1]; sp++; break;
                        case Code.Pop: sp--; break;
                        case Code.Neg: data[sp - 1] = -data[sp - 1]; break;
                        case Code.Not: data[sp - 1] = ~data[sp - 1]; break;
                        case Code.Add: sp--; data[sp - 1] += data[sp]; break;
                        case Code.Sub: sp--; data[sp - 1] -= data[sp]; break;
                        case Code.Mul: sp--; data[sp - 1] *= data[sp]; break;
                        case Code.And: sp--; data[sp - 1] &= data[sp]; break;
                        case Code.Or: sp--; data[sp - 1] |= data[sp]; break;
                        case Code.Xor: sp--; data[sp - 1] ^= data[sp]; break;
                        case Code.Shl: sp--; data[sp - 1] <<= data[sp]; break;
                        case Code.Shr: sp--; data[sp - 1] >>= data[sp]; break;
                        case Code.Shr_Un: sp--; data[sp - 1] = (int)((uint)data[sp - 1] >> data[sp]); break;
                        case Code.Ceq: case Code.Clt: case Code.Cgt: case Code.Clt_Un: case Code.Cgt_Un:
                            sp--;
                            data[sp - 1] = Compare(op.Code, data[sp - 1], data[sp]) ? 1 : 0;
                            break;
                        case Code.Br: pc = n; continue;
                        case Code.Brtrue: case Code.Brfalse:
                            pc = (data[--sp] != 0) == (op.Code == Code.Brtrue) ? n : pc + 1;
                            continue;
                        case >= Code.Beq and <= Code.Blt_Un:
                            sp -= 2;
                            pc = Compare(op.Code, data[sp], data[sp + 1]) ? n : pc + 1;
                            continue;
                        case Code.Call:
                            budget.EnterCall();
                            var child = op.Target!;
                            sp -= child.arguments;
                            data[sp] = child.Run(ref budget, data, sp);
                            sp++;
                            break;
                        case Code.Ret: return data[sp - 1];
                        default: throw new InvalidOperationException();
                    }
                    pc++;
                }
            }
        }
        catch
        {
            budget.Fault(method, pc);
            throw;
        }
    }

    private static bool Compare(Code op, int a, int b) => op switch
    {
        Code.Ceq or Code.Beq => a == b,
        Code.Bne_Un => a != b,
        Code.Clt or Code.Blt => a < b,
        Code.Cgt or Code.Bgt => a > b,
        Code.Ble => a <= b,
        Code.Bge => a >= b,
        Code.Clt_Un or Code.Blt_Un => (uint)a < (uint)b,
        Code.Cgt_Un or Code.Bgt_Un => (uint)a > (uint)b,
        Code.Ble_Un => (uint)a <= (uint)b,
        Code.Bge_Un => (uint)a >= (uint)b,
        _ => throw new InvalidOperationException()
    };
}
