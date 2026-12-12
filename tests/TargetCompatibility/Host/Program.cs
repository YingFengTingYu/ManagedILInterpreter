using ManagedILInterpreter;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;

int packagedIndex = Array.IndexOf(args, "--expect-portable");
bool portableExpected = packagedIndex >= 0;
if (!portableExpected) packagedIndex = Array.IndexOf(args, "--expect-modern");
if (packagedIndex >= 0)
{
    if (packagedIndex + 1 >= args.Length) throw new ArgumentException("Pass the unpacked package assembly path.");
    var loaded = typeof(IlPackage).Assembly;
    var tfm = loaded.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
    if (tfm != (portableExpected ? ".NETStandard,Version=v2.0" : ".NETCoreApp,Version=v10.0"))
        throw new InvalidOperationException($"Host loaded the wrong target framework: {tfm}.");
    var loadedBytes = SHA256.HashData(File.ReadAllBytes(loaded.Location));
    if (!loadedBytes.AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(args[packagedIndex + 1]))))
        throw new InvalidOperationException("Loaded implementation differs from the package asset.");
    Console.WriteLine($"Verified package assembly: {tfm}; SHA-256 {Convert.ToHexString(loadedBytes)}; MVID {loaded.ManifestModule.ModuleVersionId}");
    args = args.Take(packagedIndex).Concat(args.Skip(packagedIndex + 2)).ToArray();
}

bool detailsOnly = args.Contains("--details-only");
bool storageOnly = args.Contains("--storage-only");
bool wideOnly = args.Contains("--wide-only");
bool wideParseOnly = args.Contains("--wide-parse-only");
args = args.Where(x => x is not ("--storage-only" or "--wide-only" or "--wide-parse-only" or "--details-only")).ToArray();
if (args.Length == 0)
    throw new ArgumentException("Pass one or more guest DLL paths.");

(string Method, int Argument, object Expected)[] probes =
[
    ("Arithmetic", 8, 26),
    ("Clamp", 20, 10),
    ("WideNumber", 3, 3),
    ("WideAwait", -113, 3739),
    ("WideAwait", 87, 2612),
    ("GenericWideCarry", 1, 1),
    ("GenericWideWrap", 0, true),
    ("GenericWideChecked", 1, true),
    ("GenericWideChecked", -1, true),
    ("GenericWideCheckedNoOverflow", 7, 4),
    ("WideInterfaceBytes", 2, true),
    ("WideInterfaceBitMath", 2, true),
    ("WideGeneratedByteMethods", 3, true),
    ("PortableNativeAndGuard", 3, true),
    ("PortablePrimitiveBits", 1, 1050),
    ("HalfNumber", 17, 19),
    ("RuneValue", 128578, 128578),
    ("RuneText", 128578, "🙂"),
    ("RuneText", 0xD800, "invalid"),
    ("BitCount", -1, 32),
    ("FloatToIntegerSlots", 0, IntPtr.Size == 8 ? 281_474_976_677_886L : 281_474_976_645_119L),
    ("FloatToIntegerSlots", 1, 0L),
    ("FloatToIntegerSlots", 2, 281_474_976_645_119L),
    ("CheckedFloatToSigned", 0, -128),
    ("CheckedFloatToSigned", 1, 101),
    ("WidenUnsigned", -1, 4_294_967_295L),
    ("IntegerOpcodeMix", 2, 4_611_686_016_279_904_272L),
    ("UnsignedOpcodeOverflow", 1, true),
    ("AdapterDuration", 1, true),
    ("AdapterGuid", 0, true),
    ("AdapterMath", 3, true),
    ("StorageHalf", 31, true),
    ("StorageInt128", 209, true),
    ("StorageUInt128", 43, true),
    ("FrameworkMetadata", 0, "System.Int128"),
    ("ExceptionType", 0, "System.DivideByZeroException"),
    ("VbCapture", 17, "17:capture:0"),
    ("VbCreate", 11, "System.DivideByZeroException"),
    ("VbOwnedState", 19, true),
    ("PortableIntegerContracts", 3, true),
    ("PortableIntegerParse", 3, true),
    ("PortableBigIntegerContracts", 3, true),
    ("PortableScalarOverloadsProbe", 819, true),
    ("PortableDecimalContracts", 35, true),
    ("PortableWideParseCreate", 3, true),
    ("PortableFloatingParse", 1, true),
    ("PortableNumberFormattingProbe", 0, true),
    ("BinaryStreamRoundTrip", 305419896, 305419896),
    ("PriorityQueueOrder", 4, 564),
    ("JsonRoundTrip", 0, "{\"value\":42}")
];

if (detailsOnly)
{
    probes =
    [
        ("CompressionDetails", 0, true), ("CompressionDetails", 1, true), ("CompressionDetails", 2, true),
        ("CompressionDetails", 3, true), ("CompressionDetails", 4, true), ("CollectionDetails", 531, true),
        ("ReplaceDetails", 0, true), ("ExceptionDetails", 109, true), ("CancellationDetails", 0, true)
    ];
}

Console.WriteLine($"Host runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
int failures = 0;
foreach (var path in args)
{
    var filename = Path.GetFileName(path);
    using var session = IlSession.Load(filename, new Dictionary<string, byte[]> { [filename] = File.ReadAllBytes(path) });
    foreach (var (method, input, expected) in probes.Where(p =>
        (!wideParseOnly || p.Method == "PortableWideParseCreate") &&
        (!storageOnly || p.Method.StartsWith("Storage", StringComparison.Ordinal)) &&
        (!wideOnly || p.Method.StartsWith("Storage", StringComparison.Ordinal) ||
            p.Method.StartsWith("Wide", StringComparison.Ordinal) || p.Method.StartsWith("Adapter", StringComparison.Ordinal) ||
            p.Method.StartsWith("GenericWide", StringComparison.Ordinal) || p.Method.StartsWith("Portable", StringComparison.Ordinal))))
    {
        try
        {
            object actual;
            if (method == "WideAwait")
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                actual = await session.InvokeStaticAsync("TargetCompatibility.Probes", method, expected.GetType(),
                    [typeof(int)], [input], timeout.Token);
            }
            else
                actual = session.InvokeStatic("TargetCompatibility.Probes", method, expected.GetType(), [typeof(int)], input);
            if (!Equals(actual, expected))
                throw new InvalidOperationException($"expected {expected}; got {actual ?? "<null>"}");
            Console.WriteLine($"PASS {path}: {method}");
        }
        catch (Exception e)
        {
            failures++;
            Console.Error.WriteLine($"FAIL {path}: {method}: {e.GetType().Name}: {e.Message}");
        }
    }
}

return failures == 0 ? 0 : 1;
