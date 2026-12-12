using System;
using System.Collections;
using System.Collections.Generic;

namespace ManagedILInterpreter;

// The guest set needs the stored (not the lookup) key and .NET 10 iterator invalidation rules.
internal sealed class PortableGuestSet<T> : IEnumerable<T>
{
    private struct Entry
    {
        public int Hash, Next;
        public T Value;
        public bool Used;
    }

    private int[] buckets;
    private Entry[] entries;
    private int used, count, version, free = -1;
    private readonly IEqualityComparer<T> comparer;

    public PortableGuestSet(IEqualityComparer<T> comparer) : this(0, comparer) { }
    public PortableGuestSet(int capacity, IEqualityComparer<T> comparer)
    {
        PortableHostGuards.ThrowIfNegative(capacity);
        this.comparer = comparer;
        buckets = capacity == 0 ? Array.Empty<int>() : new int[Math.Max(capacity, 3)];
        entries = buckets.Length == 0 ? Array.Empty<Entry>() : new Entry[buckets.Length];
    }

    public int Count => count;
    private int Hash(T value) => value is null ? 0 : comparer.GetHashCode(value);
    private static int Bucket(int hash, int length) => (int)((uint)hash % (uint)length);
    private int Find(T value, int hash)
    {
        if (buckets.Length == 0) return -1;
        int hops = 0;
        for (int i = buckets[Bucket(hash, buckets.Length)] - 1; (uint)i < (uint)used; i = entries[i].Next)
        {
            if (++hops > entries.Length) throw new InvalidOperationException("Concurrent operations are not supported.");
            if (entries[i].Hash == hash && comparer.Equals(entries[i].Value, value)) return i;
        }
        return -1;
    }

    private void Grow()
    {
        int length = entries.Length == 0 ? 3 : checked(entries.Length * 2 + 1);
        Array.Resize(ref entries, length);
        buckets = new int[length];
        for (int i = 0; i < used; i++)
        {
            if (!entries[i].Used) continue;
            int bucket = Bucket(entries[i].Hash, length);
            entries[i].Next = buckets[bucket] - 1;
            buckets[bucket] = i + 1;
        }
    }

    public bool Add(T item) => Add(item, out _);

    private bool Add(T item, out int index)
    {
        int hash = Hash(item);
        index = Find(item, hash);
        if (index >= 0) return false;
        if (free >= 0)
        {
            index = free;
            free = entries[free].Next;
        }
        else
        {
            if (used == entries.Length) Grow();
            index = used++;
        }
        int bucket = Bucket(hash, buckets.Length);
        entries[index] = new Entry { Hash = hash, Next = buckets[bucket] - 1, Value = item, Used = true };
        buckets[bucket] = index + 1;
        count++;
        version++;
        return true;
    }

    public bool Contains(T item) => buckets.Length != 0 && Find(item, Hash(item)) >= 0;
    public bool TryGetValue(T equalValue, out T actualValue)
    {
        int index = buckets.Length == 0 ? -1 : Find(equalValue, Hash(equalValue));
        actualValue = index >= 0 ? entries[index].Value : default!;
        return index >= 0;
    }

    public bool Remove(T item)
    {
        if (buckets.Length == 0) return false;
        int hash = Hash(item);
        int bucket = Bucket(hash, buckets.Length);
        int previous = -1, hops = 0;
        for (int i = buckets[bucket] - 1; (uint)i < (uint)used; previous = i, i = entries[i].Next)
        {
            if (++hops > entries.Length) throw new InvalidOperationException("Concurrent operations are not supported.");
            if (entries[i].Hash != hash || !comparer.Equals(entries[i].Value, item)) continue;
            if (previous < 0) buckets[bucket] = entries[i].Next + 1;
            else entries[previous].Next = entries[i].Next;
            entries[i] = new Entry { Next = free };
            free = i;
            count--;
            return true;
        }
        return false;
    }

    public void Clear()
    {
        if (used == 0) return;
        Array.Clear(buckets, 0, buckets.Length);
        Array.Clear(entries, 0, used);
        count = used = 0;
        free = -1;
    }

