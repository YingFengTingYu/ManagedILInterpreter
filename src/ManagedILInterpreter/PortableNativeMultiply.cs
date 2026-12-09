using System;

namespace ManagedILInterpreter;

internal static class PortableNativeMultiply
{
    private static ulong High(ulong left, ulong right, out ulong low)
    {
        unchecked
        {
            const ulong mask = uint.MaxValue;
            ulong loLo = (left & mask) * (right & mask);
            ulong loHi = (left & mask) * (right >> 32);
            ulong hiLo = (left >> 32) * (right & mask);
            ulong hiHi = (left >> 32) * (right >> 32);
            ulong cross = (loLo >> 32) + (loHi & mask) + (hiLo & mask);
            low = (cross << 32) | (loLo & mask);
            return hiHi + (loHi >> 32) + (hiLo >> 32) + (cross >> 32);
        }
    }

    public static nint SignedNative(nint left, nint right, out nint low)
    {
        unchecked
        {
            if (IntPtr.Size == 8)
            {
                long high = (long)High((ulong)(long)left, (ulong)(long)right, out ulong lowBits);
                low = (nint)(long)lowBits;
                return (nint)(high - (left < 0 ? (long)right : 0) - (right < 0 ? (long)left : 0));
            }
            long product = (long)(int)left * (int)right;
            low = (nint)(int)product;
            return (nint)(int)(product >> 32);
        }
    }

    public static nuint UnsignedNative(nuint left, nuint right, out nuint low)
    {
        unchecked
        {
            if (IntPtr.Size == 8)
            {
                var high = High(left, right, out ulong lowBits);
                low = (nuint)lowBits;
                return (nuint)high;
            }
            ulong product = (ulong)(uint)left * (uint)right;
            low = (nuint)(uint)product;
            return (nuint)(uint)(product >> 32);
        }
    }
}
