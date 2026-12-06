using System.Globalization;
using System.Text;
using System.Text.Json;
using ManagedILInterpreter;

internal sealed record ReplayInput(IlPackage Package, long[] Trace);

internal sealed record ReplayWorkload(string TypeName, ReplayInput A, ReplayInput B)
{
    // workload.json names the entry DLL, its public type, and the package-relative files.
    // A/ and B/ each contain those files and a trace.txt: Int64 Reset(), then one Int64 per Tick().
    internal static async Task<ReplayWorkload> ReadAsync(Func<string, Task<byte[]>> read)
    {
        using var manifest = JsonDocument.Parse(await read("workload.json"));
        var root = manifest.RootElement;
        var entry = root.GetProperty("entry").GetString()!;
        var type = root.GetProperty("type").GetString()!;
        var paths = root.GetProperty("files").EnumerateArray().Select(item => item.GetString()!).ToArray();

        async Task<ReplayInput> ReadVariant(string variant)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                if (path.Contains('\\') || path.Contains(':') || path.Contains('?') || path.Contains('#') ||
                    path.Contains('%') || path.Split('/').Any(part => part is "" or "." or ".."))
                    throw new InvalidDataException($"Invalid package-relative path '{path}'.");
                files.Add(path, await read($"{variant}/{path}"));
            }
            var raw = Encoding.UTF8.GetString(await read($"{variant}/trace.txt"));
            var trace = raw.Trim().Split('\n').Select(line => long.Parse(line, CultureInfo.InvariantCulture)).ToArray();
            if (trace.Length < 2) throw new InvalidDataException($"Variant {variant} needs a reset and at least one tick.");
            return new(new IlPackage(entry, files), trace);
        }

        var a = await ReadVariant("A");
        var b = await ReadVariant("B");
        if (a.Trace.SequenceEqual(b.Trace)) throw new InvalidDataException("Provide observably distinct replay variants.");
        return new(type, a, b);
    }

    internal IlSession LoadFirst() => IlSession.Load(A.Package, new IlLimits(1_000_000, TimeSpan.FromSeconds(10)));

    internal long Invoke(IlSession session, string method) =>
        (long)session.InvokeStatic(TypeName, method, typeof(long), Type.EmptyTypes)!;

    internal static void Check(long value, long expected, string method, int frame)
    {
        if (value != expected)
            throw new InvalidDataException($"{method} at frame {frame}: expected {expected}, received {value}.");
    }

    internal void CheckTrace(IlSession session, ReplayInput input)
    {
        Check(Invoke(session, "Reset"), input.Trace[0], "Reset", 0);
        for (int i = 1; i < input.Trace.Length; i++)
            Check(Invoke(session, "Tick"), input.Trace[i], "Tick", i);
    }

    internal void Replace(IlSession session, ReplayInput input) =>
        session.Replace(input.Package, TypeName, "Reset", typeof(long), [], [],
            result => Equals(result, input.Trace[0]));
}
