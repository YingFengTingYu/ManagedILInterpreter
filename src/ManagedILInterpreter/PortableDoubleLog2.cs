// Managed adaptation of log2 and its coefficient tables in musl v1.2.5.
// Copyright (c) 2018, Arm Limited. SPDX-License-Identifier: MIT.
// The license is reproduced in licenses/ArmExpf/ARM-EXPF-MIT.txt.
namespace ManagedILInterpreter;

internal static class PortableDoubleLog2
{
    private static readonly double[] Series =
    [
        B(0xbfe71547652b8339UL), B(0x3fdec709dc3a04beUL), B(0xbfd7154764702ffbUL), B(0x3fd2776c50034c48UL),
        B(0xbfcec7b328ea92bcUL), B(0x3fca6225e117f92eUL)
    ];
    private static readonly double[] NearOne =
    [
        B(0xbfe71547652b82feUL), B(0x3fdec709dc3a03f7UL), B(0xbfd71547652b7c3fUL), B(0x3fd2776c50f05be4UL),
        B(0xbfcec709dd768fe5UL), B(0x3fca61761ec4e736UL), B(0xbfc7153fbc64a79bUL), B(0x3fc484d154f01b4aUL),
        B(0xbfc289e4a72c383cUL), B(0x3fc0b32f285aee66UL)
    ];
    private static readonly double[] Centers =
    [
        B(0x3ff724286bb1acf8UL), B(0xbfe1095feecdb000UL), B(0x3ff6e1f766d2cca1UL), B(0xbfe08494bd76d000UL),
        B(0x3ff6a13d0e30d48aUL), B(0xbfe00143aee8f800UL), B(0x3ff661ec32d06c85UL), B(0xbfdefec5360b4000UL),
        B(0x3ff623fa951198f8UL), B(0xbfddfdd91ab7e000UL), B(0x3ff5e75ba4cf026cUL), B(0xbfdcffae0cc79000UL),
        B(0x3ff5ac055a214fb8UL), B(0xbfdc043811fda000UL), B(0x3ff571ed0f166e1eUL), B(0xbfdb0b67323ae000UL),
        B(0x3ff53909590bf835UL), B(0xbfda152f5a2db000UL), B(0x3ff5014fed61adddUL), B(0xbfd9217f5af86000UL),
        B(0x3ff4cab88e487bd0UL), B(0xbfd8304db0719000UL), B(0x3ff49539b4334feeUL), B(0xbfd74189f9a9e000UL),
        B(0x3ff460cbdfafd569UL), B(0xbfd6552bb5199000UL), B(0x3ff42d664ee4b953UL), B(0xbfd56b23a29b1000UL),
        B(0x3ff3fb01111dd8a6UL), B(0xbfd483650f5fa000UL), B(0x3ff3c995b70c5836UL), B(0xbfd39de937f6a000UL),
        B(0x3ff3991c4ab6fd4aUL), B(0xbfd2baa1538d6000UL), B(0x3ff3698e0ce099b5UL), B(0xbfd1d98340ca4000UL),
        B(0x3ff33ae48213e7b2UL), B(0xbfd0fa853a40e000UL), B(0x3ff30d191985bdb1UL), B(0xbfd01d9c32e73000UL),
        B(0x3ff2e025cab271d7UL), B(0xbfce857da2fa6000UL), B(0x3ff2b404cf13cd82UL), B(0xbfccd3c8633d8000UL),
        B(0x3ff288b02c7ccb50UL), B(0xbfcb26034c14a000UL), B(0x3ff25e2263944de5UL), B(0xbfc97c1c2f4fe000UL),
        B(0x3ff234563d8615b1UL), B(0xbfc7d6023f800000UL), B(0x3ff20b46e33eaf38UL), B(0xbfc633a71a05e000UL),
        B(0x3ff1e2eefdcda3ddUL), B(0xbfc494f5e9570000UL), B(0x3ff1bb4a580b3930UL), B(0xbfc2f9e424e0a000UL),
        B(0x3ff19453847f2200UL), B(0xbfc162595afdc000UL), B(0x3ff16e06c0d5d73cUL), B(0xbfbf9c9a75bd8000UL),
        B(0x3ff1485f47b7e4c2UL), B(0xbfbc7b575bf9c000UL), B(0x3ff12358ad0085d1UL), B(0xbfb960c60ff48000UL),
        B(0x3ff0fef00f532227UL), B(0xbfb64ce247b60000UL), B(0x3ff0db2077d03a8fUL), B(0xbfb33f78b2014000UL),
        B(0x3ff0b7e6d65980d9UL), B(0xbfb0387d1a42c000UL), B(0x3ff0953efe7b408dUL), B(0xbfaa6f9208b50000UL),
        B(0x3ff07325cac53b83UL), B(0xbfa47a954f770000UL), B(0x3ff05197e40d1b5cUL), B(0xbf9d23a8c50c0000UL),
        B(0x3ff03091c1208ea2UL), B(0xbf916a2629780000UL), B(0x3ff0101025b37e21UL), B(0xbf7720f8d8e80000UL),
        B(0x3fefc07ef9caa76bUL), B(0x3f86fe53b1500000UL), B(0x3fef4465d3f6f184UL), B(0x3fa11ccce10f8000UL),
        B(0x3feecc079f84107fUL), B(0x3fac4dfc8c8b8000UL), B(0x3fee573a99975ae8UL), B(0x3fb3aa321e574000UL),
        B(0x3fede5d6f0bd3de6UL), B(0x3fb918a0d08b8000UL), B(0x3fed77b681ff38b3UL), B(0x3fbe72e9da044000UL),
        B(0x3fed0cb5724de943UL), B(0x3fc1dcd2507f6000UL), B(0x3feca4b2dc0e7563UL), B(0x3fc476ab03dea000UL),
        B(0x3fec3f8ee8d6cb51UL), B(0x3fc7074377e22000UL), B(0x3febdd2b4f020c4cUL), B(0x3fc98ede8ba94000UL),
        B(0x3feb7d6c006015caUL), B(0x3fcc0db86ad2e000UL), B(0x3feb20366e2e338fUL), B(0x3fce840aafcee000UL),
        B(0x3feac57026295039UL), B(0x3fd0790ab4678000UL), B(0x3fea6d01bc2731ddUL), B(0x3fd1ac056801c000UL),
        B(0x3fea16d3bc3ff18bUL), B(0x3fd2db11d4fee000UL), B(0x3fe9c2d14967feadUL), B(0x3fd406464ec58000UL),
        B(0x3fe970e4f47c9902UL), B(0x3fd52dbe093af000UL), B(0x3fe920fb3982bcf2UL), B(0x3fd651902050d000UL),
        B(0x3fe8d30187f759f1UL), B(0x3fd771d2cdeaf000UL), B(0x3fe886e5ebb9f66dUL), B(0x3fd88e9c857d9000UL),
        B(0x3fe83c97b658b994UL), B(0x3fd9a80155e16000UL), B(0x3fe7f405ffc61022UL), B(0x3fdabe186ed3d000UL),
        B(0x3fe7ad22181415caUL), B(0x3fdbd0f2aea0e000UL), B(0x3fe767dcf99eff8cUL), B(0x3fdce0a43dbf4000UL)
    ];
    private static readonly double[] SplitCenters =
    [
        B(0x3fe6200012b90a8eUL), B(0x3c8904ab0644b605UL), B(0x3fe66000045734a6UL), B(0x3c61ff9bea62f7a9UL),
        B(0x3fe69fffc325f2c5UL), B(0x3c827ecfcb3c90baUL), B(0x3fe6e00038b95a04UL), B(0x3c88ff8856739326UL),
        B(0x3fe71fffe09994e3UL), B(0x3c8afd40275f82b1UL), B(0x3fe7600015590e10UL), B(0xbc72fd75b4238341UL),
        B(0x3fe7a00012655bd5UL), B(0x3c7808e67c242b76UL), B(0x3fe7e0003259e9a6UL), B(0xbc6208e426f622b7UL),
        B(0x3fe81fffedb4b2d2UL), B(0xbc8402461ea5c92fUL), B(0x3fe860002dfafcc3UL), B(0x3c6df7f4a2f29a1fUL),
        B(0x3fe89ffff78c6b50UL), B(0xbc8e0453094995fdUL), B(0x3fe8e00039671566UL), B(0xbc8a04f3bec77b45UL),
        B(0x3fe91fffe2bf1745UL), B(0xbc77fa34400e203cUL), B(0x3fe95fffcc5c9fd1UL), B(0xbc76ff8005a0695dUL),
        B(0x3fe9a0003bba4767UL), B(0x3c70f8c4c4ec7e03UL), B(0x3fe9dfffe7b92da5UL), B(0x3c8e7fd9478c4602UL),
        B(0x3fea1fffd72efdafUL), B(0xbc6a0c554dcdae7eUL), B(0x3fea5fffde04ff95UL), B(0x3c867da98ce9b26bUL),
        B(0x3fea9fffca5e8d2bUL), B(0xbc8284c9b54c13deUL), B(0x3feadfffddad03eaUL), B(0x3c5812c8ea602e3cUL),
        B(0x3feb1ffff10d3d4dUL), B(0xbc8efaddad27789cUL), B(0x3feb5fffce21165aUL), B(0x3c53cb1719c61237UL),
        B(0x3feb9fffd950e674UL), B(0x3c73f7d94194ce00UL), B(0x3febe000139ca8afUL), B(0x3c750ac4215d9bc0UL),
        B(0x3fec20005b46df99UL), B(0x3c6beea653e9c1c9UL), B(0x3fec600040b9f7aeUL), B(0xbc7c079f274a70d6UL),
        B(0x3feca0006255fd8aUL), B(0xbc7a0b4076e84c1fUL), B(0x3fecdfffd94c095dUL), B(0x3c88f933f99ab5d7UL),
        B(0x3fed1ffff975d6cfUL), B(0xbc582c08665fe1beUL), B(0x3fed5fffa2561c93UL), B(0xbc7b04289bd295f3UL),
        B(0x3fed9fff9d228b0cUL), B(0x3c870251340fa236UL), B(0x3fede00065bc7e16UL), B(0xbc75011e16a4d80cUL),
        B(0x3fee200002f64791UL), B(0x3c89802f09ef62e0UL), B(0x3fee600057d7a6d8UL), B(0xbc7e0b75580cf7faUL),
        B(0x3feea00027edc00cUL), B(0xbc8c848309459811UL), B(0x3feee0006cf5cb7cUL), B(0xbc8f8027951576f4UL),
        B(0x3fef2000782b7dccUL), B(0xbc8f81d97274538fUL), B(0x3fef6000260c450aUL), B(0xbc4071002727ffdcUL),
        B(0x3fef9fffe88cd533UL), B(0xbc581bdce1fda8b0UL), B(0x3fefdfffd50f8689UL), B(0x3c87f91acb918e6eUL),
        B(0x3ff0200004292367UL), B(0x3c9b7ff365324681UL), B(0x3ff05fffe3e3d668UL), B(0x3c86fa08ddae957bUL),
        B(0x3ff0a0000a85a757UL), B(0xbc57e2de80d3fb91UL), B(0x3ff0e0001a5f3fccUL), B(0xbc91823305c5f014UL),
        B(0x3ff11ffff8afbaf5UL), B(0xbc8bfabb6680bac2UL), B(0x3ff15fffe54d91adUL), B(0xbc9d7f121737e7efUL),
        B(0x3ff1a00011ac36e1UL), B(0x3c9c000a0516f5ffUL), B(0x3ff1e00019c84248UL), B(0xbc9082fbe4da5da0UL),
        B(0x3ff220000ffe5e6eUL), B(0xbc88fdd04c9cfb43UL), B(0x3ff26000269fd891UL), B(0x3c8cfe2a7994d182UL),
        B(0x3ff2a00029a6e6daUL), B(0xbc700273715e8bc5UL), B(0x3ff2dfffe0293e39UL), B(0x3c9b7c39dab2a6f9UL),
        B(0x3ff31ffff7dcf082UL), B(0x3c7df1336edc5254UL), B(0x3ff35ffff05a8b60UL), B(0xbc9e03564ccd31ebUL),
        B(0x3ff3a0002e0eaeccUL), B(0x3c75f0e74bd3a477UL), B(0x3ff3e000043bb236UL), B(0x3c9c7dcb149d8833UL),
        B(0x3ff4200002d187ffUL), B(0x3c7e08afcf2d3d28UL), B(0x3ff460000d387cb1UL), B(0x3c820837856599a6UL),
        B(0x3ff4a00004569f89UL), B(0xbc89fa5c904fbcd2UL), B(0x3ff4e000043543f3UL), B(0xbc781125ed175329UL),
        B(0x3ff51fffcc027f0fUL), B(0x3c9883d8847754dcUL), B(0x3ff55ffffd87b36fUL), B(0xbc8709e731d02807UL),
        B(0x3ff59ffff21df7baUL), B(0x3c87f79f68727b02UL), B(0x3ff5dfffebfc3481UL), B(0xbc9180902e30e93eUL)
    ];

