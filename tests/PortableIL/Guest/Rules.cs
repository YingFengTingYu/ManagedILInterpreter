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

    private static long Product(long x, long y)
    {
        long high = Math.BigMul(x, y, out long low);
        return high ^ low;
    }

    private static int CompareWide(Int128 left, Int128 right) => left.CompareTo(right);

    public static int ScalarLoop(int count)
    {
        long total = 17;
        for (int i = 0; i < count; i++)
        {
            long bits = Product(total, 6364136223846793005L);
            var (q, r) = long.DivRem(bits, 257);
            total = unchecked(q ^ (Math.Abs(r) << 48) ^ CompareWide(bits, total) ^ i);
        }
        return unchecked((int)total ^ (int)(total >> 32));
    }

    public static int ScalarCalls(int x, int y)
    {
        unchecked
        {
            long left = ((long)x << 32) | (uint)y;
            long right = ((long)y << 32) | ((uint)x | 1);
            long product = Product(left, right);
            var (q, r) = long.DivRem(left, (long)y * 2 + 3);
            long sign = Math.Abs(r);
            ulong bits = BitConverter.DoubleToUInt64Bits(x / 7.0);
            Int128 signed = left;
            int order = signed.CompareTo((Int128)right);
            UInt128 numerator = UInt128.MaxValue - bits;
            UInt128 divisor = (ulong)right;
            var pair = UInt128.DivRem(numerator, divisor);
            var saved = pair;
            pair.Quotient += 1;
            if (saved.Quotient != numerator / divisor || pair.Quotient == saved.Quotient)
                return -1;
            var result = product ^ q ^ sign ^ (long)bits ^ (long)(ulong)pair.Remainder ^
                (long)(ulong)(saved.Quotient >> 64);
            return (int)result ^ (int)(result >> 32) ^ order;
        }
    }

    public static int ScalarFailure(int mode)
    {
        long divisor = mode == 1 ? 0 : mode == 2 ? -1 : 3;
        UInt128 wide = mode is 4 or 5 ? (UInt128)0 : (UInt128)3;
        try
        {
            var (q, r) = long.DivRem(long.MinValue, divisor);
            var magnitude = Math.Abs(mode == 3 ? long.MinValue : r);
            if (mode != 5) return unchecked((int)(UInt128.MaxValue / wide) ^ (int)q ^ (int)magnitude);
            return (int)UInt128.DivRem(UInt128.MaxValue, wide).Remainder;
        }
        catch (DivideByZeroException) { return -11; }
        catch (OverflowException) { return -22; }
    }

    private class Container
    {
        internal Counter Cell;
        internal int[] Data;
        internal static Counter Global;
    }

    private sealed class Child : Container { }

    public static int FieldCopies(int seed)
    {
        var first = new Container { Cell = new(seed), Data = [seed, 3] };
        var second = new Container();
        var child = new Child();
        var previous = second.Cell;
        second.Cell = first.Cell;
        Container.Global = first.Cell;
        first.Cell.Bump();
        child.Cell = first.Cell;
        second.Data = first.Data;
        second.Data[0]++;
        var saved = Container.Global;
        Container.Global.Bump();
        return unchecked((int)(first.Cell.Value + 3 * second.Cell.Value + 7 * child.Cell.Value +
            13 * Container.Global.Value + 17 * saved.Value + previous.Value) + first.Data[0]);
    }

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

    public static int WideCast(int x, int shift)
    {
        unchecked
        {
            Int128 a = ((Int128)(uint)x << shift) * ~(Int128)(ulong)(long)shift;
            UInt128 b = (UInt128)(long)x;
            UInt128 before = b++;
            UInt128 bits = b | (UInt128)(a >> shift);
            return (int)((uint)bits ^ (uint)(a >> 64) ^ (uint)(bits >> 96)) ^
                (int)((long)a >> 32) ^ (b >= before ? 1 : 0);
        }
    }

    private readonly struct Unit(Int128 value)
    {
        internal Int128 Raw { get; } = value;
    }

    private static Unit Combine(Unit a, Unit b) => new(unchecked((a.Raw ^ b.Raw) + (a.Raw << 2)));

    private struct Word(UInt128 bits)
    {
        internal UInt128 Bits { get; set; } = bits;
    }

    private static Word Rotate(Word word) => new((word.Bits << 13) | (word.Bits >> 115));
    private static void ChangeWord(ref Word word) => word.Bits += 7;

    public static int StackSnapshots(int seed)
    {
        unchecked
        {
            Word current = new((UInt128)(long)seed);
            ref Word alias = ref current;
            Word saved = current = Rotate(current);
            object box = Rotate(saved);
            current = Rotate(current);
            ChangeWord(ref alias);
            var changed = (Word)box;
            changed.Bits += 23;
            return (int)(uint)(current.Bits ^ (saved.Bits << 3) ^ (changed.Bits << 9) ^
                (((Word)box).Bits << 17) ^ (alias.Bits >> 64));
        }
    }

    private static Int128 Blend(Int128 a, UInt128 b, Int128 c, UInt128 d, Int128 e, Int128 f) =>
        unchecked((a ^ (Int128)b) + (c * (Int128)d) + (e ^ (f >> 1)));
    private static long Narrow(Int128 value) => unchecked((long)value);
    private static bool Negative(Int128 value) => value < 0;
    private static int Fold(Int128 value) => unchecked((int)(value ^ (value >> 64)));

    public static int StackWide(int x, int y)
    {
        unchecked
        {
            Int128 a = (Int128)x << y;
            UInt128 b = (UInt128)(long)y;
            Int128 saved;
            Int128 result = a + (saved = Blend(a, b, -a, b << 63, y, x));
            object left = saved;
            object same = left;
            object right = saved;
            if (!ReferenceEquals(left, same) || ReferenceEquals(left, right)) return -1;
            return (int)(Narrow(result) ^ Narrow((Int128)left >> 64)) ^ (Negative(result) ? 17 : 31) ^ Fold(a);
        }
    }

    public static int StackLoop(int count)
    {
        Int128 value = 17;
        for (int i = 0; i < count; i++)
            value = unchecked(value + Blend(value, (UInt128)i, -value, (UInt128)value, i, value >> 64));
        return unchecked((int)(value ^ (value >> 64)));
    }

    private static Word RoundTripWord(Word a, Word b)
    {
        if (b.Bits == (UInt128)0) return a;
        var inner = RoundTripWord(new Word(a.Bits + 1), new Word(b.Bits - 1));
        return new Word(inner.Bits ^ a.Bits);
    }

    public static int StructAliases(int seed)
    {
        unchecked
        {
            Word source = new((UInt128)(long)seed);
            var value = RoundTripWord(source, new Word(3));
            var saved = value;
            object box = saved;
            object left = saved.Bits;
            object right = saved.Bits;
            if (ReferenceEquals(left, right)) return -1;
            value.Bits += 17;
            var copy = (Word)box;
            copy.Bits += 31;
            return (int)(uint)(source.Bits ^ (value.Bits << 3) ^ (saved.Bits << 9) ^
                (copy.Bits << 15) ^ (((Word)box).Bits >> 64));
        }
    }

    public static int StructLoop(int count)
    {
        Unit value = new(17);
        for (int i = 0; i < count; i++)
            value = Combine(value, new Unit(i));
        return unchecked((int)(value.Raw ^ (value.Raw >> 64)));
    }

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
        internal Int128 Next => ++Value;
    }

    private struct Pair
    {
        internal Counter First;
        internal Counter Second;
    }

    private static Int128 Advance(Counter copy) => copy.Next + copy.Next;
    private static void Change(ref Counter counter) => counter.Bump();

    public static int StructCopy(int seed)
    {
        var original = new Pair { First = new(seed), Second = new(7) };
        var copy = original;
        object boxed = copy.First;
        Change(ref copy.First);
        var tuple = (copy.First, copy.Second);
        var saved = tuple;
        tuple.Item2.Bump();
        var old = (Counter)boxed;
        old.Bump();
        return unchecked((int)(Advance(copy.First) + 3 * Advance(original.First) +
            5 * ((Counter)boxed).Value + 7 * old.Value + 11 * tuple.Item2.Value +
            13 * saved.Item2.Value + 17 * copy.Second.Value + 19 * copy.First.Value));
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
