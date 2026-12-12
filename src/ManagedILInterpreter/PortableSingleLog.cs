// Managed adaptation of logf, log2f and their coefficient tables in musl v1.2.5.
// Copyright (c) 2017-2018, Arm Limited. SPDX-License-Identifier: MIT.
// The license is reproduced in licenses/ArmExpf/ARM-EXPF-MIT.txt.
namespace ManagedILInterpreter;

internal static class PortableSingleLog
{
    private static readonly double[] Inverse =
    [
        B(0x3ff661ec79f8f3beUL), B(0x3ff571ed4aaf883dUL), B(0x3ff49539f0f010b0UL), B(0x3ff3c995b0b80385UL),
        B(0x3ff30d190c8864a5UL), B(0x3ff25e227b0b8ea0UL), B(0x3ff1bb4a4a1a343fUL), B(0x3ff12358f08ae5baUL),
        B(0x3ff0953f419900a7UL), B(0x3ff0000000000000UL), B(0x3fee608cfd9a47acUL), B(0x3feca4b31f026aa0UL),
        B(0x3feb2036576afce6UL), B(0x3fe9c2d163a1aa2dUL), B(0x3fe886e6037841edUL), B(0x3fe767dcf5534862UL)
    ];
    private static readonly double[] Natural =
    [
        B(0xbfd57bf7808caadeUL), B(0xbfd2bef0a7c06ddbUL), B(0xbfd01eae7f513a67UL), B(0xbfcb31d8a68224e9UL),
        B(0xbfc6574f0ac07758UL), B(0xbfc1aa2bc79c8100UL), B(0xbfba4e76ce8c0e5eUL), B(0xbfb1973c5a611cccUL),
        B(0xbfa252f438e10c1eUL), B(0x0000000000000000UL), B(0x3faaa5aa5df25984UL), B(0x3fbc5e53aa362eb4UL),
        B(0x3fc526e57720db08UL), B(0x3fcbc2860d224770UL), B(0x3fd1058bc8a07ee1UL), B(0x3fd4043057b6ee09UL)
    ];
    private static readonly double[] Binary =
    [
        B(0xbfdefec65b963019UL), B(0xbfdb0b6832d4fca4UL), B(0xbfd7418b0a1fb77bUL), B(0xbfd39de91a6dcf7bUL),
        B(0xbfd01d9bf3f2b631UL), B(0xbfc97c1d1b3b7af0UL), B(0xbfc2f9e393af3c9fUL), B(0xbfb960cbbf788d5cUL),
        B(0xbfaa6f9db6475fceUL), B(0x0000000000000000UL), B(0x3fb338ca9f24f53dUL), B(0x3fc476a9543891baUL),
        B(0x3fce840b4ac4e4d2UL), B(0x3fd40645f0c6651cUL), B(0x3fd88e9c2c1b9ff8UL), B(0x3fdce0a44eb17bccUL)
    ];
    private static readonly double[] NaturalPoly =
    [
        B(0xbfd00ea348b88334UL), B(0x3fd5575b0be00b6aUL), B(0xbfdffffef20a4123UL)
    ];
    private static readonly double[] BinaryPoly =
    [
        B(0xbfd712b6f70a7e4dUL), B(0x3fdecabf496832e0UL), B(0xbfe715479ffae3deUL), B(0x3ff715475f35c8b8UL)
    ];

    private static double B(ulong bits) => PortableBitConverter.UInt64BitsToDouble(bits);

    public static float Log(float x) => Evaluate(x, log2: false);
    public static float Log2(float x) => Evaluate(x, log2: true);

    public static float Log(float x, float y)
    {
        if (float.IsNaN(x)) return x;
        if (float.IsNaN(y)) return y;
        if (y == 1f || x != 1f && (y == 0f || float.IsPositiveInfinity(y)))
            return float.NaN;
        return Log(x) / Log(y);
    }

    private static float Evaluate(float x, bool log2)
    {
        if (x == 0f) return float.NegativeInfinity;
        if (x == 1f) return 0f;
        if (float.IsNaN(x)) return x + x;
        if (x < 0f) return float.NaN;
        if (float.IsPositiveInfinity(x)) return x;

        uint bits = PortableBitConverter.SingleToUInt32Bits(x);
        if (bits < 0x00800000)
            bits = unchecked(PortableBitConverter.SingleToUInt32Bits(x * 8388608f) - (23U << 23));

        // Reduce exactly to x = 2^k * z, choosing a nearby table center for z.
        uint tmp = unchecked(bits - 0x3f330000U);
        int i = (int)((tmp >> 19) & 15U);
        int k = (int)tmp >> 23;
        float z = PortableBitConverter.UInt32BitsToSingle(unchecked(bits - (tmp & 0xff800000U)));
        double r = (double)z * Inverse[i] - 1.0;
        double r2 = r * r;
        if (log2)
        {
            var c = BinaryPoly;
            double y = c[1] * r + c[2];
            y = c[0] * r2 + y;
            double p = c[3] * r + (Binary[i] + k);
            return (float)(y * r2 + p);
        }
        else
        {
            var c = NaturalPoly;
            double y0 = Natural[i] + k * B(0x3fe62e42fefa39efUL);
            double y = c[1] * r + c[2];
            y = c[0] * r2 + y;
            return (float)(y * r2 + (y0 + r));
        }
    }
}