    private static readonly double InverseHigh = B(0x3ff7154765200000UL);
    private static readonly double InverseLow = B(0x3de705fc2eefa200UL);

    private static double B(ulong bits) => PortableBitConverter.UInt64BitsToDouble(bits);
    private static ulong Bits(double value) => PortableBitConverter.DoubleToUInt64Bits(value);

    public static double Evaluate(double x, bool fusedReduction = true)
    {
        if (x == 1d) return 0d;
        if (x == 0d) return double.NegativeInfinity;
        if (double.IsNaN(x)) return x + x;
        if (x < 0d) return double.NaN;
        if (double.IsPositiveInfinity(x)) return x;
        double r, hi, lo;
        if (x >= 1d - 0.04239749908447265625 && x < 1d + 0.04427433013916015625)
        {
            r = x - 1.0;
            (hi, lo) = DivideByLn2(r, fusedReduction);
            double squared = r * r;
            double fourth = squared * squared;
            var b = NearOne;
            double p = squared * (b[0] + r * b[1]);
            double y = hi + p;
            lo += hi - y + p;
            lo += fourth * (b[2] + r * b[3] + squared * (b[4] + r * b[5]) +
                fourth * (b[6] + r * b[7] + squared * (b[8] + r * b[9])));
            return y + lo;
        }

        ulong bits = Bits(x);
        if (bits < 0x0010000000000000UL)
            bits = unchecked(Bits(x * 4503599627370496d) - (52UL << 52));

        ulong tmp = unchecked(bits - 0x3fe6000000000000UL);
        int i = (int)((tmp >> 46) & 63) * 2;
        long k = unchecked((long)tmp) >> 52;
        double z = B(unchecked(bits - (tmp & 0xfff0000000000000UL)));
        double inv = Centers[i];
        if (fusedReduction)
        {
            double product = z * inv;
            r = (product - 1d) + ProductTail(z, inv, product);
        }
        else
        {
            r = (z - SplitCenters[i] - SplitCenters[i + 1]) * inv;
        }
        var (t1, t2) = DivideByLn2(r, fusedReduction);
        double t3 = k + Centers[i + 1];
        hi = t3 + t1;
        lo = t3 - hi + t1 + t2;
        double r2 = r * r;
        double r4 = r2 * r2;
        var a = Series;
        double polynomial = a[0] + r * a[1] + r2 * (a[2] + r * a[3]) + r4 * (a[4] + r * a[5]);
        return lo + r2 * polynomial + hi;
    }

    private static (double, double) DivideByLn2(double r, bool fusedReduction)
    {
        if (fusedReduction)
        {
            double hi = r * InverseHigh;
            return (hi, r * InverseLow + ProductTail(r, InverseHigh, hi));
        }

        double high = B(Bits(r) & 0xffffffff00000000UL);
        return (high * InverseHigh, (r - high) * InverseHigh + r * InverseLow);
    }

    // Dekker split for the small finite operands in the range reduction.
    // Recover the exact product error without requiring a host FMA API.
    private static double ProductTail(double a, double b, double product)
    {
        double ah = B(Bits(a) & 0xfffffffff8000000UL), al = a - ah;
        double bh = B(Bits(b) & 0xfffffffff8000000UL), bl = b - bh;
        double error = product - ah * bh;
        error -= al * bh;
        error -= ah * bl;
        return al * bl - error;
    }
}
