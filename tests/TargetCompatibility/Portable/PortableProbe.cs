using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ManagedILInterpreter;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TargetCompatibility;

public static class PortableProbe
{
    public static (ulong High, ulong Low) AddWide(ulong leftHigh, ulong leftLow,
        ulong rightHigh, ulong rightLow, bool checkOverflow)
    {
        var sum = ManagedILInterpreter.PortableInt128.Add(new(leftHigh, leftLow),
            new(rightHigh, rightLow), checkOverflow);
        return (sum.High, sum.Low);
    }

    public static string VisualBasic(System.Type errObjectType)
    {
        var state = ManagedILInterpreter.VisualBasicErrorReflection.CreateState(errObjectType);
        var ex = new System.InvalidOperationException("probe");
        ManagedILInterpreter.VisualBasicErrorReflection.Capture(state, ex);
        if (!ReferenceEquals(errObjectType.GetMethod("GetException")!.Invoke(state, null), ex))
            throw new System.InvalidOperationException("CaptureException did not retain the exception.");
        ManagedILInterpreter.VisualBasicErrorReflection.Capture(state, ex, 17);
        if (!Equals(errObjectType.GetProperty("Erl")!.GetValue(state), 17))
            throw new System.InvalidOperationException("CaptureException did not retain the source line.");
        var message = ManagedILInterpreter.VisualBasicErrorReflection.ErrorMessage(errObjectType, "ID11", "ID11");
        var error = ManagedILInterpreter.VisualBasicErrorReflection.CreateError(state, 11, message);
        return error.GetType().FullName!;
    }

    public static string Stream()
    {
        using var shortStream = new MemoryStream(new byte[] { 30, 40 });
        byte[] output = { 99, 99, 99, 99 };
        int count = PortableHostIO.Read(shortStream, output.AsSpan(1, 3));
        if (count != 2 || output[0] != 99 || output[1] != 30 || output[2] != 40 || output[3] != 99)
            throw new InvalidOperationException("Short read overwrote bytes outside the returned count.");
        using var destination = new MemoryStream();
        PortableHostIO.Write(destination, output.AsSpan(1, 2));
        return string.Join(",", destination.ToArray());
    }

    public static async Task<bool> CancelWait()
    {
        var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        Task wait = PortableTaskWait.WaitAsync(source.Task, cancellation.Token);
        cancellation.Cancel();
        try { await wait; return false; }
        catch (OperationCanceledException error)
        {
            return error.CancellationToken == cancellation.Token && !source.Task.IsCompleted;
        }
    }

    public static string UnicodeScalar()
    {
        if (PortableRune.TryCreate('\uD83D', out _) ||
            !PortableRune.TryCreate('\uD83D', '\uDE42', out var scalar) ||
            scalar.Value != 0x1F642)
            throw new InvalidOperationException("Unexpected UTF-16 validation.");
        Span<char> chars = stackalloc char[2];
        if (scalar.EncodeToUtf16(chars) != 2 || chars[0] != '\uD83D' || chars[1] != '\uDE42')
            throw new InvalidOperationException("Unexpected UTF-16 encoding.");
        return scalar.ToString();
    }

    public static string Queue()
    {
        var queue = new ManagedILInterpreter.Portable.PriorityQueue<int, int>();
        queue.Enqueue(7, 2);
        queue.Enqueue(42, 1);
        queue.Enqueue(33, 2);
        if (queue.Peek() != 42 || !queue.Remove(33, out var element, out var priority) || element != 33 || priority != 2)
            throw new InvalidOperationException("Unexpected queue state.");
        return $"{queue.Dequeue()},{queue.Dequeue()}";
    }

    public static string Json()
    {
        using var document = JsonDocument.Parse("{\"Value\":\"42\"}");
        var value = document.RootElement.GetProperty("Value").Deserialize(
            new ProbeContext(new JsonSerializerOptions(JsonSerializerDefaults.Web)).Int32);
        var buffer = new PortableBufferWriter();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber(JsonNamingPolicy.CamelCase.ConvertName("Value"), value);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan.ToArray());
    }
}

[JsonSerializable(typeof(int))]
internal partial class ProbeContext : JsonSerializerContext;
