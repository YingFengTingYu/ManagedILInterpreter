using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using ManagedILInterpreter;

if (args.Length != 1)
    throw new ArgumentException("Pass the exact library built for netstandard2.0.");
var runtime = typeof(PortableHalf).Assembly;
string actualTarget = runtime.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
if (actualTarget != ".NETStandard,Version=v2.0")
    throw new InvalidOperationException("Unexpected loaded target: " + actualTarget);
byte[] actual = SHA256.HashData(File.ReadAllBytes(runtime.Location));
byte[] expected = SHA256.HashData(File.ReadAllBytes(args[0]));
if (!actual.AsSpan().SequenceEqual(expected))
    throw new InvalidOperationException("Loaded file differs from the tested netstandard2.0 output.");
if (Environment.Version.Major != 8)
    throw new InvalidOperationException("This smoke test must actually run on .NET 8.");
if (Marshal.SizeOf<PortableHalf>() != 2 || Marshal.SizeOf<PortableInt128>() != 16 ||
    Marshal.SizeOf<PortableUInt128>() != 16)
    throw new InvalidOperationException("Unexpected compatibility layout.");
if (((PortableHalf)1.00048828125).Bits != 0x3c00 ||
    ((PortableHalf)Math.BitIncrement(1.00048828125)).Bits != 0x3c01)
    throw new InvalidOperationException("Half tie-to-even or direct double cast failed.");
var x = new PortableInt128(0, ulong.MaxValue);
if ((x + PortableInt128.One).High != 1 || (x + PortableInt128.One).Low != 0 ||
    (PortableInt128.MinValue >> 64).Low != 0x8000000000000000UL)
    throw new InvalidOperationException("Int128 carry or shift failed.");
var y = new PortableUInt128(1, 17);
if (PortableBitConverter.ToUInt128(PortableBitConverter.GetBytes(y), 0) != y ||
    PortableBitConverter.ToHalf(PortableBitConverter.GetBytes(PortableHalf.NegativeZero), 0).Bits != 0x8000)
    throw new InvalidOperationException("Wide byte round-trip failed.");
if (!PortablePrimitiveInteger.TryGet("System.SByte", out var integer) ||
    !integer.ParseText("11111111", (System.Globalization.NumberStyles)1027, null, false, out var parsed) ||
    !Equals(parsed, (sbyte)-1) ||
    !Equals(integer.Create("System.UInt64", "CreateSaturating", ulong.MaxValue), (sbyte)127) ||
    !Equals(integer.Invoke("IShiftOperators`3", "op_UnsignedRightShift", [(sbyte)-128, 9]), (sbyte)64))
    throw new InvalidOperationException("Portable primitive generic contracts failed.");
var vb = new PortableVisualBasicError();
var independent = new PortableVisualBasicError();
try { vb.Raise(11, "Guest", "message", "help", 7); }
catch (DivideByZeroException error)
{
    vb.Capture(error, 29);
    if (vb.Erl != 29 || vb.Description != "message" || vb.HelpFile != "help" || vb.HelpContext != 7 ||
        independent.Number != 0 || PortableVisualBasicError.ErrorToString(1) != null)
        throw new InvalidOperationException("Portable Visual Basic state is not isolated or did not preserve the error.");
}
var big = PortableBigInteger.UnsignedShift(BigInteger.MinusOne, 3);
if (big != 536870911 || PortableBigInteger.GenericByteCount(big) != 4 ||
    !PortableBigInteger.Parse("10000001", (NumberStyles)1027, CultureInfo.InvariantCulture, false, out var bigParsed) ||
    bigParsed != -127)
    throw new InvalidOperationException("Portable BigInteger operations failed.");
var strings = PortableStringOverloads.Split_Instance(" :: aa ::: bb :: ", "::", 2, (StringSplitOptions)3);
if (strings.Length != 2 || strings[0] != "aa" || strings[1] != ": bb ::" ||
    PortableDateTimeOverloads.Construct(2026, 12, 9, 3, 20, 0, 1, 2).Ticks % 10000 != 20)
    throw new InvalidOperationException("Portable text/date overloads failed.");
if (PortableDecimalNumber.Round(-3.001m, 2, (MidpointRounding)3) != -3.01m ||
    !PortableWideParsing.Parse("80000000000000000000000000000000", NumberStyles.HexNumber, CultureInfo.InvariantCulture, true, false, out var wide) ||
    wide is not PortableInt128 i128 || i128.Value != PortableWideWord.MinSigned ||
    !PortableFloatParsing.Parse("System.Half", "1.0004882812500000000001", NumberStyles.Float, CultureInfo.InvariantCulture, false, out ulong halfBits) ||
    halfBits != 0x3c01)
    throw new InvalidOperationException("Portable numeric conversion or parsing failed.");
Console.WriteLine($"PASS {RuntimeInformation.FrameworkDescription} loaded exact {actualTarget} component SHA-256 {Convert.ToHexString(actual)}");
