using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsRuntimeAsyncByRefLike(ManagedVm vm, TypeReference type) =>
            type.MetadataType == MetadataType.TypedByReference || type.IsValueType &&
            type.MetadataType is MetadataType.ValueType or MetadataType.GenericInstance &&
            (IsSpanLikeType(type) || InvalidGenericArgument(vm, type));

        internal static TypeReference? RuntimeAsyncSpanType(object? value) => value switch
        {
            BclSpan span => span.Type,
            SpanCursor cursor => cursor.Type,
            _ => null
        };
    }

    internal static partial class IlMachine
    {
        private sealed partial class Frame
        {
            private void PrepareAsyncSuspension()
            {
                if (Method.IsSynchronized)
                {
                    throw Invalid("A synchronized runtime async method cannot suspend");
                }
                foreach (var handler in Method.Body.ExceptionHandlers)
                {
                    if (Contains(handler.HandlerStart, handler.HandlerEnd, current) ||
                        handler.FilterStart != null && Contains(handler.FilterStart, handler.HandlerStart, current))
                    {
                        throw Invalid("A runtime async method cannot suspend in an exception handler");
                    }
                }

                // The .NET 11 CLR preserves these slots when the await completes synchronously.
                // A frame which actually suspends resumes with their initial values.
                ClearAsyncStackSpills();
                foreach (var local in Method.Body.Variables)
                {
                    if (local.IsPinned || CannotHoist(local.VariableType))
                    {
                        locals[local.Index] = Vm.Default(local.VariableType, generics);
                    }
                }

                int firstParameter = Method.HasThis ? 1 : 0;
                if (Method.HasThis && Method.DeclaringType.IsValueType)
                {
                    arguments[0] = null;
                }
                for (int index = firstParameter; index < arguments.Length; index++)
                {
                    var type = ArgType(index);
                    if (CannotHoist(type))
                    {
                        arguments[index] = Vm.Default(type, generics);
                    }
                }

                if (stackBlocks is { Count: > 0 } &&
                    (stack.Any(ReferencesStackAllocation) || Array.Exists(locals, ReferencesStackAllocation) ||
                    Array.Exists(arguments, ReferencesStackAllocation)))
                {
                    throw Invalid("Cannot suspend with a live stack allocation");
                }
            }

            private void ClearAsyncStackSpills()
            {
                object?[]? values = null;
                int index = 0;
                foreach (var item in stack)
                {
                    var value = Unwrap(item);
                    var structureType = value switch
                    {
                        GuestObject { IsStruct: true } structure => structure.Type,
                        GuestObject.ScalarValue snapshot => snapshot.Field.DeclaringType,
                        _ => null
                    };
                    var type = structureType != null && ManagedBcl.IsRuntimeAsyncByRefLike(Vm, structureType)
                        ? structureType : ManagedBcl.RuntimeAsyncSpanType(value);
                    // Addresses of the frame's own slots can be computed again on resumption.
                    if (type != null || value is VmTypedReference || value is VmReference reference &&
                        !ReferenceEquals(reference.Owner, locals) && !ReferenceEquals(reference.Owner, arguments))
                    {
                        values ??= stack.ToArray();
                        values[index] = type == null ? null : Vm.Default(type, GenericContext.Empty);
                    }
                    index++;
                }

                if (values != null)
                {
                    stack.Clear();
                    for (index = values.Length - 1; index >= 0; index--)
                    {
                        stack.Push(values[index]);
                    }
                }
            }

            private bool CannotHoist(TypeReference type)
            {
                type = Vm.ResolveType(type, generics);
                return type is ByReferenceType || ManagedBcl.IsRuntimeAsyncByRefLike(Vm, type);
            }

            private bool ReferencesStackAllocation(object? value) => PointsIntoFrame(Unwrap(value), stackAllocationOnly: true);
        }
    }
}
