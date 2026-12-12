using System.Collections;
using Mono.Cecil;
#if NETSTANDARD2_0
using GuestQueueStorage = ManagedILInterpreter.PortableQueue<object?>;
#else
using GuestQueueStorage = System.Collections.Generic.Queue<object?>;
#endif

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string GenericQueueName = "System.Collections.Generic.Queue`1";
        private sealed record GenericQueue(GenericInstanceType QueueType, GuestQueueStorage Items) : IFrameworkValue
        {
            public TypeReference Type => QueueType;
            internal TypeReference Element => QueueType.GenericArguments[0];
        }

        private sealed class QueueCursor(TypeReference type, TypeReference element, GuestQueueStorage.Enumerator cursor) : IFrameworkValue
        {
            public TypeReference Type => type;
            internal TypeReference Element => element;
            internal GuestQueueStorage.Enumerator Cursor = cursor;
            internal QueueCursor Copy() => (QueueCursor)MemberwiseClone();
            internal void Reset()
            {
                IEnumerator boxed = Cursor;
                boxed.Reset();
                Cursor = (GuestQueueStorage.Enumerator)boxed;
            }
        }

        private static bool TryGenericQueue(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!site.HasThis || site.ExplicitThis || site.HasGenericParameters)
            {
                return false;
            }

            var owner = OpenName(site.DeclaringType);
            var p = site.Parameters;
            if (construct && owner == GenericQueueName && site.DeclaringType is GenericInstanceType type &&
                site.Name == ".ctor" && site.ReturnType.MetadataType == MetadataType.Void)
            {
                var queue = new GenericQueue(type, new());
                if (p.Count == 1 && p[0].ParameterType.MetadataType == MetadataType.Int32)
                {
                    int capacity = (int)args[0]!;
                    PortableHostGuards.ThrowIfNegative(capacity);
                    CheckLength(capacity);
                    queue.Items.EnsureCapacity(capacity);
                }
                else if (p.Count == 1 && IsFrameworkGeneric(p[0].ParameterType, EnumerableName, queue.Element))
                {
                    var source = args[0] ?? throw new ArgumentNullException("collection");
                    foreach (var value in LinqSource(vm, p[0].ParameterType, queue.Element, source))
                    {
                        vm.Tick();
                        CheckLength(queue.Items.Count + 1);
                        queue.Items.Enqueue(CopyElement(vm, queue.Element, value));
                    }
                }
                else if (p.Count != 0)
                {
                    return false;
                }

                result = queue; return true;
            }
            if (target is QueueCursor cursor && p.Count == 0 &&
                owner is GenericQueueName + "/Enumerator" or EnumeratorName or "System.Collections.IEnumerator" or "System.IDisposable")
            {
                switch (site.Name)
                {
                    case "MoveNext": result = cursor.Cursor.MoveNext(); return true;
                    case "get_Current": result = CopyElement(vm, cursor.Element, cursor.Cursor.Current); return true;
                    case "Dispose": cursor.Cursor.Dispose(); return true;
                    case "Reset": cursor.Reset(); return true;
                }
            }
            if (target is not GenericQueue q || owner is not (GenericQueueName or EnumerableName or ReadOnlyCollectionName
                or "System.Collections.IEnumerable" or "System.Collections.ICollection"))
            {
                return false;
            }

            switch (site.Name, args.Length)
            {
                case ("Enqueue", 1) when Matches(p[0].ParameterType, q.Element):
                    CheckLength(q.Items.Count + 1); q.Items.Enqueue(CopyElement(vm, q.Element, args[0])); return true;
                case ("Dequeue" or "Peek", 0) when Matches(site.ReturnType, q.Element):
                    result = CopyElement(vm, q.Element, site.Name == "Dequeue" ? q.Items.Dequeue() : q.Items.Peek()); return true;
                case ("TryDequeue" or "TryPeek", 1) when p[0].ParameterType is ByReferenceType slot && Matches(slot.ElementType, q.Element):
                    if (args[0] is not VmReference address)
                    {
                        throw new NullReferenceException();
                    }

                    bool found = site.Name == "TryDequeue" ? q.Items.TryDequeue(out var item) : q.Items.TryPeek(out item);
                    address.Value = found ? CopyElement(vm, q.Element, item) : vm.Default(q.Element, GenericContext.Empty);
                    result = found; return true;
                case ("Contains", 1) when Matches(p[0].ParameterType, q.Element):
                    result = q.Items.Contains(args[0], new GuestKeyComparer(vm, q.Element)); return true;
                case ("Clear", 0): q.Items.Clear(); return true;
                case ("get_Count", 0): result = q.Items.Count; return true;
                case ("EnsureCapacity", 1) when p[0].ParameterType.MetadataType == MetadataType.Int32:
                    int size = (int)args[0]!;
                    PortableHostGuards.ThrowIfNegative(size); CheckLength(size);
                    result = q.Items.EnsureCapacity(size); return true;
                case ("TrimExcess", 0): q.Items.TrimExcess(); return true;
                case ("CopyTo", 2) when (p[0].ParameterType is ArrayType dest && Matches(dest.ElementType, q.Element) ||
                                owner == "System.Collections.ICollection" && p[0].ParameterType.FullName == "System.Array") &&
                                p[1].ParameterType.MetadataType == MetadataType.Int32:
                    var destination = (Array?)args[0] ?? throw new ArgumentNullException("array");
                    int offset = (int)args[1]!;
                    PortableHostGuards.ThrowIfNegative(offset);
                    if (q.Items.Count > destination.Length - offset)
                    {
                        throw new ArgumentException("The destination array is too small.");
                    }

                    var destinationElement = vm.ArrayElementType(destination) ?? q.Element;
                    foreach (var value in q.Items)
                    {
                        vm.Tick();
                        if (value != null && !vm.IsInstance(value, destinationElement, GenericContext.Empty))
                        {
                            throw new ArrayTypeMismatchException();
                        }

                        destination.SetValue(CopyElement(vm, q.Element, value), offset++);
                    }
                    return true;
                case ("GetEnumerator", 0): result = new QueueCursor(site.ReturnType, q.Element, q.Items.GetEnumerator()); return true;
                case ("ToArray", 0) when site.ReturnType is ArrayType vector && Matches(vector.ElementType, q.Element):
                    var array = vm.NewArray(q.Element, GenericContext.Empty, q.Items.Count);
                    int index = 0;
                    foreach (var value in q.Items) { vm.Tick(); array.SetValue(CopyElement(vm, q.Element, value), index++); }
                    result = array; return true;
                default: return false;
            }
        }
    }
}
