using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PortableGuest;

public static class Rules
{
    public static int ListSpan(int n)
    {
        List<int> values = [1, 2, n];
        var view = CollectionsMarshal.AsSpan(values);
        view[0] = n;
        values[1] = 17;
        var sum = values[0] + view[1] + view[2];
        CollectionsMarshal.SetCount(values, 1);
        CollectionsMarshal.SetCount(values, 3);
        CollectionsMarshal.AsSpan(values)[2] = 5;
        return sum + values.Count + values[2] + CollectionsMarshal.AsSpan<int>(null).Length;
    }

    public static int Wide(int x, int y)
    {
        Int128 a = x;
        Int128 b = y;
        UInt128 bits = unchecked((UInt128)(a ^ -b));
        UInt128 shifted = (bits << x) | (bits >> y);
        UInt128 product = unchecked((shifted + (byte)y) * (UInt128)x);
        int flags = (a < b ? 1 : 0) | (a >= b ? 2 : 0) | (a == b ? 4 : 0);
        return unchecked((int)(ulong)product ^ (int)(ulong)(product >> 64) ^ flags);
    }

    public static int WideOverflow(int x) => checked((int)((Int128)x + 1));

    public static int Arithmetic(int count)
    {
        int value = 17;
        for (int i = 0; i < count; i++)
            value = unchecked((value ^ i) * 1664525 + 1013904223);
        return value;
    }

    public static int Calls(int count)
    {
        int value = 17;
        for (int i = 0; i < count; i++)
            value = Step(value, i);
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Step(int value, int index) => unchecked((value ^ index) * 1664525 + 1013904223);

    public static int Damage(int health, int power, int armor)
    {
        int hit = power > armor ? power - armor : 1;
        return hit >= health ? 0 : health - hit;
    }

    public static int Mix(int value, int shift)
    {
        value = ~value;
        return (int)((uint)value >> shift) ^ (value << -shift) ^ (value >> shift);
    }

    public static int ListSum(int count)
    {
        var list = new List<int>();
        for (int i = 0; i < count; i++) list.Add(i);
        int total = 0;
        for (int i = 0; i < list.Count; i++) total += list[i];
        return total;
    }

    public static int CheckedAdd(int x, int y) => checked(x + y);
    public static int Recursive(int n) => n <= 0 ? 0 : 1 + Recursive(n - 1);

    public static int Compare(int x, int y)
    {
        if ((uint)x < (uint)y) return x < y ? -1 : 1;
        return (uint)x > (uint)y ? 2 : 0;
    }

    public static int Nested(int a, int b) => a + Mix(Step(a, b), Damage(100, a, b));

    private interface IRule { int Value(); }
    private class Base : IRule { public virtual int Value() => 3; }
    private sealed class Derived : Base { public override int Value() => 5; }
    private class Cell<T>
    {
        public T Item;
        public T Read() => Item;
    }

    private static T RoundTrip<T>(T value) => new Cell<T> { Item = value }.Read();

    public static int Dispatch(int selector)
    {
        Base receiver = selector > 0 ? new Derived() : new Base();
        IRule viaInterface = receiver;
        return receiver.Value() + viaInterface.Value() + RoundTrip(17) + RoundTrip("abc").Length;
    }
}

public static class Initialized
{
    static Initialized() => throw new InvalidOperationException();
    public static int Identity(int value) => value;
}
