using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string EmitILName = "System.Reflection.Emit.ILGenerator";
        private const string EmitLabelName = "System.Reflection.Emit.Label";
        private const string EmitOpCodeName = "System.Reflection.Emit.OpCode";
        private const string EmitLocalName = "System.Reflection.Emit.LocalBuilder";
        private const string EmitLocalInfoName = "System.Reflection.LocalVariableInfo";

        private sealed record EmitOpCode(TypeReference Type, OpCode Value) : IFrameworkValue;

        private sealed class EmitLabel(TypeReference type, EmitIL owner, int number) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal EmitIL Owner => owner;
            internal int Number => number;
            internal int Position { get; set; } = -1;
        }

        private sealed record EmitLocal(TypeReference Type, EmitIL Owner, VariableDefinition Variable) : IFrameworkValue;

        internal static bool TryEmittedOpcode(ushort value, out OpCode opcode) => EmitOpcodeTable.Values.TryGetValue(value, out opcode);

        private static class EmitOpcodeTable
        {
            internal static readonly Dictionary<string, OpCode> Fields = new[]
            {
                OpCodes.Nop, OpCodes.Break, OpCodes.Dup, OpCodes.Pop, OpCodes.Ret,
                OpCodes.Call, OpCodes.Callvirt, OpCodes.Calli, OpCodes.Newobj, OpCodes.Ldftn, OpCodes.Ldvirtftn,
                OpCodes.Ldarg, OpCodes.Ldarg_S, OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Ldarg_2, OpCodes.Ldarg_3,
                OpCodes.Ldarga, OpCodes.Ldarga_S, OpCodes.Starg, OpCodes.Starg_S,
                OpCodes.Ldloc, OpCodes.Ldloc_S, OpCodes.Ldloc_0, OpCodes.Ldloc_1, OpCodes.Ldloc_2, OpCodes.Ldloc_3,
                OpCodes.Ldloca, OpCodes.Ldloca_S, OpCodes.Stloc, OpCodes.Stloc_S,
                OpCodes.Stloc_0, OpCodes.Stloc_1, OpCodes.Stloc_2, OpCodes.Stloc_3,
                OpCodes.Ldnull, OpCodes.Ldstr, OpCodes.Ldtoken, OpCodes.Ldc_I4, OpCodes.Ldc_I4_S, OpCodes.Ldc_I4_M1,
                OpCodes.Ldc_I4_0, OpCodes.Ldc_I4_1, OpCodes.Ldc_I4_2, OpCodes.Ldc_I4_3, OpCodes.Ldc_I4_4,
                OpCodes.Ldc_I4_5, OpCodes.Ldc_I4_6, OpCodes.Ldc_I4_7, OpCodes.Ldc_I4_8,
                OpCodes.Ldc_I8, OpCodes.Ldc_R4, OpCodes.Ldc_R8,
                OpCodes.Add, OpCodes.Add_Ovf, OpCodes.Add_Ovf_Un, OpCodes.Sub, OpCodes.Sub_Ovf, OpCodes.Sub_Ovf_Un,
                OpCodes.Mul, OpCodes.Mul_Ovf, OpCodes.Mul_Ovf_Un, OpCodes.Div, OpCodes.Div_Un, OpCodes.Rem, OpCodes.Rem_Un,
                OpCodes.And, OpCodes.Or, OpCodes.Xor, OpCodes.Not, OpCodes.Neg, OpCodes.Shl, OpCodes.Shr, OpCodes.Shr_Un,
                OpCodes.Ceq, OpCodes.Clt, OpCodes.Clt_Un, OpCodes.Cgt, OpCodes.Cgt_Un,
                OpCodes.Conv_I, OpCodes.Conv_I1, OpCodes.Conv_I2, OpCodes.Conv_I4, OpCodes.Conv_I8,
                OpCodes.Conv_U, OpCodes.Conv_U1, OpCodes.Conv_U2, OpCodes.Conv_U4, OpCodes.Conv_U8,
                OpCodes.Conv_R4, OpCodes.Conv_R8, OpCodes.Conv_R_Un,
                OpCodes.Conv_Ovf_I, OpCodes.Conv_Ovf_I_Un, OpCodes.Conv_Ovf_U, OpCodes.Conv_Ovf_U_Un,
                OpCodes.Conv_Ovf_I1, OpCodes.Conv_Ovf_I1_Un, OpCodes.Conv_Ovf_U1, OpCodes.Conv_Ovf_U1_Un,
                OpCodes.Conv_Ovf_I2, OpCodes.Conv_Ovf_I2_Un, OpCodes.Conv_Ovf_U2, OpCodes.Conv_Ovf_U2_Un,
                OpCodes.Conv_Ovf_I4, OpCodes.Conv_Ovf_I4_Un, OpCodes.Conv_Ovf_U4, OpCodes.Conv_Ovf_U4_Un,
                OpCodes.Conv_Ovf_I8, OpCodes.Conv_Ovf_I8_Un, OpCodes.Conv_Ovf_U8, OpCodes.Conv_Ovf_U8_Un,
                OpCodes.Br, OpCodes.Br_S, OpCodes.Brtrue, OpCodes.Brtrue_S, OpCodes.Brfalse, OpCodes.Brfalse_S,
                OpCodes.Beq, OpCodes.Beq_S, OpCodes.Bne_Un, OpCodes.Bne_Un_S,
                OpCodes.Bge, OpCodes.Bge_S, OpCodes.Bge_Un, OpCodes.Bge_Un_S,
                OpCodes.Bgt, OpCodes.Bgt_S, OpCodes.Bgt_Un, OpCodes.Bgt_Un_S,
                OpCodes.Ble, OpCodes.Ble_S, OpCodes.Ble_Un, OpCodes.Ble_Un_S,
                OpCodes.Blt, OpCodes.Blt_S, OpCodes.Blt_Un, OpCodes.Blt_Un_S, OpCodes.Switch,
                OpCodes.Leave, OpCodes.Leave_S, OpCodes.Throw, OpCodes.Rethrow, OpCodes.Endfinally, OpCodes.Endfilter,
                OpCodes.Castclass, OpCodes.Isinst, OpCodes.Box, OpCodes.Unbox, OpCodes.Unbox_Any,
                OpCodes.Ldfld, OpCodes.Ldsfld, OpCodes.Ldflda, OpCodes.Ldsflda, OpCodes.Stfld, OpCodes.Stsfld,
                OpCodes.Ldobj, OpCodes.Stobj, OpCodes.Initobj, OpCodes.Cpobj, OpCodes.Sizeof,
                OpCodes.Newarr, OpCodes.Ldlen, OpCodes.Ldelema, OpCodes.Ldelem_Any, OpCodes.Stelem_Any,
                OpCodes.Ldelem_I, OpCodes.Ldelem_I1, OpCodes.Ldelem_I2, OpCodes.Ldelem_I4, OpCodes.Ldelem_I8,
                OpCodes.Ldelem_U1, OpCodes.Ldelem_U2, OpCodes.Ldelem_U4, OpCodes.Ldelem_R4, OpCodes.Ldelem_R8, OpCodes.Ldelem_Ref,
                OpCodes.Stelem_I, OpCodes.Stelem_I1, OpCodes.Stelem_I2, OpCodes.Stelem_I4, OpCodes.Stelem_I8,
                OpCodes.Stelem_R4, OpCodes.Stelem_R8, OpCodes.Stelem_Ref,
                OpCodes.Ldind_I, OpCodes.Ldind_I1, OpCodes.Ldind_I2, OpCodes.Ldind_I4, OpCodes.Ldind_I8,
                OpCodes.Ldind_U1, OpCodes.Ldind_U2, OpCodes.Ldind_U4, OpCodes.Ldind_R4, OpCodes.Ldind_R8, OpCodes.Ldind_Ref,
                OpCodes.Stind_I, OpCodes.Stind_I1, OpCodes.Stind_I2, OpCodes.Stind_I4, OpCodes.Stind_I8,
                OpCodes.Stind_R4, OpCodes.Stind_R8, OpCodes.Stind_Ref, OpCodes.Constrained, OpCodes.Readonly, OpCodes.Volatile
            }.ToDictionary(op => op.Code switch
            {
                Code.Ldelem_Any => "Ldelem",
                Code.Stelem_Any => "Stelem",
                _ => op.Code.ToString()
            }, StringComparer.Ordinal);
            internal static readonly Dictionary<ushort, OpCode> Values =
                Fields.Values.ToDictionary(opcode => unchecked((ushort)opcode.Value));
        }

        private static bool TryGetEmitOpCode(FieldReference field, out object? result)
        {
            result = null;
            if (field.DeclaringType.FullName != "System.Reflection.Emit.OpCodes" || field.FieldType.FullName != EmitOpCodeName ||
                FrameworkTypeDefinition(field.DeclaringType) == null || FrameworkTypeDefinition(field.FieldType) == null ||
                !EmitOpcodeTable.Fields.TryGetValue(field.Name, out var opCode))
            {
                return false;
            }

            result = new EmitOpCode(field.FieldType, opCode);
            return true;
        }

        private sealed class EmitIL(TypeReference type, MethodDefinition method) : IFrameworkValue
        {
            private sealed class ExceptionBlock(EmitLabel end, int start)
            {
                internal readonly EmitLabel End = end;
                internal readonly int Start = start;
                internal readonly List<ExceptionClause> Clauses = [];
                internal int? PendingFilter;
                internal EmitLabel? FinallyEnd;
            }

            private sealed record ExceptionClause(ExceptionHandlerType Kind, int Start, TypeReference? CatchType, int? Filter = null)
            {
                internal int RegionStart => Filter ?? Start;
            }

            private readonly MethodBody body = method.Body;
            private readonly List<(Instruction Branch, EmitLabel Target)> branches = [];
            private readonly List<(Instruction[] Table, EmitLabel[] Targets)> switches = [];
            private readonly Stack<ExceptionBlock> openBlocks = new();
            private readonly List<ExceptionBlock> closedBlocks = [];
            private int labelCount;
            private bool finished;

            public TypeReference Type => type;
            internal int Offset { get; private set; }

            private void CheckOpen()
            {
                if (finished) throw new InvalidOperationException("The method body has already been created.");
            }

            private Instruction Append(OpCode code, object? operand = null)
            {
                CheckOpen();
                var item = Instruction.Create(OpCodes.Nop);
                item.OpCode = code;
                item.Operand = operand;
                item.Offset = Offset;
                int end = checked(Offset + item.GetSize());
                CheckLength(end);
                body.Instructions.Add(item);
                Offset = end;
                return item;
            }

            internal EmitLabel DefineLabel(TypeReference labelType)
            {
                CheckOpen();
                CheckLength(labelCount + 1);
                return new EmitLabel(labelType, this, labelCount++);
            }

            private void CheckLabel(EmitLabel label)
            {
                if (label.Owner != this) throw new ArgumentException("The label belongs to another IL generator.");
            }

            internal void MarkLabel(EmitLabel label)
            {
                CheckOpen();
                CheckLabel(label);
                if (label.Position >= 0) throw new ArgumentException("The label has already been marked.");
                label.Position = body.Instructions.Count;
            }

            internal EmitLocal DeclareLocal(TypeReference localType, TypeReference variableType, bool pinned)
            {
                CheckOpen();
                if (variableType.MetadataType == MetadataType.Void)
                    throw new ArgumentException("The local variable type cannot be void.", "localType");
                if (body.Variables.Count == ushort.MaxValue)
                    throw new InvalidOperationException("The method has too many local variables.");
                var variable = new VariableDefinition(pinned ? new PinnedType(variableType) : variableType);
                body.Variables.Add(variable);
                return new EmitLocal(localType, this, variable);
            }

            internal void Emit(OpCode code, object? operand)
            {
                if (code.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget && operand is EmitLabel label)
                {
                    CheckLabel(label);
                    branches.Add((Append(code), label));
                    return;
                }

                object? value = code.OperandType switch
                {
                    OperandType.InlineNone when operand == null => null,
                    OperandType.InlineI when operand is int or short or sbyte or byte => Convert.ToInt32(operand),
                    OperandType.ShortInlineI when operand is int or short or sbyte or byte => unchecked((sbyte)Convert.ToInt32(operand)),
                    OperandType.InlineI8 when operand is long => operand,
                    OperandType.ShortInlineR when operand is float => operand,
                    OperandType.InlineR when operand is double => operand,
                    OperandType.InlineString when operand is string => operand,
                    OperandType.InlineType or OperandType.InlineTok when operand is BclType typeOperand => typeOperand.Metadata,
                    OperandType.InlineField or OperandType.InlineTok when operand is BclField field =>
                        new FieldReference(field.Metadata.Name, field.Metadata.FieldType, EmitOperandOwner(field.DeclaringType, method.DeclaringType)),
                    OperandType.InlineMethod or OperandType.InlineTok when operand is BclMethod called =>
                        ReflectedSite(called.Metadata, EmitOperandOwner(called.DeclaringType, method.DeclaringType),
                            called.MethodArguments ?? (code.OperandType == OperandType.InlineMethod && called.Metadata.HasGenericParameters
                                ? called.Metadata.GenericParameters.Cast<TypeReference>().ToArray() : null)),
                    OperandType.InlineVar or OperandType.ShortInlineVar => LocalOperand(code, operand),
                    OperandType.InlineArg or OperandType.ShortInlineArg => ArgumentOperand(code, operand),
                    _ => throw InvalidOperand(code)
                };
                Append(code, value);
            }

            internal void EmitManagedCalli(ManagedVm vm, OpCode code, System.Reflection.CallingConventions convention,
                BclType? returnType, object? parameterTypes, Array? optional)
            {
                if (code.Code != Code.Calli) throw InvalidOperand(code);
                const System.Reflection.CallingConventions instance = System.Reflection.CallingConventions.HasThis |
                    System.Reflection.CallingConventions.ExplicitThis;
                if ((convention & ~instance) != System.Reflection.CallingConventions.Standard || optional is { Length: > 0 })
                    throw new NotSupportedException("Indirect calls require a fixed managed signature.");
                var signature = new CallSite(returnType?.Metadata ?? method.Module.TypeSystem.Void)
                {
                    HasThis = (convention & System.Reflection.CallingConventions.HasThis) != 0,
                    ExplicitThis = (convention & System.Reflection.CallingConventions.ExplicitThis) != 0
                };
                foreach (var type in EmitParameterTypes(vm, parameterTypes))
                    signature.Parameters.Add(new ParameterDefinition(type));
                if (!ManagedVm.ManagedSignature(signature)) throw new NotSupportedException("Unsupported indirect call signature.");
                Append(code, signature);
            }

            internal void EmitSwitch(ManagedVm vm, OpCode code, Array labels)
            {
                CheckOpen();
                CheckLength(labels.Length);
                var targets = new EmitLabel[labels.Length];
                for (int i = 0; i < targets.Length; i++)
                {
                    vm.Tick();
                    var target = labels.GetValue(i) as EmitLabel ?? throw InvalidOperand(code);
                    CheckLabel(target);
                    targets[i] = target;
                }

                var table = new Instruction[targets.Length];
                Append(code, table);
                switches.Add((table, targets));
            }

            private static ArgumentException InvalidOperand(OpCode code) =>
                new($"Invalid operand for '{code.Name}'.");

            private static int VariableIndex(OpCode code, object? value) => value switch
            {
                byte index => index,
                short index => unchecked((ushort)index),
                int index when index >= 0 => index,
                _ => throw InvalidOperand(code)
            };

            private ParameterDefinition ArgumentOperand(OpCode code, object? value)
            {
                int index = VariableIndex(code, value);
                if (code.OperandType == OperandType.ShortInlineArg && index > byte.MaxValue)
                    throw InvalidOperand(code);
                if (method.HasThis && index == 0) return body.ThisParameter;
                int parameter = index - (method.HasThis ? 1 : 0);
                return parameter < method.Parameters.Count ? method.Parameters[parameter] : throw InvalidOperand(code);
            }

            private VariableDefinition LocalOperand(OpCode code, object? value)
            {
                int index = value switch
                {
                    EmitLocal local when local.Owner == this => local.Variable.Index,
                    _ => VariableIndex(code, value)
                };
                if (index >= body.Variables.Count || code.OperandType == OperandType.ShortInlineVar && index > byte.MaxValue)
                    throw InvalidOperand(code);
                return body.Variables[index];
            }

            internal EmitLabel BeginExceptionBlock(TypeReference labelType)
            {
                var end = DefineLabel(labelType);
                openBlocks.Push(new ExceptionBlock(end, body.Instructions.Count));
                return end;
            }

            private ExceptionBlock CurrentBlock()
            {
                CheckOpen();
                return openBlocks.TryPeek(out var block) ? block : throw new NotSupportedException("No active exception block.");
            }

            internal void BeginHandler(ExceptionHandlerType kind, TypeReference? catchType = null)
            {
                var block = CurrentBlock();
                if (block.PendingFilter is int filter)
                {
                    if (kind != ExceptionHandlerType.Catch) throw new InvalidOperationException("Expected a catch block after the filter.");
                    if (catchType != null) throw new ArgumentException("A filtered catch cannot specify an exception type.");
                    Append(OpCodes.Endfilter);
                    block.Clauses.Add(new(ExceptionHandlerType.Filter, body.Instructions.Count, null, filter));
                    block.PendingFilter = null;
                    return;
                }

                if (kind == ExceptionHandlerType.Catch) ArgumentNullException.ThrowIfNull(catchType, "exceptionType");
                if (block.Clauses.LastOrDefault()?.Kind is ExceptionHandlerType.Fault or ExceptionHandlerType.Finally ||
                    kind == ExceptionHandlerType.Fault && block.Clauses.Count != 0)
                    throw new InvalidOperationException("There is no matching open exception region.");

                if (kind == ExceptionHandlerType.Finally)
                {
                    if (block.Clauses.Count != 0) Emit(OpCodes.Leave, block.End);
                    MarkLabel(block.End);
                    block.FinallyEnd = DefineLabel(block.End.Type);
                    Emit(OpCodes.Leave, block.FinallyEnd);
                    block.Clauses.Add(new(kind, body.Instructions.Count, null));
                    return;
                }
                Emit(OpCodes.Leave, block.End);
                if (kind == ExceptionHandlerType.Filter) block.PendingFilter = body.Instructions.Count;
                else block.Clauses.Add(new(kind, body.Instructions.Count, catchType));
            }

            internal void EndExceptionBlock()
            {
                CheckOpen();
                var block = CurrentBlock();
                if (block.Clauses.Count == 0 || block.PendingFilter != null)
                    throw new InvalidOperationException("The exception region has no handler.");
                var end = block.FinallyEnd ?? block.End;
                if (end.Position >= 0)
                    throw new ArgumentException("The exception region's end label has already been marked.");

                if (block.Clauses[^1].Kind is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter) Emit(OpCodes.Leave, end);
                else Append(OpCodes.Endfinally);
                MarkLabel(end);
                closedBlocks.Add(openBlocks.Pop());
            }

            internal void Finish()
            {
                if (finished) return;
                if (openBlocks.Count != 0) throw new InvalidOperationException("The method contains an unclosed exception region.");
                if (body.Instructions.Count == 0) throw new InvalidOperationException("The method has no instructions.");

                Instruction Resolve(EmitLabel label) => label.Position >= 0 && label.Position < body.Instructions.Count
                    ? body.Instructions[label.Position] : throw new ArgumentException("A branch label has no target instruction.");

                foreach (var (branch, label) in branches)
                {
                    var destination = Resolve(label);
                    int displacement = destination.Offset - (branch.Offset + branch.GetSize());
                    if (branch.OpCode.OperandType == OperandType.ShortInlineBrTarget && displacement is < sbyte.MinValue or > sbyte.MaxValue)
                        throw new NotSupportedException("A short branch displacement does not fit in one byte.");
                    branch.Operand = destination;
                }
                foreach (var (table, targets) in switches)
                {
                    for (int i = 0; i < table.Length; i++) table[i] = Resolve(targets[i]);
                }
                foreach (var block in closedBlocks)
                {
                    for (int i = 0; i < block.Clauses.Count; i++)
                    {
                        var clause = block.Clauses[i];
                        bool last = i + 1 == block.Clauses.Count;
                        // A finally also protects any catches emitted before it.
                        int tryEnd = clause.Kind == ExceptionHandlerType.Finally && i > 0 ? block.End.Position :
                            clause.Kind == ExceptionHandlerType.Finally ? clause.Start : block.Clauses[0].RegionStart;
                        var handlerEnd = last ? Resolve(block.FinallyEnd ?? block.End) :
                            body.Instructions[block.Clauses[i + 1].Kind == ExceptionHandlerType.Finally ? block.End.Position : block.Clauses[i + 1].RegionStart];
                        body.ExceptionHandlers.Add(new ExceptionHandler(clause.Kind)
                        {
                            TryStart = body.Instructions[block.Start],
                            TryEnd = body.Instructions[tryEnd],
                            HandlerStart = body.Instructions[clause.Start],
                            HandlerEnd = handlerEnd,
                            FilterStart = clause.Filter is int filter ? body.Instructions[filter] : null,
                            CatchType = clause.CatchType
                        });
                    }
                }

                // Each supported instruction adds at most one item to the evaluation stack.
                body.MaxStackSize = Math.Min(ushort.MaxValue, body.Instructions.Count + 1);
                branches.Clear();
                switches.Clear();
                closedBlocks.Clear();
                finished = true;
            }
        }

        private static bool TryEmitIL(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (target is EmitIL il && site.DeclaringType.FullName == EmitILName)
            {
                switch (site.Name)
                {
                    case "Emit" when args is [EmitOpCode op]: il.Emit(op.Value, null); return true;
                    case "Emit" when args is [EmitOpCode { Value.OperandType: OperandType.InlineSwitch } op, Array labels]:
                        il.EmitSwitch(vm, op.Value, labels);
                        return true;
                    case "Emit" when args is [EmitOpCode op, var operand]:
                        ArgumentNullException.ThrowIfNull(operand);
                        il.Emit(op.Value, operand);
                        return true;
                    case "EmitCall" when args is [EmitOpCode op, BclMethod method, null or Array { Length: 0 }]:
                        il.Emit(op.Value, method);
                        return true;
                    case "EmitCalli" when args is [EmitOpCode op, var convention, null or BclType, null or Array, null or Array]:
                        il.EmitManagedCalli(vm, op.Value, (System.Reflection.CallingConventions)EmitInt(convention),
                            (BclType?)args[2], args[3], (Array?)args[4]);
                        return true;
                    case "DefineLabel" when args is []: result = il.DefineLabel(site.ReturnType); return true;
                    case "MarkLabel" when args is [EmitLabel label]: il.MarkLabel(label); return true;
                    case "DeclareLocal" when args is [BclType] or [BclType, bool]:
                        result = il.DeclareLocal(site.ReturnType, ((BclType)args[0]!).Metadata, args is [_, true]);
                        return true;
                    case "DeclareLocal" when args is [null] or [null, bool]: throw new ArgumentNullException("localType");
                    case "get_ILOffset" when args is []: result = il.Offset; return true;
                    case "BeginExceptionBlock" when args is []: result = il.BeginExceptionBlock(site.ReturnType); return true;
                    case "BeginCatchBlock" when args is [BclType caught]:
                        il.BeginHandler(ExceptionHandlerType.Catch, caught.Metadata);
                        return true;
                    case "BeginCatchBlock" when args is [null]: il.BeginHandler(ExceptionHandlerType.Catch); return true;
                    case "BeginExceptFilterBlock" when args is []: il.BeginHandler(ExceptionHandlerType.Filter); return true;
                    case "BeginFinallyBlock" when args is []: il.BeginHandler(ExceptionHandlerType.Finally); return true;
                    case "BeginFaultBlock" when args is []: il.BeginHandler(ExceptionHandlerType.Fault); return true;
                    case "EndExceptionBlock" when args is []: il.EndExceptionBlock(); return true;
                }
            }

            if (target is EmitLocal variable && site.HasThis && args is [] &&
                (site.DeclaringType.FullName == EmitLocalName ||
                    ReflectionType(site.DeclaringType, EmitLocalInfoName) && ValidScalarSignature(site) &&
                    FrameworkTypeDefinition(site.DeclaringType) is { } localInfo &&
                    localInfo.Methods.Any(method => method.IsPublic && method.Name == site.Name &&
                        vm.MatchesSignature(site, GenericContext.Empty, method, GenericContext.Empty))))
            {
                switch (site.Name)
                {
                    case "get_LocalIndex": result = variable.Variable.Index; return true;
                    case "get_IsPinned": result = variable.Variable.IsPinned; return true;
                    case "get_LocalType":
                        var signature = variable.Variable.VariableType;
                        result = new BclType(signature is PinnedType pinned ? pinned.ElementType : signature);
                        return true;
                }
            }

            if (target is EmitOpCode opCode && site.DeclaringType.FullName == EmitOpCodeName)
            {
                switch (site.Name)
                {
                    case "get_Name" or "ToString": result = opCode.Value.Name; return true;
                    case "get_Size": result = opCode.Value.Size; return true;
                    case "get_Value": result = opCode.Value.Value; return true;
                    case "GetHashCode": result = (int)opCode.Value.Value; return true;
                    case "Equals": result = args[0] is EmitOpCode other && opCode.Value == other.Value; return true;
                }
            }

            if (site.DeclaringType.FullName == EmitOpCodeName && site.Name is "op_Equality" or "op_Inequality" &&
                args is [EmitOpCode left, EmitOpCode right])
            {
                result = (left.Value == right.Value) == (site.Name == "op_Equality");
                return true;
            }

            if (site.DeclaringType.FullName == EmitLabelName)
            {
                switch (site.Name)
                {
                    case "get_Id" or "GetHashCode" when target is EmitLabel current:
                        result = current.Number;
                        return true;
                    case "Equals" when target is EmitLabel current:
                        result = args[0] is EmitLabel other && current.Number == other.Number;
                        return true;
                    case "op_Equality" or "op_Inequality" when args is [EmitLabel first, EmitLabel second]:
                        result = (first.Number == second.Number) == (site.Name == "op_Equality");
                        return true;
                }
            }

            return false;
        }
    }
}