    public void UnionWith(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        foreach (T item in other) Add(item);
    }

    public void IntersectWith(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (count == 0 || ReferenceEquals(this, other)) return;
        if (other is ICollection<T> { Count: 0 }) { Clear(); return; }
        var keep = new HashSet<int>();
        int limit = used;
        foreach (T item in other)
        {
            int i = Find(item, Hash(item));
            if (i >= 0) keep.Add(i);
        }
        for (int i = 0; i < limit; i++)
            if (entries[i].Used && !keep.Contains(i)) Remove(entries[i].Value);
    }

    public void ExceptWith(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (count == 0) return;
        if (ReferenceEquals(this, other)) { Clear(); return; }
        foreach (T item in other) Remove(item);
    }

    public void SymmetricExceptWith(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (ReferenceEquals(this, other)) { Clear(); return; }
        if (count == 0) { UnionWith(other); return; }
        var added = new HashSet<int>();
        var remove = new HashSet<int>();
        int initial = used;
        foreach (T item in other)
        {
            if (Add(item, out int i)) added.Add(i);
            else if (!added.Contains(i)) remove.Add(i);
        }
        for (int i = 0; i < initial; i++)
            if (remove.Contains(i) && entries[i].Used) Remove(entries[i].Value);
    }

    public bool IsSubsetOf(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (count == 0 || ReferenceEquals(this, other)) return true;
        var (matches, _) = Matches(other, stopOnMissing: false);
        return matches == count;
    }

    public bool IsProperSubsetOf(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (ReferenceEquals(this, other)) return false;
        if (count == 0)
        {
            using var items = other.GetEnumerator();
            return items.MoveNext();
        }
        var (matches, missing) = Matches(other, stopOnMissing: false);
        return matches == count && missing;
    }

    public bool IsSupersetOf(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (ReferenceEquals(this, other)) return true;
        foreach (T item in other) if (!Contains(item)) return false;
        return true;
    }

    public bool IsProperSupersetOf(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (count == 0 || ReferenceEquals(this, other)) return false;
        var (matches, missing) = Matches(other, stopOnMissing: true);
        return matches < count && !missing;
    }

    public bool Overlaps(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (count == 0) return false;
        foreach (T item in other) if (Contains(item)) return true;
        return false;
    }

    public bool SetEquals(IEnumerable<T> other)
    {
        PortableHostGuards.ThrowIfNull(other);
        if (ReferenceEquals(this, other)) return true;
        var (matches, missing) = Matches(other, stopOnMissing: true);
        return matches == count && !missing;
    }

    private (int Matches, bool Missing) Matches(IEnumerable<T> other, bool stopOnMissing)
    {
        var seen = new HashSet<int>();
        bool missing = false;
        foreach (T item in other)
        {
            int i = buckets.Length == 0 ? -1 : Find(item, Hash(item));
            if (i >= 0) seen.Add(i);
            else
            {
                missing = true;
                if (stopOnMissing) break;
            }
        }
        return (seen.Count, missing);
    }

    public Enumerator GetEnumerator() => new(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => count == 0 ? ((IEnumerable<T>)Array.Empty<T>()).GetEnumerator() : GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();

    public struct Enumerator : IEnumerator<T>
    {
        private readonly PortableGuestSet<T> set;
        private readonly int version;
        private int index;
        private T current;
        internal Enumerator(PortableGuestSet<T> owner)
        {
            set = owner;
            version = owner.version;
            index = 0;
            current = default!;
        }
        public bool MoveNext()
        {
            CheckVersion();
            while (index < set.used)
            {
                ref Entry entry = ref set.entries[index++];
                if (!entry.Used) continue;
                current = entry.Value;
                return true;
            }
            index = set.used + 1;
            current = default!;
            return false;
        }
        public T Current => current;
        object? IEnumerator.Current => index != 0 && index != set.used + 1 ? current
            : throw new InvalidOperationException("Enumeration has either not started or has already finished.");
        public void Dispose() { }
        void IEnumerator.Reset()
        {
            CheckVersion();
            index = 0;
            current = default!;
        }
        private void CheckVersion()
        {
            if (version != set.version) throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
        }
    }
}
