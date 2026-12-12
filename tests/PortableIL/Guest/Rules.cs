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

    private static class Numeric
    {
        internal static Int128 Threshold;

        private static bool Less(Int128 value) => value < Threshold;
        private static Int128 Select(Int128 value, bool negate) => negate ? -value : value;

        internal static Int128 Mix(Int128 signed, UInt128 unsigned, int shift)
        {
            UInt128 product = unchecked((unsigned + (byte)1) * (UInt128)signed);
            var high = (Int128)((product << shift) >> (shift - 1));
            Int128 result = Select(high, Less(signed));
            return (result ^ signed) & (Int128)(UInt128)(ulong)unsigned;
        }

        internal static Int128 Spin(Int128 value, int count)
        {
            while (count != 0)
            {
                value = unchecked((value + value) ^ (Int128)count);
                count--;
            }
            return value;
        }

        internal static Int128 Twice(Int128 value, int count) => Spin(value, count) + value;
        internal static Int128 Checked(Int128 value) => checked((int)value);
        internal static Int128 CheckedCaller(Int128 value) => Checked(value + value);
    }

    public static int WideMix(int x, int shift)
    {
        Numeric.Threshold = shift;
        UInt128 mask = unchecked((UInt128)((Int128)x - shift));
        var result = Numeric.Mix(x, mask, shift);
        return unchecked((int)result ^ (int)(result >> 64));
    }

    public static int WideLoop(int count) => unchecked((int)Numeric.Twice(1, count));

    public static int WideCatch(int value)
    {
        try { return (int)Numeric.CheckedCaller(value); }
        catch (OverflowException) { return -7; }
    }

    // Recursive calls keep both a local and an argument live across the next call.
    private static long Accumulate(int n, long seed)
    {
        if (n == 0) return seed;
        long prior = seed * 3 + n;
        return Accumulate(n - 1, prior) + seed + prior;
    }

    private struct Counter
    {
        internal Int128 Value;
        internal Counter(int value) => Value = value;
        internal void Bump() => Value += 1;
    }

    private static Counter CopyAndBump(Counter item)
    {
        item.Bump();
        return item;
    }

    private static long Divide(long value, int divisor) => value / divisor;

    public static int Reuse(int seed)
    {
        var original = new Counter(seed);
        var first = CopyAndBump(original);
        var second = CopyAndBump(first);
        object left = first.Value;
        object right = first.Value;
        if (ReferenceEquals(left, right) || original.Value != seed ||
            first.Value != (Int128)seed + 1 || second.Value != (Int128)seed + 2)
            return -1;
        long sum = Divide(Accumulate(4, seed), 3);
        try { sum += Divide(seed, 0); }
        catch (DivideByZeroException) { sum += Divide(Accumulate(3, seed + 1L), 2); }
        return (int)sum;
    }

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
