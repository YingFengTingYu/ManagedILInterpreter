using System.Collections.Concurrent;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string QueueName = "System.Collections.Concurrent.ConcurrentQueue`1";
        private const string ProducerConsumerName = "System.Collections.Concurrent.IProducerConsumerCollection`1";
        private sealed class BclQueue(GenericInstanceType type, ConcurrentQueue<object?> items) : IFrameworkValue
        {
            public GenericInstanceType Type => type;
            TypeReference IFrameworkValue.Type => Type;
            private ConcurrentQueue<object?> storage = items;
            public ConcurrentQueue<object?> Items => Volatile.Read(ref storage);
            public void Clear()
            {
#if NETSTANDARD2_0
                Interlocked.Exchange(ref storage, new ConcurrentQueue<object?>());
#else
                Items.Clear();
#endif
            }
            public TypeReference Element => Type.GenericArguments[0];
        }

        private static bool TryQueue(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            var owner = OpenName(site.DeclaringType);
            if (construct && owner == QueueName && site.DeclaringType is GenericInstanceType type && site.Name == ".ctor")
            {
                var queue = new BclQueue(type, new());
                if (args.Length != 0)
                {
                    if (args.Length != 1 || !IsFrameworkGeneric(site.Parameters[0].ParameterType, EnumerableName, queue.Element))
                    {
                        return false;
                    }

                    var source = args[0] ?? throw new ArgumentNullException("collection");
                    foreach (var item in LinqSource(vm, site.Parameters[0].ParameterType, queue.Element, source))
                    {
                        vm.Tick();
                        CheckLength(queue.Items.Count + 1);
                        queue.Items.Enqueue(CopyElement(vm, queue.Element, item));
                    }
                }
                result = queue;
                return true;
            }
            if (target is not BclQueue q || owner is not (QueueName or ProducerConsumerName or EnumerableName or
                ReadOnlyCollectionName or "System.Collections.IEnumerable" or "System.Collections.ICollection"))
            {
                return false;
            }

            switch (site.Name, args.Length)
            {
                case ("Enqueue" or "TryAdd", 1):
                    CheckLength(q.Items.Count + 1);
                    q.Items.Enqueue(CopyElement(vm, q.Element, args[0]));
                    result = site.Name == "TryAdd" ? true : null;
                    return true;
                case ("TryDequeue" or "TryTake" or "TryPeek", 1) when args[0] is VmReference destination:
                    bool found = site.Name == "TryPeek" ? q.Items.TryPeek(out var value) : q.Items.TryDequeue(out value);
                    destination.Value = found ? CopyElement(vm, q.Element, value) : vm.Default(q.Element, GenericContext.Empty);
                    result = found; return true;
                case ("get_IsEmpty", 0): result = q.Items.IsEmpty; return true;
                case ("get_Count", 0): result = q.Items.Count; return true;
                case ("Clear", 0): q.Clear(); return true;
                case ("ToArray", 0):
                    var snapshot = q.Items.ToArray();
                    var array = vm.NewArray(q.Element, GenericContext.Empty, snapshot.Length);
                    for (int i = 0; i < snapshot.Length; i++)
                    {
                        vm.Tick();
                        array.SetValue(CopyElement(vm, q.Element, snapshot[i]), i);
                    }
                    result = array; return true;
                case ("GetEnumerator", 0):
                    result = new LinqEnumerator(MakeContract(q.Element, "System.Collections.Generic", "IEnumerator`1"),
                        q.Items.GetEnumerator(), q.Element);
                    return true;
                default: return false;
            }
        }
    }
}
