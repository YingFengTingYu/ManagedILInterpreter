// Queue, Stack and List capacity/iterator behavior follows the .NET 10 runtime
// implementations, Copyright (c) .NET Foundation and Contributors, MIT license.
using System;
using System.Collections;
using System.Collections.Generic;

namespace ManagedILInterpreter;

internal sealed class PortableQueue<T> : IEnumerable<T>
{
    private T[] storage = Array.Empty<T>();
    private int head, tail, count, version;

    public int Count => count;
    private int Offset(int offset)
    {
        int i = head + offset;
        return (uint)i < (uint)storage.Length ? i : i - storage.Length;
    }

    private void Resize(int capacity)
    {
        var growth = new T[capacity];
        int block = Math.Min(count, storage.Length - head);
        Array.Copy(storage, head, growth, 0, block);
        Array.Copy(storage, 0, growth, block, count - block);
        storage = growth;
        head = 0;
        tail = count == capacity ? 0 : count;
        version++;
    }

    public int EnsureCapacity(int capacity)
    {
        PortableHostGuards.ThrowIfNegative(capacity);
        if (storage.Length < capacity)
        {
            int growth = unchecked(storage.Length * 2);
            if ((uint)growth > PortableHostUtilities.ArrayMaxLength) growth = PortableHostUtilities.ArrayMaxLength;
            Resize(Math.Max(capacity, Math.Max(growth, storage.Length + 4)));
        }
        return storage.Length;
    }

    public void Enqueue(T item)
    {
        if (count == storage.Length) EnsureCapacity(count + 1);
        storage[tail] = item;
        tail = tail + 1 == storage.Length ? 0 : tail + 1;
        count++;
        version++;
    }

    public T Dequeue()
    {
        if (TryDequeue(out var value)) return value;
        throw new InvalidOperationException("Queue empty.");
    }

    public bool TryDequeue(out T value)
    {
        if (!TryPeek(out value!)) return false;
        storage[head] = default!;
        head = head + 1 == storage.Length ? 0 : head + 1;
        count--;
        version++;
        return true;
    }

    public T Peek()
    {
        if (TryPeek(out var value)) return value;
        throw new InvalidOperationException("Queue empty.");
    }

    public bool TryPeek(out T value)
    {
        value = count == 0 ? default! : storage[head];
        return count != 0;
    }

    public void TrimExcess()
    {
        if (count < (int)(storage.Length * 0.9)) Resize(count);
    }

    public void Clear()
    {
        int block = Math.Min(count, storage.Length - head);
        Array.Clear(storage, head, block);
        Array.Clear(storage, 0, count - block);
        head = tail = count = 0;
        version++;
    }

    public Enumerator GetEnumerator() => new(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => count == 0 ? ((IEnumerable<T>)Array.Empty<T>()).GetEnumerator() : GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();

    public struct Enumerator : IEnumerator<T>
    {
        private readonly PortableQueue<T> owner;
        private readonly int version;
        private int index;
        private T current;

        internal Enumerator(PortableQueue<T> queue)
        {
            owner = queue;
            version = queue.version;
            current = default!;
            index = -1;
        }
        public T Current => current;
        object? IEnumerator.Current => Current;
        public bool MoveNext()
        {
            if (version != owner.version) throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            int next = index + 1;
            if ((uint)next < (uint)owner.count)
            {
                index = next;
                current = owner.storage[owner.Offset(next)];
                return true;
            }
            Dispose();
            return false;
        }
        public void Dispose() { index = -2; current = default!; }
        void IEnumerator.Reset()
        {
            if (version != owner.version) throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            index = -1;
            current = default!;
        }
    }
}

internal sealed class PortableStack<T> : IEnumerable<T>
{
    private T[] storage;
    private int count, version;

    public PortableStack(int capacity)
    {
        PortableHostGuards.ThrowIfNegative(capacity);
        storage = capacity == 0 ? Array.Empty<T>() : new T[capacity];
    }

    public int Count => count;
    public int EnsureCapacity(int capacity)
    {
        PortableHostGuards.ThrowIfNegative(capacity);
        if (storage.Length < capacity)
        {
            int growth = storage.Length == 0 ? 4 : unchecked(storage.Length * 2);
            if ((uint)growth > PortableHostUtilities.ArrayMaxLength) growth = PortableHostUtilities.ArrayMaxLength;
            Array.Resize(ref storage, Math.Max(capacity, growth));
        }
        return storage.Length;
    }

    public void Push(T value)
    {
        if (count == storage.Length) EnsureCapacity(count + 1);
        storage[count++] = value;
        version++;
    }

    public bool TryPop(out T value)
    {
        if (!TryPeek(out value!)) return false;
        storage[--count] = default!;
        version++;
        return true;
    }

    public T Pop()
    {
        if (TryPop(out var value)) return value;
        throw new InvalidOperationException("Stack empty.");
    }

    public bool TryPeek(out T value)
    {
        value = count == 0 ? default! : storage[count - 1];
        return count != 0;
    }

    public T Peek()
    {
        if (TryPeek(out var value)) return value;
        throw new InvalidOperationException("Stack empty.");
    }

    public void Clear()
    {
        Array.Clear(storage, 0, count);
        count = 0;
        version++;
    }

    public void TrimExcess()
    {
        if (count < (int)(storage.Length * 0.9)) Array.Resize(ref storage, count);
    }

    public Enumerator GetEnumerator() => new(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => count == 0 ? ((IEnumerable<T>)Array.Empty<T>()).GetEnumerator() : GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();

    public struct Enumerator : IEnumerator<T>
    {
        private readonly PortableStack<T> owner;
        private readonly int version;
        private int index;
        private T current;

        internal Enumerator(PortableStack<T> stack)
        {
            owner = stack;
            version = stack.version;
            index = stack.count;
            current = default!;
        }
        public T Current => current;
        object? IEnumerator.Current => Current;
        public bool MoveNext()
        {
            if (version != owner.version) throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            int next = index - 1;
            if (next >= 0)
            {
                index = next;
                current = owner.storage[index];
                return true;
            }
            index = -1;
            current = default!;
            return false;
        }
        public void Dispose() => index = -1;
        void IEnumerator.Reset()
        {
            if (version != owner.version) throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            index = owner.count;
            current = default!;
        }
    }
}
