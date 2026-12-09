using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ManagedILInterpreter
{
    // Consumed by the dispatch loop only after the outgoing frame and its stack allocations have expired.
    internal sealed record TailTransfer(MethodReference Method, GenericContext Generics, object? Receiver,
        object?[] Arguments, bool Virtual, TypeReference? Constraint)
    {
        internal TailCoercion? Coercion { get; init; }
        internal MethodDefinition? Definition { get; init; }
    }

    internal readonly record struct TailCoercion(TypeReference Type, int Width)
    {
        internal void Accumulate(List<TailCoercion> outer)
        {
            // An outer truncation discards any wider inner cast. Once an inner bool
            // has produced zero or one, only the final outer representation matters.
            if (Width == 0 && outer.Count > 1)
            {
                outer.RemoveRange(1, outer.Count - 1);
            }

            if (outer.Count == 0 || outer[^1].Width == 0 && Width != 0 || Width < outer[^1].Width)
            {
                outer.Add(this);
            }
        }
    }

    internal partial class ManagedVm
    {
        internal void ValidateTransferLayout(MethodDefinition method)
        {
            var state = validation.GetValue(method, static _ => new());
            if (state.Transfers)
            {
                return;
            }

            HashSet<Instruction>? interior = null;
            foreach (var start in method.Body.Instructions)
            {
                if (start.OpCode.Code is not (Code.Tail or Code.Jmp))
                {
                    continue;
                }

                var call = start;
                var first = start;
                if (start.OpCode.Code == Code.Tail)
                {
                    // Only the first prefix is a valid branch target. Either ordering of
                    // constrained. and tail. is accepted on a constrained virtual call.
                    while (first.Previous?.OpCode.OpCodeType == OpCodeType.Prefix)
                    {
                        first = first.Previous;
                    }

                    bool tail = false, constrained = false;
                    for (call = first; call?.OpCode.OpCodeType == OpCodeType.Prefix; call = call.Next)
                    {
                        if (call != first)
                        {
                            (interior ??= []).Add(call);
                        }

                        if (call.OpCode.Code == Code.Tail && !tail)
                        {
                            tail = true;
                        }
                        else if (call.OpCode.Code == Code.Constrained && !constrained)
                        {
                            constrained = true;
                        }
                        else
                        {
                            throw At(method, call, "invalid tail-call prefix sequence");
                        }
                    }
                    if (call?.OpCode.Code is not (Code.Call or Code.Callvirt or Code.Calli) ||
                        constrained && call.OpCode.Code != Code.Callvirt && !(call.OpCode.Code == Code.Call && call.Operand is MethodReference { HasThis: false }) ||
                        call.Next?.OpCode.Code != Code.Ret)
                    {
                        throw At(method, start, "tail. requires a call, callvirt or calli immediately followed by ret");
                    }

                    (interior ??= []).Add(call);
                }
                var last = start.OpCode.Code == Code.Tail ? call.Next : call;
                if (method.Body.ExceptionHandlers.Any(h => InRegion(h.TryStart, h.TryEnd, first, last) ||
                    InRegion(h.HandlerStart, h.HandlerEnd, first, last) ||
                    h.FilterStart != null && InRegion(h.FilterStart, h.HandlerStart, first, last)))
                {
                    throw At(method, start, "a tail transfer cannot exit a protected region");
                }

                if (start.OpCode.Code == Code.Jmp && method.IsSynchronized)
                {
                    throw At(method, start, "jmp cannot exit a synchronized method");
                }

                // CoreCLR ignores tail. for async implementations. Their ret consumes the result of the
                // ordinary call, so its signature need not return the enclosing method's Task wrapper.
                if (!IsRuntimeAsync(method))
                {
                    ValidateTransferSignature(method, call, GenericContext.Empty, staging: true);
                }
            }
            if (interior != null)
            {
                foreach (var instruction in method.Body.Instructions)
                {
                    if (instruction.Operand is Instruction target && interior.Contains(target) ||
                                        instruction.Operand is Instruction[] targets && targets.Any(interior.Contains))
                    {
                        throw At(method, instruction, "a branch cannot enter the middle of a tail-call sequence");
                    }
                }
            }

            state.Transfers = true;
        }

        private static bool InRegion(Instruction start, Instruction? end, Instruction first, Instruction last) =>
            start.Offset <= last.Offset && (end == null || first.Offset < end.Offset);

        internal TailCoercion? ValidateTransferSignature(MethodDefinition method, Instruction call, GenericContext caller, bool staging)
        {
            if (call.Operand is not IMethodSignature site)
            {
                throw At(method, call, "missing tail transfer signature");
            }

            if (call.OpCode.Code == Code.Callvirt && !site.HasThis)
            {
                throw At(method, call, "tail.callvirt requires an instance method");
            }

            var destination = site is MethodReference called
                            ? Bind(called, caller, ResolveType(called.DeclaringType, caller)) : caller;
            bool Same(TypeReference a, TypeReference b) => TypeKey(a) == TypeKey(b) ||
                staging && (a.ContainsGenericParameter || b.ContainsGenericParameter);
            var sourceResult = ResolveType(method.ReturnType, caller);
            var targetResult = ResolveType(site.ReturnType, destination);
            if (call.OpCode.Code != Code.Jmp)
            {
                if (Same(sourceResult, targetResult) || VarianceReference(targetResult) && VarianceReference(sourceResult) &&
                    IsGuestAssignable(targetResult, sourceResult))
                {
                    return null;
                }

                var (group, width) = IntermediateNumber(sourceResult);
                if (group != 0 && group == IntermediateNumber(targetResult).Group)
                {
                    return new TailCoercion(sourceResult, width);
                }

                throw At(method, call, "incompatible tail-call return type");
            }

            var target = (MethodReference)site;
            if (IsVarArg(method) || IsVarArg(target))
            {
                throw At(method, call, "jmp with a variable-argument signature is unsupported");
            }
            if (method.HasThis != target.HasThis || method.ExplicitThis != target.ExplicitThis ||
                method.CallingConvention != target.CallingConvention || method.Parameters.Count != target.Parameters.Count ||
                method.GenericParameters.Count != target.GetElementMethod().GenericParameters.Count ||
                !Same(sourceResult, targetResult) || method.Parameters.Where((p, i) =>
                    !Same(ResolveType(p.ParameterType, caller), ResolveType(target.Parameters[i].ParameterType, destination))).Any())
            {
                throw At(method, call, "jmp requires identical calling convention, parameters and return type");
            }

            if (method.HasThis)
            {
                TypeReference owner = method.DeclaringType;
                if (caller.Types.Count != 0)
                {
                    var closed = new GenericInstanceType(owner);
                    foreach (var argument in caller.Types)
                    {
                        closed.GenericArguments.Add(argument);
                    }

                    owner = closed;
                }
                var nextOwner = ResolveType(target.DeclaringType, caller);
                if (!Same(owner, nextOwner) && !(VarianceReference(owner) && VarianceReference(nextOwner) &&
                    IsGuestAssignable(owner, nextOwner)))
                {
                    throw At(method, call, "jmp requires a compatible this argument");
                }
            }
            return null;
        }

        // ECMA-335 I.8.7.3 groups permitted primitive returns by their evaluation-stack types.
        private (int Group, int Width) IntermediateNumber(TypeReference type)
        {
            if (FindGuestType(type) is { IsEnum: true } definition)
            {
                type = EnumStorage(definition);
            }

            return type.MetadataType switch
            {
                MetadataType.Boolean => (1, 0),
                MetadataType.Byte or MetadataType.SByte => (1, 8),
                MetadataType.Char or MetadataType.Int16 or MetadataType.UInt16 => (1, 16),
                MetadataType.Int32 or MetadataType.UInt32 => (1, 32),
                MetadataType.IntPtr or MetadataType.UIntPtr => (1, IntPtr.Size * 8),
                MetadataType.Int64 or MetadataType.UInt64 => (2, 64),
                MetadataType.Single => (3, 32),
                MetadataType.Double => (3, 64),
                _ => default
            };
        }
    }

    internal static partial class IlMachine
    {
        private sealed partial class Frame
        {
            private bool IsTailCall()
            {
                for (var prefix = current.Previous; prefix?.OpCode.OpCodeType == OpCodeType.Prefix; prefix = prefix.Previous)
                {
                    if (prefix.OpCode.Code == Code.Tail)
                    {
                        return !Method.IsSynchronized && runtimeAsync == null;
                    }
                }

                return false;
            }

            private void Jump(MethodReference destination)
            {
                object? receiver = Method.HasThis ? arguments[0] : null;
                Transfer(destination, generics, receiver, Method.HasThis ? PortableHostCollections.CopyRange(arguments, 1..) : arguments, false, null);
            }

            private void Transfer(MethodReference target, GenericContext bindings, object? receiver, object?[] args,
                bool virtualCall, TypeReference? constraint, MethodDefinition? definition = null)
            {
                if (stack.Count != 0)
                {
                    throw Invalid("Tail transfer requires an empty evaluation stack after its arguments");
                }

                if (PointsIntoFrame(receiver) || Array.Exists(args, value => PointsIntoFrame(value)))
                {
                    throw Invalid("Tail transfer would retain an address into the outgoing frame");
                }

                var coercion = Vm.ValidateTransferSignature(Method, current, generics, staging: false);
                result = new TailTransfer(target, bindings, receiver, args, virtualCall, constraint) { Coercion = coercion, Definition = definition };
                finished = true;
            }

            private bool PointsIntoFrame(object? value, int depth = 0, bool stackAllocationOnly = false)
            {
                if (depth > 64)
                {
                    throw Invalid("Tail transfer address is nested too deeply");
                }

                if (!stackAllocationOnly && (ReferenceEquals(value, arguments) || ReferenceEquals(value, locals) ||
                    variableArguments != null && ReferenceEquals(value, variableArguments)))
                {
                    return true;
                }

                return value switch
                {
                    GuestArgumentList.Address address => PointsIntoFrame(address.Lifetime, depth + 1, stackAllocationOnly) ||
                        PointsIntoFrame(address.Owner, depth + 1, stackAllocationOnly),
                    VmReference address => PointsIntoFrame(address.Owner, depth + 1, stackAllocationOnly),
                    VmInlineBuffer buffer => PointsIntoFrame(buffer.Source, depth + 1, stackAllocationOnly),
                    VmPointer pointer => PointsIntoFrame(pointer.Owner, depth + 1, stackAllocationOnly),
                    VmTypedReference typed => PointsIntoFrame(typed.Address, depth + 1, stackAllocationOnly),
                    GuestArgumentHandle handle => PointsIntoFrame(handle.Arguments, depth + 1, stackAllocationOnly),
                    GuestArgumentIterator iterator => PointsIntoFrame(iterator.Arguments, depth + 1, stackAllocationOnly),
                    VmMemoryBlock block => stackBlocks?.Contains(block) == true,
                    GuestObject { IsStruct: true } item => StructPointsIntoFrame(item, depth, stackAllocationOnly),
                    _ => ManagedBcl.SpanBacking(value) is { } backing && PointsIntoFrame(backing, depth + 1, stackAllocationOnly)
                };
            }

            private bool StructPointsIntoFrame(GuestObject item, int depth, bool stackAllocationOnly)
            {
                foreach (var (field, value) in item.Fields)
                {
                    Vm.Tick();
                    if (value is GuestObject && !Vm.ResolveType(field.FieldType, GenericContext.For(item.Type)).IsValueType)
                    {
                        continue;
                    }

                    if (PointsIntoFrame(value, depth + 1, stackAllocationOnly))
                    {
                        return true;
                    }
                }
                return false;
            }
        }
    }
}
