// Managed adaptation of expf.c and exp2f_data.c in musl v1.2.5.
// Copyright (c) 2017-2018, Arm Limited. SPDX-License-Identifier: MIT.
// The license is reproduced in licenses/ArmExpf/ARM-EXPF-MIT.txt.
namespace ManagedILInterpreter;

internal static class PortableSingleExp
{
    private static readonly ulong[] Table =
    [
        0x3ff0000000000000UL, 0x3fefd9b0d3158574UL, 0x3fefb5586cf9890fUL, 0x3fef9301d0125b51UL,
        0x3fef72b83c7d517bUL, 0x3fef54873168b9aaUL, 0x3fef387a6e756238UL, 0x3fef1e9df51fdee1UL,
        0x3fef06fe0a31b715UL, 0x3feef1a7373aa9cbUL, 0x3feedea64c123422UL, 0x3feece086061892dUL,
        0x3feebfdad5362a27UL, 0x3feeb42b569d4f82UL, 0x3feeab07dd485429UL, 0x3feea47eb03a5585UL,
        0x3feea09e667f3bcdUL, 0x3fee9f75e8ec5f74UL, 0x3feea11473eb0187UL, 0x3feea589994cce13UL,
        0x3feeace5422aa0dbUL, 0x3feeb737b0cdc5e5UL, 0x3feec49182a3f090UL, 0x3feed503b23e255dUL,
        0x3feee89f995ad3adUL, 0x3feeff76f2fb5e47UL, 0x3fef199bdd85529cUL, 0x3fef3720dcef9069UL,
        0x3fef5818dcfba487UL, 0x3fef7c97337b9b5fUL, 0x3fefa4afa2a490daUL, 0x3fefd0765b6e4540UL
    ];
    private static readonly double InvLn2TimesN = PortableBitConverter.UInt64BitsToDouble(0x40471547652b82feUL);
    private static readonly double C0 = PortableBitConverter.UInt64BitsToDouble(0x3ebc6af84b912394UL);
    private static readonly double C1 = PortableBitConverter.UInt64BitsToDouble(0x3f2ebfce50fac4f3UL);
    private static readonly double C2 = PortableBitConverter.UInt64BitsToDouble(0x3f962e42ff0c52d6UL);
    private static readonly float OverflowPoint = PortableBitConverter.UInt32BitsToSingle(0x42b17217U);
    private static readonly float UnderflowPoint = PortableBitConverter.UInt32BitsToSingle(0xc2cff1b4U);

    public static float Exp(float x)
    {
        if (float.IsNegativeInfinity(x)) return 0f;
        if (float.IsPositiveInfinity(x) || float.IsNaN(x)) return x + x;
        if (x > OverflowPoint) return float.PositiveInfinity;
        if (x < UnderflowPoint) return 0f;

        // Reduce to exp(x) = 2^(k/32) * 2^(r/32), -0.5 <= r <= 0.5.
        double scaled = InvLn2TimesN * x;
        double rounded = Math.Round(scaled, MidpointRounding.ToEven);
        int k = (int)rounded;
        double r = scaled - rounded;
        ulong word = unchecked(Table[k & 31] + ((ulong)(long)k << 47));
        double power = PortableBitConverter.UInt64BitsToDouble(word);
        double poly = (C0 * r + C1) * (r * r) + (C2 * r + 1);
        return (float)(poly * power);
    }
}
