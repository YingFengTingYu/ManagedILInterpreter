using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TargetCompatibility;

public static class Probes
{
    public static bool CompressionDetails(int strategy)
    {
        var options = new ZLibCompressionOptions { CompressionLevel = 4, CompressionStrategy = (ZLibCompressionStrategy)strategy };
        byte[] payload = [12, 2, 2, 2, 252, 16, 16, 16, 16, 3];
        for (int mode = 0; mode < 3; mode++)
        {
            using var output = new MemoryStream();
            using (Stream writer = mode == 0 ? new ZLibStream(output, options, true) :
                         mode == 1 ? new GZipStream(output, options, true) : new DeflateStream(output, options, true))
            {
                writer.Write(payload, 0, 4);
                writer.Flush();
                writer.Write(payload, 4, payload.Length - 4);
            }
            output.Position = 0;
            using Stream reader = mode == 0 ? new ZLibStream(output, CompressionMode.Decompress, true) :
                            mode == 1 ? new GZipStream(output, CompressionMode.Decompress, true) : new DeflateStream(output, CompressionMode.Decompress, true);
            foreach (byte expected in payload)
                if (reader.ReadByte() != expected) return false;
            if (reader.ReadByte() != -1) return false;
        }
        return options.CompressionLevel == 4 && (int)options.CompressionStrategy == strategy;
    }

    public static bool CollectionDetails(int expected)
    {
        var queue = new Queue<int>();
        var stack = new Stack<int>(1);
        var list = new List<int>();
        queue.Enqueue(expected);
        stack.Push(expected);
        if (queue.EnsureCapacity(1) != 4 || stack.EnsureCapacity(2) != 2)
            return false;
        list.Add(expected);
        list.Insert(0, expected + 1);
        if (list.Count != 2 || list[0] != expected + 1 || list[1] != expected) return false;
        if (queue.Dequeue() != expected || stack.Pop() != expected) return false;
        var sets = new HashSet<string>(10, StringComparer.OrdinalIgnoreCase) { "First" };
        return sets.TryGetValue("first", out string found) && found == "First";
    }

    public static bool ReplaceDetails(int ignored) =>
        "A sOFT\u00ADword a café café".Replace("softword", "_", StringComparison.InvariantCultureIgnoreCase) == "A _ a café café" &&
        "Hello cafe\u0301!".Replace("CAFÉ", "world", StringComparison.InvariantCultureIgnoreCase) == "Hello world!";

    public static bool ExceptionDetails(int expected)
    {
        var cause = new InvalidOperationException("inner");
        try { throw new UnreachableException("probe", cause); }
        catch (UnreachableException e)
        {
            if (e.GetType().Name != "UnreachableException" || e.Message != "probe" || e.InnerException != cause) return false;
        }
        try { throw new RuntimeWrappedException(expected); }
        catch (RuntimeWrappedException e)
        {
            return (int)e.WrappedException == expected && e.HResult == unchecked((int)0x8013153E);
        }
    }

    public static bool CancellationDetails(int ignored)
    {
        using var source = new CancellationTokenSource();
        var promise = new TaskCompletionSource<int>();
        var token = source.Token;
        promise.SetCanceled(token);
        try { _ = promise.Task.GetAwaiter().GetResult(); return false; }
        catch (TaskCanceledException e) { return e.CancellationToken.Equals(token) && e.Task == promise.Task; }
    }
}
