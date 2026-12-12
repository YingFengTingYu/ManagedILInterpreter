using System.Runtime.CompilerServices;

namespace ManagedILInterpreter;

// Only unboxed CLI values use the numeric buffer. Object references (including
// boxed numbers) keep their identity. Markers are private and cannot reach IL.
internal sealed class EvaluationStack
{
    private static readonly object Signed = new();
    private static readonly object Unsigned = new();
    private object?[] items = [];
    private WideValue[]? words;
    private int count;

    internal int Count => count;
    internal GuestObject.ScalarValue? Snapshot => count == 0 ? null : items[count - 1] as GuestObject.ScalarValue;

    [MethodImplAttribute(MethodImplOptions.AggressiveInlining)]
    internal void Push(object? value)
    {
        if (count == items.Length) Grow();
        items[count++] = value;
    }

    private void Grow()
    {
        int capacity = count == 0 ? 4 : checked(count * 2);
        Array.Resize(ref items, capacity);
        if (words != null) Array.Resize(ref words, capacity);
    }

    internal void PushNumber(WideValue word, WideKind kind)
    {
        if (kind is not (WideKind.Signed or WideKind.Unsigned))
        {
            Push(word.Box(kind));
            return;
        }
        if (count == items.Length) Grow();
        words ??= new WideValue[items.Length];
        words[count] = word;
        items[count++] = kind == WideKind.Signed ? Signed : Unsigned;
    }

    // Inspect operands without consuming them. An incompatible signature can
    // still use the ordinary call path with the original stack untouched.
    internal bool TryNumber(int depth, WideKind kind, out WideValue word)
    {
        int index = count - depth - 1;
        var value = items[index];
        if (value != Signed && value != Unsigned) return WideValue.TryRead(value, kind, out word);
        word = words![index];
        return kind == (value == Signed ? WideKind.Signed : WideKind.Unsigned);
    }

    internal bool TryDuplicateNumber()
    {
        if (count == 0) return false;
        var tag = items[count - 1];
        if (tag != Signed && tag != Unsigned) return false;
        PushNumber(words![count - 1], tag == Signed ? WideKind.Signed : WideKind.Unsigned);
        return true;
    }

    internal bool HoldsNumber(Mono.Cecil.TypeReference type)
    {
        if (count == 0) return false;
        var tag = items[count - 1];
        return tag == Signed && WideValue.Kind(type) == WideKind.Signed ||
               tag == Unsigned && WideValue.Kind(type) == WideKind.Unsigned;
    }

    // A numeric plan can borrow the exact argument slice. Only private tags
    // are left above count, so no guest objects are retained across calls.
    internal bool TryTakeWide(WideKind[] parameters, out WideValue[] buffer, out int slot)
    {
        slot = count - parameters.Length;
        buffer = words!;
        if (words == null || slot < 0 || parameters.Length == 0) return false;
        for (int i = 0; i < parameters.Length; i++)
        {
            var tag = items[slot + i];
            if (tag == Signed && parameters[i] == WideKind.Signed ||
                tag == Unsigned && parameters[i] == WideKind.Unsigned) continue;
            return false;
        }
        count = slot;
        return true;
    }

    internal object? Peek(int depth = 0)
    {
        int index = count - depth - 1;
        var value = items[index];
        if (value == Signed) return words![index].Box(WideKind.Signed);
        if (value == Unsigned) return words![index].Box(WideKind.Unsigned);
        return value;
    }

    internal void Drop() => items[--count] = null;

    internal object? Pop()
    {
        var value = Peek();
        Drop();
        return value;
    }

    internal void Clear()
    {
        Array.Clear(items, 0, count);
        count = 0;
    }

    internal void Replace(int depth, object? value) => items[count - depth - 1] = value;

    internal bool Any(Predicate<object?> predicate)
    {
        for (int i = 0; i < count; i++)
            if (predicate(Peek(i))) return true;
        return false;
    }
}
