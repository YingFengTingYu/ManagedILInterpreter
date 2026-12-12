using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace ManagedILInterpreter;

internal static class PortableHostCollections
{
#if NETSTANDARD2_0
    public static TValue? GetValueOrDefault<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> dictionary, TKey key)
    {
        PortableHostGuards.ThrowIfNull(dictionary);
        return dictionary.TryGetValue(key, out var value) ? value : default;
    }

    public static TValue GetValueOrDefault<TKey, TValue>(this IReadOnlyDictionary<TKey, TValue> dictionary, TKey key, TValue defaultValue)
    {
        PortableHostGuards.ThrowIfNull(dictionary);
        return dictionary.TryGetValue(key, out var value) ? value : defaultValue;
    }

    public static int EnsureCapacity<T>(this List<T> list, int capacity)
    {
        PortableHostGuards.ThrowIfNegative(capacity);
        if (list.Capacity < capacity)
        {
            int growth = list.Capacity == 0 ? 4 : unchecked(2 * list.Capacity);
            if ((uint)growth > PortableHostUtilities.ArrayMaxLength) growth = PortableHostUtilities.ArrayMaxLength;
            list.Capacity = Math.Max(capacity, growth);
        }
        return list.Capacity;
    }

    public static bool TryAdd<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key, TValue value) where TKey : notnull
    {
        if (dictionary.ContainsKey(key)) return false;
        dictionary.Add(key, value);
        return true;
    }

    public static bool Remove<TKey, TValue>(this Dictionary<TKey, TValue> dictionary, TKey key, out TValue value) where TKey : notnull
    {
        if (!dictionary.TryGetValue(key, out value!)) return false;
        return dictionary.Remove(key);
    }

    public static bool TryDequeue<T>(this Queue<T> queue, out T value)
    {
        bool found = queue.Count != 0;
        value = found ? queue.Dequeue() : default!;
        return found;
    }

    public static bool TryPeek<T>(this Queue<T> queue, out T value)
    {
        bool found = queue.Count != 0;
        value = found ? queue.Peek() : default!;
        return found;
    }

    public static bool TryPop<T>(this Stack<T> stack, out T value)
    {
        bool found = stack.Count != 0;
        value = found ? stack.Pop() : default!;
        return found;
    }

    public static bool TryPeek<T>(this Stack<T> stack, out T value)
    {
        bool found = stack.Count != 0;
        value = found ? stack.Peek() : default!;
        return found;
    }

    public static void Deconstruct<TKey, TValue>(this KeyValuePair<TKey, TValue> pair, out TKey key, out TValue value) =>
        (key, value) = (pair.Key, pair.Value);

    public static bool StartsWith(this string s, char value) => s.Length != 0 && s[0] == value;
    public static bool EndsWith(this string s, char value) => s.Length != 0 && s[s.Length - 1] == value;
    public static bool Contains(this string s, char value) => s.IndexOf(value) >= 0;

    public static T FirstOrDefault<T>(this IEnumerable<T> source, T defaultValue)
    {
        PortableHostGuards.ThrowIfNull(source);
        if (source is IList<T> list) return list.Count == 0 ? defaultValue : list[0];
        using var e = source.GetEnumerator();
        return e.MoveNext() ? e.Current : defaultValue;
    }

    public static T FirstOrDefault<T>(this IEnumerable<T> source, Func<T, bool> predicate, T defaultValue)
    {
        PortableHostGuards.ThrowIfNull(source);
        PortableHostGuards.ThrowIfNull(predicate);
        foreach (var item in source)
            if (predicate(item)) return item;
        return defaultValue;
    }

    public static IEnumerable<(TFirst First, TSecond Second)> Zip<TFirst, TSecond>(this IEnumerable<TFirst> first, IEnumerable<TSecond> second)
    {
        PortableHostGuards.ThrowIfNull(first);
        PortableHostGuards.ThrowIfNull(second);
        return Enumerate(first, second);

        static IEnumerable<(TFirst First, TSecond Second)> Enumerate(IEnumerable<TFirst> first, IEnumerable<TSecond> second)
        {
            using var a = first.GetEnumerator();
            using var b = second.GetEnumerator();
            while (a.MoveNext() && b.MoveNext())
                yield return (a.Current, b.Current);
        }
    }
#endif

    public static Dictionary<TKey, TValue> CopyDictionary<TKey, TValue>(IEnumerable<KeyValuePair<TKey, TValue>> values, IEqualityComparer<TKey>? comparer)
        where TKey : notnull
    {
#if NETSTANDARD2_0
        var result = new Dictionary<TKey, TValue>(comparer);
        foreach (var pair in values) result.Add(pair.Key, pair.Value);
        return result;
#else
        return new Dictionary<TKey, TValue>(values, comparer);
#endif
    }

    public static T[] CopyRange<T>(T[] array, Range range)
    {
#if NETSTANDARD2_0
        PortableHostGuards.ThrowIfNull(array);
        var (offset, length) = range.GetOffsetAndLength(array.Length);
        if (array.GetType() == typeof(T[]))
        {
            if (length == 0) return Array.Empty<T>();
            var result = new T[length];
            Array.Copy(array, offset, result, 0, length);
            return result;
        }
        // Preserve the runtime element type of a covariant array even if the slice is empty.
        var covariant = (T[])Array.CreateInstance(array.GetType().GetElementType()!, length);
        Array.Copy(array, offset, covariant, 0, length);
        return covariant;
#else
        return RuntimeHelpers.GetSubArray(array, range);
#endif
    }

    public static bool IsSzArray(Type type)
    {
#if NETSTANDARD2_0
        return type.IsArray && type.GetArrayRank() == 1 && type == type.GetElementType()!.MakeArrayType();
#else
        return type.IsSZArray;
#endif
    }

    public static TimeSpan GetElapsedTime(long startingTimestamp) => GetElapsedTime(startingTimestamp, Stopwatch.GetTimestamp());

    public static TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp)
    {
#if NETSTANDARD2_0
        double tickFrequency = (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        return new TimeSpan(unchecked((long)(unchecked(endingTimestamp - startingTimestamp) * tickFrequency)));
#else
        return Stopwatch.GetElapsedTime(startingTimestamp, endingTimestamp);
#endif
    }
}
