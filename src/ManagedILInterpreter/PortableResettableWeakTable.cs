using System;
using System.Runtime.CompilerServices;

namespace ManagedILInterpreter;

// Preserve ephemeron behavior: neither the key nor a value's reference back to the key
// keeps an otherwise unreachable key alive. The portable write lock also covers replacement
// of the backing table; the user factory runs outside it and is allowed to run more than once.
internal sealed class PortableResettableWeakTable<TKey,
#if !NETSTANDARD2_0
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
#endif
    TValue> where TKey : class where TValue : class?
{
#if NETSTANDARD2_0
    private readonly object gate = new();
    private ConditionalWeakTable<TKey, TValue> table = new();
#else
    private readonly ConditionalWeakTable<TKey, TValue> table = new();
#endif

    public void Clear()
    {
#if NETSTANDARD2_0
        lock (gate) table = new();
#else
        table.Clear();
#endif
    }

    public void Add(TKey key, TValue value)
    {
#if NETSTANDARD2_0
        lock (gate) table.Add(key, value);
#else
        table.Add(key, value);
#endif
    }

    public bool TryAdd(TKey key, TValue value)
    {
#if NETSTANDARD2_0
        lock (gate)
        {
            if (table.TryGetValue(key, out _)) return false;
            table.Add(key, value);
            return true;
        }
#else
        return table.TryAdd(key, value);
#endif
    }

    public void AddOrUpdate(TKey key, TValue value)
    {
#if NETSTANDARD2_0
        lock (gate)
        {
            table.Remove(key);
            table.Add(key, value);
        }
#else
        table.AddOrUpdate(key, value);
#endif
    }

    public bool Remove(TKey key)
    {
#if NETSTANDARD2_0
        lock (gate) return table.Remove(key);
#else
        return table.Remove(key);
#endif
    }

    public bool Remove(TKey key, out TValue value)
    {
#if NETSTANDARD2_0
        lock (gate)
        {
            if (!table.TryGetValue(key, out value!)) return false;
            return table.Remove(key);
        }
#else
        return table.Remove(key, out value!);
#endif
    }

    public bool TryGetValue(TKey key, out TValue value)
    {
#if NETSTANDARD2_0
        lock (gate) return table.TryGetValue(key, out value!);
#else
        return table.TryGetValue(key, out value!);
#endif
    }

    public TValue GetValue(TKey key, ConditionalWeakTable<TKey, TValue>.CreateValueCallback createValueCallback)
    {
#if NETSTANDARD2_0
        PortableHostGuards.ThrowIfNull(createValueCallback);
        if (TryGetValue(key, out var old)) return old;
        return GetOrAdd(key, createValueCallback(key));
#else
        return table.GetValue(key, createValueCallback);
#endif
    }

    public TValue GetOrAdd(TKey key, TValue value)
    {
#if NETSTANDARD2_0
        lock (gate)
        {
            if (table.TryGetValue(key, out var old)) return old;
            table.Add(key, value);
            return value;
        }
#else
        return table.GetOrAdd(key, value);
#endif
    }
}
