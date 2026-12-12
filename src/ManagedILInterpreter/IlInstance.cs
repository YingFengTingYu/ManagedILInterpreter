using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

/// <summary>A reference to a guest class instance owned by one session.</summary>
public sealed class IlInstance : IDisposable
{
    private IlSession? session;
    internal IlInstance(IlSession session) => this.session = session;

    public object? Invoke(string methodName, Type returnType, Type[] parameterTypes, params object?[] arguments) =>
        (Volatile.Read(ref session) ?? throw new ObjectDisposedException(nameof(IlInstance)))
            .InvokeInstance(this, methodName, returnType, parameterTypes, arguments);

    public void Dispose() => Interlocked.Exchange(ref session, null)?.Release(this);
}

public sealed partial class IlSession
{
    private readonly PortableResettableWeakTable<IlInstance, GuestObject> instances = new();

    public IlInstance CreateInstance(string typeName, Type[] parameterTypes, params object?[] arguments)
    {
        lock (gate)
        {
            var vm = Runtime;
            var owner = EntryType(typeName);
            if (!owner.IsClass || owner.IsValueType || owner.IsAbstract || owner.HasGenericParameters ||
                owner.BaseType?.FullName == "System.MulticastDelegate")
                throw new ArgumentException($"Expected a concrete non-generic guest class: '{typeName}'.", nameof(typeName));
            var obj = (GuestObject)InvokeMember(vm, owner, null, ".ctor", typeof(void), parameterTypes, arguments, construct: true)!;
            var handle = new IlInstance(this);
            instances.Add(handle, obj);
            return handle;
        }
    }

    internal object? InvokeInstance(IlInstance handle, string method, Type result, Type[] signature, object?[] arguments)
    {
        lock (gate)
        {
            var vm = Runtime;
            if (!instances.TryGetValue(handle, out var obj)) throw new ObjectDisposedException(nameof(IlInstance));
            return InvokeMember(vm, vm.FindGuestType(obj.Type)!, obj, method, result, signature, arguments);
        }
    }

    internal void Release(IlInstance handle)
    {
        lock (gate) instances.Remove(handle);
    }
}
