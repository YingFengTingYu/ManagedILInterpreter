using System;
using System.Numerics;

namespace ManagedILInterpreter;

internal readonly partial struct PortableHalf
{
    public static explicit operator checked byte(PortableHalf value) => checked((byte)(float)value);
    public static explicit operator checked char(PortableHalf value) => checked((char)(float)value);
    public static explicit operator checked PortableInt128(PortableHalf value) => checked((PortableInt128)(double)value);
    public static explicit operator checked short(PortableHalf value) => checked((short)(float)value);
    public static explicit operator checked int(PortableHalf value) => checked((int)(float)value);
    public static explicit operator checked long(PortableHalf value) => checked((long)(float)value);
    public static explicit operator checked nint(PortableHalf value) => checked((nint)(float)value);
    public static explicit operator checked sbyte(PortableHalf value) => checked((sbyte)(float)value);
    public static explicit operator checked PortableUInt128(PortableHalf value) => checked((PortableUInt128)(double)value);
    public static explicit operator checked ushort(PortableHalf value) => checked((ushort)(float)value);
    public static explicit operator checked uint(PortableHalf value) => checked((uint)(float)value);
    public static explicit operator checked ulong(PortableHalf value) => checked((ulong)(float)value);
    public static explicit operator checked nuint(PortableHalf value) => checked((nuint)(float)value);
    public static explicit operator byte(PortableHalf value) => unchecked((byte)HalfInteger(value, 32, unsigned: false));
    public static explicit operator char(PortableHalf value) => unchecked((char)HalfInteger(value, 32, unsigned: false));
    public static explicit operator decimal(PortableHalf value) => (decimal)(float)value;
    public static explicit operator PortableHalf(char value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(decimal value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(short value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(int value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(long value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(nint value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(ushort value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(uint value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(ulong value) => (PortableHalf)(float)value;
    public static explicit operator PortableHalf(nuint value) => (PortableHalf)(float)value;
    public static explicit operator PortableInt128(PortableHalf value) => unchecked((PortableInt128)(double)value);
    public static explicit operator short(PortableHalf value) => unchecked((short)HalfInteger(value, 32, unsigned: false));
    public static explicit operator int(PortableHalf value) => unchecked((int)HalfInteger(value, 32, unsigned: false));
    public static explicit operator long(PortableHalf value) => unchecked((long)HalfInteger(value, 64, unsigned: false));
    public static explicit operator nint(PortableHalf value) => unchecked((nint)HalfInteger(value, IntPtr.Size * 8, unsigned: false));
    public static explicit operator sbyte(PortableHalf value) => unchecked((sbyte)HalfInteger(value, 32, unsigned: false));
    public static explicit operator PortableUInt128(PortableHalf value) => unchecked((PortableUInt128)(double)value);
    public static explicit operator ushort(PortableHalf value) => unchecked((ushort)HalfInteger(value, 32, unsigned: false));
    public static explicit operator uint(PortableHalf value) => unchecked((uint)HalfInteger(value, 32, unsigned: true));
    public static explicit operator ulong(PortableHalf value) => unchecked((ulong)HalfInteger(value, 64, unsigned: true));
    public static explicit operator nuint(PortableHalf value) => unchecked((nuint)HalfInteger(value, IntPtr.Size * 8, unsigned: true));
    public static implicit operator PortableHalf(byte value) => (PortableHalf)(float)value;
    public static implicit operator PortableHalf(sbyte value) => (PortableHalf)(float)value;

    private static ulong HalfInteger(PortableHalf value, int width, bool unsigned)
    {
        float v = (float)value;
        if (float.IsNaN(v))
            return 0;
        if (unsigned)
        {
            if (v <= 0) return 0;
            if (float.IsPositiveInfinity(v)) return width == 32 ? uint.MaxValue : ulong.MaxValue;
            return (ulong)v;
        }

        if (float.IsNegativeInfinity(v))
            return width == 32 ? unchecked((ulong)int.MinValue) : unchecked((ulong)long.MinValue);
        if (float.IsPositiveInfinity(v))
            return width == 32 ? int.MaxValue : (ulong)long.MaxValue;
        return unchecked((ulong)(long)v);
    }
}

internal readonly partial struct PortableInt128
{
    public static explicit operator checked byte(PortableInt128 value) => (byte)value.Value;
    public static explicit operator checked char(PortableInt128 value) => (char)(ushort)value.Value;
    public static explicit operator checked PortableInt128(double value) => FromFloating(value, overflow: true);
    public static explicit operator checked PortableInt128(float value) => FromFloating(value, overflow: true);
    public static explicit operator checked short(PortableInt128 value) => (short)value.Value;
    public static explicit operator checked int(PortableInt128 value) => (int)value.Value;
    public static explicit operator checked long(PortableInt128 value) => (long)value.Value;
    public static explicit operator checked nint(PortableInt128 value) => checked((nint)(long)value.Value);
    public static explicit operator checked sbyte(PortableInt128 value) => (sbyte)value.Value;
    public static explicit operator checked PortableUInt128(PortableInt128 value) => PortableUInt128.Checked(value.Value);
    public static explicit operator checked ushort(PortableInt128 value) => (ushort)value.Value;
    public static explicit operator checked uint(PortableInt128 value) => (uint)value.Value;
    public static explicit operator checked ulong(PortableInt128 value) => (ulong)value.Value;
    public static explicit operator checked nuint(PortableInt128 value) => checked((nuint)(ulong)value.Value);
    public static explicit operator byte(PortableInt128 value) => unchecked((byte)value.Low);
    public static explicit operator char(PortableInt128 value) => unchecked((char)value.Low);
    public static explicit operator decimal(PortableInt128 value) => (decimal)value.Value;
    public static explicit operator double(PortableInt128 value) => PortableWideWord.ToRoundedDouble(value.Value);
    public static explicit operator PortableHalf(PortableInt128 value) => (PortableHalf)(double)value;
    public static explicit operator PortableInt128(decimal value) => Checked((BigInteger)value);
    public static explicit operator PortableInt128(double value) => FromFloating(value, overflow: false);
    public static explicit operator PortableInt128(float value) => FromFloating(value, overflow: false);
    public static explicit operator short(PortableInt128 value) => unchecked((short)value.Low);
    public static explicit operator int(PortableInt128 value) => unchecked((int)value.Low);
    public static explicit operator long(PortableInt128 value) => unchecked((long)value.Low);
    public static explicit operator nint(PortableInt128 value) => unchecked((nint)value.Low);
    public static explicit operator sbyte(PortableInt128 value) => unchecked((sbyte)value.Low);
    public static explicit operator float(PortableInt128 value) => (float)PortableWideWord.ToRoundedDouble(value.Value);
    public static explicit operator PortableUInt128(PortableInt128 value) => PortableUInt128.Wrap(value.Value);
    public static explicit operator ushort(PortableInt128 value) => unchecked((ushort)value.Low);
    public static explicit operator uint(PortableInt128 value) => unchecked((uint)value.Low);
    public static explicit operator ulong(PortableInt128 value) => unchecked((ulong)value.Low);
    public static explicit operator nuint(PortableInt128 value) => unchecked((nuint)value.Low);
    public static implicit operator PortableInt128(byte value) => new(0, (ulong)value);
    public static implicit operator PortableInt128(char value) => new(0, (ulong)value);
    public static implicit operator PortableInt128(short value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static implicit operator PortableInt128(int value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static implicit operator PortableInt128(long value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static implicit operator PortableInt128(nint value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)(long)value));
    public static implicit operator PortableInt128(sbyte value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static implicit operator PortableInt128(ushort value) => new(0, (ulong)value);
    public static implicit operator PortableInt128(uint value) => new(0, (ulong)value);
    public static implicit operator PortableInt128(ulong value) => new(0, (ulong)value);
    public static implicit operator PortableInt128(nuint value) => new(0, (ulong)value);

    private static PortableInt128 FromFloating(double value, bool overflow)
    {
        if (double.IsNaN(value))
            return overflow ? throw new OverflowException() : Zero;
        if (double.IsNegativeInfinity(value))
            return overflow ? throw new OverflowException() : MinValue;
        if (double.IsPositiveInfinity(value))
            return overflow ? throw new OverflowException() : MaxValue;
        var exact = new BigInteger(value);
        if (overflow) return Checked(exact);
        if (exact < PortableWideWord.MinSigned) return MinValue;
        if (exact > PortableWideWord.MaxSigned) return MaxValue;
        return Wrap(exact);
    }
}

internal readonly partial struct PortableUInt128
{
    public static explicit operator checked byte(PortableUInt128 value) => (byte)value.Value;
    public static explicit operator checked char(PortableUInt128 value) => (char)(ushort)value.Value;
    public static explicit operator checked PortableInt128(PortableUInt128 value) => PortableInt128.Checked(value.Value);
    public static explicit operator checked short(PortableUInt128 value) => (short)value.Value;
    public static explicit operator checked int(PortableUInt128 value) => (int)value.Value;
    public static explicit operator checked long(PortableUInt128 value) => (long)value.Value;
    public static explicit operator checked nint(PortableUInt128 value) => checked((nint)(long)value.Value);
    public static explicit operator checked sbyte(PortableUInt128 value) => (sbyte)value.Value;
    public static explicit operator checked PortableUInt128(double value) => FromFloating(value, overflow: true);
    public static explicit operator checked PortableUInt128(short value) => value < 0 ? throw new OverflowException() : new(0, (ulong)value);
    public static explicit operator checked PortableUInt128(int value) => value < 0 ? throw new OverflowException() : new(0, (ulong)value);
    public static explicit operator checked PortableUInt128(long value) => value < 0 ? throw new OverflowException() : new(0, (ulong)value);
    public static explicit operator checked PortableUInt128(nint value) => value < 0 ? throw new OverflowException() : new(0, (ulong)(long)value);
    public static explicit operator checked PortableUInt128(sbyte value) => value < 0 ? throw new OverflowException() : new(0, (ulong)value);
    public static explicit operator checked PortableUInt128(float value) => FromFloating(value, overflow: true);
    public static explicit operator checked ushort(PortableUInt128 value) => (ushort)value.Value;
    public static explicit operator checked uint(PortableUInt128 value) => (uint)value.Value;
    public static explicit operator checked ulong(PortableUInt128 value) => (ulong)value.Value;
    public static explicit operator checked nuint(PortableUInt128 value) => checked((nuint)(ulong)value.Value);
    public static explicit operator byte(PortableUInt128 value) => unchecked((byte)value.Low);
    public static explicit operator char(PortableUInt128 value) => unchecked((char)value.Low);
    public static explicit operator decimal(PortableUInt128 value) => (decimal)value.Value;
    public static explicit operator double(PortableUInt128 value) => PortableWideWord.ToRoundedDouble(value.Value);
    public static explicit operator PortableHalf(PortableUInt128 value) => (PortableHalf)(double)value;
    public static explicit operator PortableInt128(PortableUInt128 value) => PortableInt128.Wrap(value.Value);
    public static explicit operator short(PortableUInt128 value) => unchecked((short)value.Low);
    public static explicit operator int(PortableUInt128 value) => unchecked((int)value.Low);
    public static explicit operator long(PortableUInt128 value) => unchecked((long)value.Low);
    public static explicit operator nint(PortableUInt128 value) => unchecked((nint)value.Low);
    public static explicit operator sbyte(PortableUInt128 value) => unchecked((sbyte)value.Low);
    public static explicit operator float(PortableUInt128 value) => (float)PortableWideWord.ToRoundedDouble(value.Value);
    public static explicit operator PortableUInt128(decimal value) => Checked((BigInteger)value);
    public static explicit operator PortableUInt128(double value) => FromFloating(value, overflow: false);
    public static explicit operator PortableUInt128(short value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static explicit operator PortableUInt128(int value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static explicit operator PortableUInt128(long value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static explicit operator PortableUInt128(nint value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)(long)value));
    public static explicit operator PortableUInt128(sbyte value) => new(value < 0 ? ulong.MaxValue : 0UL, unchecked((ulong)value));
    public static explicit operator PortableUInt128(float value) => FromFloating(value, overflow: false);
    public static explicit operator ushort(PortableUInt128 value) => unchecked((ushort)value.Low);
    public static explicit operator uint(PortableUInt128 value) => unchecked((uint)value.Low);
    public static explicit operator ulong(PortableUInt128 value) => unchecked((ulong)value.Low);
    public static explicit operator nuint(PortableUInt128 value) => unchecked((nuint)value.Low);
    public static implicit operator PortableUInt128(byte value) => new(0, (ulong)value);
    public static implicit operator PortableUInt128(char value) => new(0, (ulong)value);
    public static implicit operator PortableUInt128(ushort value) => new(0, (ulong)value);
    public static implicit operator PortableUInt128(uint value) => new(0, (ulong)value);
    public static implicit operator PortableUInt128(ulong value) => new(0, (ulong)value);
    public static implicit operator PortableUInt128(nuint value) => new(0, (ulong)value);

    private static PortableUInt128 FromFloating(double value, bool overflow)
    {
        if (double.IsNaN(value))
            return overflow ? throw new OverflowException() : Zero;
        if (double.IsNegativeInfinity(value))
            return overflow ? throw new OverflowException() : MinValue;
        if (double.IsPositiveInfinity(value))
            return overflow ? throw new OverflowException() : MaxValue;
        if (value < 0)
            return overflow ? throw new OverflowException() : Zero;
        var exact = new BigInteger(value);
        if (overflow) return Checked(exact);
        if (exact > PortableWideWord.MaxUnsigned) return MaxValue;
        return Wrap(exact);
    }
}
