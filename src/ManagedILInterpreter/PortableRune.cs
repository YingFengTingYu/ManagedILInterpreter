#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
global using Rune = ManagedILInterpreter.PortableRune;

using System;

namespace ManagedILInterpreter;

// Host representation for the Rune members that BclBindings.txt exposes.
internal readonly struct PortableRune : IEquatable<PortableRune>
{
    private readonly int value;

    public PortableRune(char ch)
    {
        if (char.IsSurrogate(ch)) throw new ArgumentOutOfRangeException(nameof(ch));
        value = ch;
    }
    public PortableRune(int value) : this(unchecked((uint)value)) { }

    public PortableRune(uint value)
    {
        if (!IsScalar(value)) throw new ArgumentOutOfRangeException(nameof(value));
        this.value = (int)value;
    }

    public PortableRune(char highSurrogate, char lowSurrogate) =>
        value = char.ConvertToUtf32(highSurrogate, lowSurrogate);

    public int Value => value;
    internal bool IsBmp => value <= char.MaxValue;
    private static bool IsScalar(uint value) => value <= 0x10FFFF && (value < 0xD800 || value > 0xDFFF);

    public static bool TryCreate(char ch, out PortableRune result) => TryCreate((uint)ch, out result);
    public static bool TryCreate(int value, out PortableRune result) => TryCreate(unchecked((uint)value), out result);

    public static bool TryCreate(uint value, out PortableRune result)
    {
        if (!IsScalar(value)) { result = default; return false; }
        result = new PortableRune(value);
        return true;
    }

    public static bool TryCreate(char highSurrogate, char lowSurrogate, out PortableRune result)
    {
        if (!char.IsHighSurrogate(highSurrogate) || !char.IsLowSurrogate(lowSurrogate))
        {
            result = default;
            return false;
        }
        result = new PortableRune(highSurrogate, lowSurrogate);
        return true;
    }

    internal int EncodeToUtf16(Span<char> destination)
    {
        if (destination.Length < (IsBmp ? 1 : 2)) throw new ArgumentException("Destination is too short.", nameof(destination));
        if (IsBmp)
        {
            destination[0] = (char)value;
            return 1;
        }

        int supplementary = value - 0x10000;
        destination[0] = (char)(0xD800 + (supplementary >> 10));
        destination[1] = (char)(0xDC00 + (supplementary & 0x3FF));
        return 2;
    }

    public bool Equals(PortableRune other) => value == other.value;
    public override bool Equals(object? obj) => obj is PortableRune other && Equals(other);
    public override int GetHashCode() => value;
    public override string ToString() => char.ConvertFromUtf32(value);

    public static bool operator ==(PortableRune left, PortableRune right) => left.Equals(right);
    public static bool operator !=(PortableRune left, PortableRune right) => !left.Equals(right);
}
#endif
