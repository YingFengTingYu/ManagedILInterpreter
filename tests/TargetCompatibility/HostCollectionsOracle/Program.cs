extern alias compat;
using PortableHostCollections = compat::ManagedILInterpreter.PortableHostCollections;
using PortableRange = compat::System.Range;
using PortableIndex = compat::System.Index;
using PortableHostTextIO = compat::ManagedILInterpreter.PortableHostTextIO;
using System.Buffers;
using System.Collections;
using System.Text;
using System.Text.Unicode;
using System.IO.Enumeration;
using PortableHostUtilities = compat::ManagedILInterpreter.PortableHostUtilities;
using PortableFilePattern = compat::ManagedILInterpreter.PortableFilePattern;
using System.Diagnostics;
using System.Runtime.CompilerServices;

int checks = 0;
void Check(bool condition, string what)
{
    checks++;
    if (!condition) throw new Exception(what);
}
void SameException(Action stock, Action portable, string what)
{
    static (Type?, string?) Run(Action action)
    {
        try { action(); return default; }
        catch (Exception ex) { return (ex.GetType(), (ex as ArgumentException)?.ParamName); }
    }
    Check(Run(stock) == Run(portable), what);
}
var rng = new Random(7432);
var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
var oldMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
var queue = new Queue<int>();
var oldQueue = new Queue<int>();
var stack = new Stack<int>();
var oldStack = new Stack<int>();
for (int i = 0; i < 10_000; ++i)
{
    string key = rng.Next(0, 40).ToString() + (i % 2 == 0 ? "X" : "x");
    string? value = i % 3 == 0 ? null : i.ToString();
    if (rng.Next(2) == 0)
        Check(map.TryAdd(key, value) == PortableHostCollections.TryAdd(oldMap, key, value), "dictionary add");
    else
        Check(map.Remove(key, out var a) == PortableHostCollections.Remove(oldMap, key, out var b) && a == b, "dictionary remove");
    switch (rng.Next(3))
    {
        case 0: queue.Enqueue(i); oldQueue.Enqueue(i); stack.Push(i); oldStack.Push(i); break;
        case 1:
            Check(queue.TryPeek(out int q) == PortableHostCollections.TryPeek(oldQueue, out int oldQ) && q == oldQ, "queue peek");
            Check(stack.TryPeek(out int s) == PortableHostCollections.TryPeek(oldStack, out int oldS) && s == oldS, "stack peek");
            break;
        default:
            Check(queue.TryDequeue(out q) == PortableHostCollections.TryDequeue(oldQueue, out oldQ) && q == oldQ, "queue dequeue");
            Check(stack.TryPop(out s) == PortableHostCollections.TryPop(oldStack, out oldS) && s == oldS, "stack pop");
            break;
    }
    long from = rng.NextInt64();
    long to = rng.NextInt64();
    Check(Stopwatch.GetElapsedTime(from, to) == PortableHostCollections.GetElapsedTime(from, to), "elapsed");
}
Check(map.SequenceEqual(oldMap), "map content");
foreach (var pair in oldMap)
{
    PortableHostCollections.Deconstruct(pair, out var k, out var v);
    Check(k == pair.Key && v == pair.Value, "pair");
}
foreach (string s in new[] { "", "a", "a\0Ç", "🙂x🙂", "a/", "\uD83D" })
foreach (char c in new[] { 'a', '\0', 'Ç', 'x', '/', '\uD83D', '\uDE42', '\uFFFF' })
{
    Check(s.StartsWith(c) == PortableHostCollections.StartsWith(s, c), "starts with");
    Check(s.EndsWith(c) == PortableHostCollections.EndsWith(s, c), "ends with");
    Check(s.Contains(c) == PortableHostCollections.Contains(s, c), "contains");
}
foreach (Type type in new[] { typeof(int), typeof(int[]), typeof(int[][]), typeof(int[,]), typeof(int).MakeArrayType(1), typeof(string[]), typeof(List<>).MakeArrayType() })
    Check(type.IsSZArray == PortableHostCollections.IsSzArray(type), "array shape");
foreach (object[] data in new object[][] { new object[] { 1, "b", 3 }, new[] { "a", "b", "c" }, Array.Empty<object>(), Array.Empty<string>() })
{
    for (int a = 0; a <= data.Length; a++)
    for (int b = a; b <= data.Length; b++)
    {
        Range r = new(Index.FromStart(a), Index.FromEnd(data.Length - b));
        var stock = RuntimeHelpers.GetSubArray(data, r);
        var portable = PortableHostCollections.CopyRange(data, new PortableRange(PortableIndex.FromStart(a), PortableIndex.FromEnd(data.Length - b)));
        Check(stock.GetType() == portable.GetType() && stock.SequenceEqual(portable), "subarray");
    }
}
SameException(() => RuntimeHelpers.GetSubArray(Array.Empty<int>(), 1..), () => PortableHostCollections.CopyRange(Array.Empty<int>(), new PortableRange(PortableIndex.FromStart(1), PortableIndex.End)), "range bounds");
SameException(() => RuntimeHelpers.GetSubArray<int>(null!, ..), () => PortableHostCollections.CopyRange<int>(null!, PortableRange.All), "range null");
for (int i = 0; i <= 9; i++)
for (int j = 0; j <= 9; j++)
{
    IEnumerable<int> first = Enumerable.Range(0, i);
    IEnumerable<string> second = Enumerable.Range(1, j).Select(x => x.ToString());
    Check(Enumerable.Zip(first, second).SequenceEqual(PortableHostCollections.Zip(first, second)), "zip");
    Check(Enumerable.FirstOrDefault(first, 99) == PortableHostCollections.FirstOrDefault(first, 99), "first or default");
    Check(Enumerable.FirstOrDefault(first, x => x == j, 99) == PortableHostCollections.FirstOrDefault(first, x => x == j, 99), "first or default predicate");
}
SameException(() => Enumerable.Zip((IEnumerable<int>)null!, new[] { 0 }), () => PortableHostCollections.Zip<int, int>(null!, new[] { 0 }), "zip null first");
SameException(() => Enumerable.Zip(Array.Empty<int>(), (IEnumerable<int>)null!), () => PortableHostCollections.Zip(Array.Empty<int>(), (IEnumerable<int>)null!), "zip null second");
var tracedA = new TracedSequence();
var tracedB = new TracedSequence();
var zipped = PortableHostCollections.Zip(tracedA, tracedB);
Check(tracedA.Trace == "" && tracedB.Trace == "", "zip eager enumeration");
Check(zipped.Take(1).Single() == (0, 0) && tracedA.Trace == "GMD" && tracedB.Trace == "GMD", "zip first and disposal");
var weak = new compat::ManagedILInterpreter.PortableResettableWeakTable<object, object?>();
var stockWeak = new ConditionalWeakTable<object, object?>();
object x0 = new(), x1 = new(), v0 = new(), v1 = new();
foreach (object key in new[] { x0, x1 })
{
    Check(stockWeak.TryAdd(key, null) && weak.TryAdd(key, null), "weak null add");
    Check(!stockWeak.TryAdd(key, v0) && !weak.TryAdd(key, v0), "weak duplicate");
    Check(stockWeak.GetOrAdd(key, v0) == weak.GetOrAdd(key, v0), "weak get existing null");
    stockWeak.AddOrUpdate(key, v1);
    weak.AddOrUpdate(key, v1);
    Check(stockWeak.Remove(key, out var found) && weak.Remove(key, out var old) && found == old, "weak remove out");
}
Check(weak.GetValue(x0, _ => v0) == stockWeak.GetValue(x0, _ => v0), "weak callback");
Check(weak.GetValue(x0, _ => throw new Exception("existing entry ran the callback")) == v0, "weak factory skipped");
weak.Clear();
Check(!weak.TryGetValue(x0, out _), "weak clear");
Check(weak.GetValue(x0, k => weak.GetOrAdd(k, v1)) == v1, "weak reentrant callback");
weak.Clear();
SameException(() => stockWeak.TryGetValue(null!, out _), () => weak.TryGetValue(null!, out _), "weak null key");
SameException(() => stockWeak.GetValue(x0, null!), () => weak.GetValue(x0, null!), "weak null factory");
object?[] results = new object?[64];
Parallel.For(0, results.Length, i => results[i] = weak.GetValue(x1, _ => new object()));
Check(results.All(x => ReferenceEquals(x, results[0])) && results[0] is not null, "weak atomic competing factories");
var keyRef = Cycle(weak);
for (int i = 0; i < 5 && keyRef.IsAlive; ++i) { GC.Collect(); GC.WaitForPendingFinalizers(); }
Check(!keyRef.IsAlive, "weak ephemeron key must collect through backreference");
GC.KeepAlive(weak);
for (int i = 0; i < 4_000; i++)
{
    long v = rng.NextInt64(long.MinValue, long.MaxValue);
    using var stock = new MemoryStream();
    using var portable = new MemoryStream();
    using var a = new BinaryWriter(stock, Encoding.UTF8, leaveOpen: true);
    using var b = new BinaryWriter(portable, Encoding.UTF8, leaveOpen: true);
    a.Write7BitEncodedInt((int)v);
    a.Write7BitEncodedInt64(v);
    PortableHostTextIO.Write7BitInt(b, (int)v);
    PortableHostTextIO.Write7BitInt64(b, v);
    Check(stock.ToArray().SequenceEqual(portable.ToArray()), "7-bit write");
    portable.Position = 0;
    using var read = new BinaryReader(portable, Encoding.UTF8, leaveOpen: true);
    Check(PortableHostTextIO.Read7BitInt(read) == (int)v && PortableHostTextIO.Read7BitInt64(read) == v, "7-bit read");
    byte[] bytes = new byte[16];
    rng.NextBytes(bytes);
    foreach (var endian in new[] { true, false })
    {
        var guid = new Guid(bytes, endian);
        Check(PortableHostTextIO.NewGuid(bytes, endian) == guid && PortableHostTextIO.GuidBytes(guid, endian).SequenceEqual(bytes), "guid endian");
    }
}
foreach (var bad in new[] { new byte[] { 255 }, Enumerable.Repeat((byte)255, 12).ToArray(), Array.Empty<byte>() })
{
    using var a = new BinaryReader(new MemoryStream(bad));
    using var b = new BinaryReader(new MemoryStream(bad));
    SameException(() => a.Read7BitEncodedInt(), () => PortableHostTextIO.Read7BitInt(b), "invalid 7-bit int");
    Check(a.BaseStream.Position == b.BaseStream.Position, "invalid 7-bit int offset");
    a.BaseStream.Position = b.BaseStream.Position = 0;
    SameException(() => a.Read7BitEncodedInt64(), () => PortableHostTextIO.Read7BitInt64(b), "invalid 7-bit long");
    Check(a.BaseStream.Position == b.BaseStream.Position, "invalid 7-bit long offset");
}
foreach (var codec in new[] { Encoding.UTF8, new UTF8Encoding(false, false), Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, Encoding.ASCII, Encoding.Latin1 })
foreach (string txt in new[] { "", "中文aé", "x\0\uD83Dy", "🙂 café α", "abcdef<>()" })
{
    var stock = codec.GetBytes(txt);
    var portable = new byte[stock.Length];
    Check(PortableHostTextIO.GetBytes(codec, txt, portable) == stock.Length && portable.SequenceEqual(stock), "encoding write");
    var decoded = codec.GetString(stock);
    Check(decoded == PortableHostTextIO.GetString(codec, stock), "encoding string");
    var chars = new char[decoded.Length];
    Check(PortableHostTextIO.GetChars(codec, stock, chars) == decoded.Length && new string(chars) == decoded, "encoding chars");
    Check(PortableHostTextIO.Preamble(codec).SequenceEqual(codec.Preamble), "preamble");
    for (int limit = 0; limit <= stock.Length; limit++)
    {
        int aRead = -1, bRead = -1, aWrite = -1, bWrite = -1;
        bool aCompleted = false, bCompleted = false;
        byte[] outA = new byte[limit], outB = new byte[limit];
        aWrite = -1; bWrite = -1;
        SameException(
            () => codec.GetEncoder().Convert(txt.AsSpan(), outA.AsSpan(), true, out aRead, out aWrite, out aCompleted),
            () => PortableHostTextIO.Convert(codec.GetEncoder(), txt, outB, true, out bRead, out bWrite, out bCompleted),
            "encoder exception parity");
        Check(aRead == bRead && aWrite == bWrite && aCompleted == bCompleted && outA.SequenceEqual(outB), "encoder result");
        char[] charsA = new char[limit], charsB = new char[limit];
        aRead = bRead = aWrite = bWrite = -1;
        aCompleted = bCompleted = false;
        SameException(
            () => codec.GetDecoder().Convert(stock.AsSpan(), charsA.AsSpan(), true, out aRead, out aWrite, out aCompleted),
            () => PortableHostTextIO.Convert(codec.GetDecoder(), stock, charsB, true, out bRead, out bWrite, out bCompleted),
            "decoder exception parity");
        Check(aRead == bRead && aWrite == bWrite && aCompleted == bCompleted && charsA.SequenceEqual(charsB), "decoder result");
    }
}
using (var stream = new ShortStream(new byte[] { 2, 5, 7 }))
{
    var read = new byte[3];
    PortableHostTextIO.ReadExactly(stream, read);
    Check(read.SequenceEqual(new byte[] { 2, 5, 7 }), "short reads");
    SameException(() => Stream.Null.ReadExactly(new byte[1]), () => PortableHostTextIO.ReadExactly(stream, new byte[1]), "exact eof");
}
using (var stream = new MemoryStream())
using (var custom = new NonArrayMemory(5))
{
    custom.GetSpan().Fill(42);
    await PortableHostTextIO.WriteAsync(stream, custom.Memory.Slice(1, 3), CancellationToken.None);
    Check(stream.ToArray().SequenceEqual(new byte[] { 42, 42, 42 }), "write non-array memory");
    stream.Position = 0;
    custom.GetSpan().Fill(1);
    int read = await PortableHostTextIO.ReadAsync(stream, custom.Memory.Slice(1, 4), CancellationToken.None);
    Check(read == 3 && custom.GetSpan().SequenceEqual(new byte[] {1, 42, 42, 42, 1}), "read non-array memory");
}
foreach (string? input in new string?[] { null, "", "abc\0", "🚀xxx" })
{
    for (int a = 0; a <= 6; a++)
    for (int b = 0; b <= 6; b++)
    foreach (bool ae in new[] { false, true })
    foreach (bool be in new[] { false, true })
    {
        var ia = new Index(a, ae);
        var ib = new Index(b, be);
        var ra = new PortableIndex(a, ae);
        var rb = new PortableIndex(b, be);
        string? resultA = null, resultB = null;
        SameException(() => resultA = input.AsMemory(ia).ToString(),
            () => resultB = PortableHostUtilities.StringAsMemory(input, ra).ToString(), $"index {input}/{ia}");
        Check(resultA == resultB, "index value");
        resultA = resultB = null;
        SameException(() => resultA = input.AsMemory(new Range(ia, ib)).ToString(),
            () => resultB = PortableHostUtilities.StringAsMemory(input, new PortableRange(ra, rb)).ToString(), $"range {input}/{ia}/{ib}");
        Check(resultA == resultB, "range value");
    }
}

string glyphs = "a?!*ΏA🚀\0" + (char)0xd800 + (char)0xdfff + (char)0x7F + (char)0x80 + (char)0xFFFF;
string filenameGlyphs = "ab.?*<>\\" + '"' + "aB京Éé";
for (int i = 0; i < 13_800; i++)
{
    var text = new string(Enumerable.Range(0, rng.Next(0, 27)).Select(_ => glyphs[rng.Next(glyphs.Length)]).ToArray());
    int length = rng.Next(0, 49);
    byte[] a = new byte[length], b = new byte[length];
    a.AsSpan().Fill(240); b.AsSpan().Fill(240);
    var sa = Utf8.FromUtf16(text, a, out int ar, out int aw, replaceInvalidSequences: false, isFinalBlock: true);
    var sb = PortableHostUtilities.Utf8FromUtf16(text, b, out int br, out int bw);
    Check(sa == sb && ar == br && aw == bw && a.SequenceEqual(b), $"UTF8 transcoding parity: {sa}/{ar}/{aw} vs {sb}/{br}/{bw}");
    int size = rng.Next(0, 29);
    string pattern = new string(Enumerable.Range(0, size).Select(_ => filenameGlyphs[rng.Next(filenameGlyphs.Length)]).ToArray());
    bool ignoreCase = (i & 1) != 0;
    Check(FileSystemName.MatchesSimpleExpression(pattern, text, ignoreCase) == PortableFilePattern.MatchesSimpleExpression(pattern, text, ignoreCase), "file pattern");
}

Check(PortableHostUtilities.IsDateOrTimeOnly(DateOnly.MaxValue) && PortableHostUtilities.IsDateOrTimeOnly(TimeOnly.MaxValue) && !PortableHostUtilities.IsDateOrTimeOnly(DateTime.MaxValue), "date shape");
Check(PortableHostUtilities.ArrayMaxLength == Array.MaxLength, "array max");
Check(PortableHostUtilities.TryEnsureSufficientExecutionStack(), "stack probe normal host");
bool invoked = false;
Check(PortableHostUtilities.CreateString(0, 0, (s, n) => invoked = true) == "" && !invoked, "empty String.Create");
Check(PortableHostUtilities.CreateString(3, 'Q', static (s, c) => s.Fill(c)) == "QQQ", "String.Create");
Check(PortableHostUtilities.StringFromSpan("A\0B") == "A\0B", "string span NUL");
var boundQueue = new compat::ManagedILInterpreter.PortableQueue<int>();
var referenceQueue = new Queue<int>();
var boundStack = new compat::ManagedILInterpreter.PortableStack<int>(1);
var referenceStack = new Stack<int>(1);
var boundList = new List<int>();
var referenceList = new List<int>();
for (int i = 0; i < 12_000; i++)
{
    int capacity = rng.Next(0, 199);
    switch (rng.Next(11))
    {
        case 0:
        case 1:
        case 2:
            boundQueue.Enqueue(i); referenceQueue.Enqueue(i);
            boundStack.Push(i); referenceStack.Push(i);
            boundList.Add(i); referenceList.Add(i);
            break;
        case 3:
            Check(boundQueue.TryDequeue(out int q) == referenceQueue.TryDequeue(out int rq) && q == rq, "portable queue dequeue");
            Check(boundStack.TryPop(out int s) == referenceStack.TryPop(out int rs) && s == rs, "portable stack pop");
            if (boundList.Count > 0) { boundList.RemoveAt(boundList.Count - 1); referenceList.RemoveAt(referenceList.Count - 1); }
            break;
        case 4:
            Check(boundQueue.TryPeek(out q) == referenceQueue.TryPeek(out rq) && q == rq, "portable queue peek");
            Check(boundStack.TryPeek(out s) == referenceStack.TryPeek(out rs) && s == rs, "portable stack peek");
            break;
        case 5:
            Check(boundQueue.EnsureCapacity(capacity) == referenceQueue.EnsureCapacity(capacity), "portable queue capacity");
            Check(boundStack.EnsureCapacity(capacity) == referenceStack.EnsureCapacity(capacity), "portable stack capacity");
            Check(PortableHostCollections.EnsureCapacity(boundList, capacity) == referenceList.EnsureCapacity(capacity), "portable list capacity");
            break;
        case 6:
            boundQueue.TrimExcess(); referenceQueue.TrimExcess();
            boundStack.TrimExcess(); referenceStack.TrimExcess();
            break;
        case 7:
            boundQueue.Clear(); referenceQueue.Clear();
            boundStack.Clear(); referenceStack.Clear();
            boundList.Clear(); referenceList.Clear();
            break;
        case 8:
            Check(boundQueue.SequenceEqual(referenceQueue) && boundStack.SequenceEqual(referenceStack), "portable ring enumeration");
            break;
        case 9:
            var q0 = boundQueue.GetEnumerator();
            var q1 = referenceQueue.GetEnumerator();
            boundQueue.EnsureCapacity(capacity); referenceQueue.EnsureCapacity(capacity);
            SameException(() => q1.MoveNext(), () => q0.MoveNext(), "queue enumeration reallocation");
            var s0 = boundStack.GetEnumerator();
            var s1 = referenceStack.GetEnumerator();
            boundStack.EnsureCapacity(capacity); referenceStack.EnsureCapacity(capacity);
            Check(s0.MoveNext() == s1.MoveNext() && s0.Current == s1.Current, "stack enumeration reallocation");
            break;
        default:
            var eq0 = boundQueue.GetEnumerator();
            var eq1 = referenceQueue.GetEnumerator();
            boundQueue.Clear(); referenceQueue.Clear();
            SameException(() => eq1.MoveNext(), () => eq0.MoveNext(), "queue clear invalidation");
            break;
    }
    Check(boundQueue.Count == referenceQueue.Count && boundStack.Count == referenceStack.Count &&
        boundQueue.EnsureCapacity(0) == referenceQueue.Capacity && boundStack.EnsureCapacity(0) == referenceStack.Capacity, "portable ring count and capacity");
}

var rset = new HashSet<string?>(17, StringComparer.OrdinalIgnoreCase);
var pset = new compat::ManagedILInterpreter.PortableGuestSet<string?>(17, StringComparer.OrdinalIgnoreCase);
for (int i = 0; i < 10_000; i++)
{
    string? k = Name();
    var values = Enumerable.Range(0, rng.Next(0, 12)).Select(_ => Name()).ToArray();
    switch (rng.Next(11))
    {
        case 0:
        case 1: Check(rset.Add(k) == pset.Add(k), "set add"); break;
        case 2: Check(rset.Remove(k) == pset.Remove(k), "set remove"); break;
        case 3:
            Check(rset.TryGetValue(k, out var a) == pset.TryGetValue(k, out var b) && ReferenceEquals(a, b), "set actual identity");
            break;
        case 4: rset.UnionWith(values); pset.UnionWith(values); break;
        case 5: rset.IntersectWith(values); pset.IntersectWith(values); break;
        case 6: rset.ExceptWith(values); pset.ExceptWith(values); break;
        case 7: rset.SymmetricExceptWith(values); pset.SymmetricExceptWith(values); break;
        case 8:
            Check(rset.IsSubsetOf(values) == pset.IsSubsetOf(values) &&
                rset.IsProperSubsetOf(values) == pset.IsProperSubsetOf(values) &&
                rset.IsSupersetOf(values) == pset.IsSupersetOf(values) &&
                rset.IsProperSupersetOf(values) == pset.IsProperSupersetOf(values) &&
                rset.SetEquals(values) == pset.SetEquals(values) &&
                rset.Overlaps(values) == pset.Overlaps(values), "set relations");
            break;
        case 9:
            var s0 = rset.GetEnumerator();
            var s1 = pset.GetEnumerator();
            rset.Remove(k); pset.Remove(k);
            Check(s0.MoveNext() == s1.MoveNext() && ReferenceEquals(s0.Current, s1.Current), "set removal preserves enumeration");
            break;
        default: rset.Clear(); pset.Clear(); break;
    }
    Check(rset.Count == pset.Count && rset.SequenceEqual(pset), "set iteration order");
}
string? Name() => rng.Next(9) == 0 ? null : (rng.Next(2) == 0 ? "x" : "X") + rng.Next(0, 36);
var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
listener.Start();
try
{
    using var cancellation = new CancellationTokenSource();
    var first = compat::ManagedILInterpreter.PortableListenerAccept.AcceptAsync(listener, cancellation.Token);
    var next = compat::ManagedILInterpreter.PortableListenerAccept.AcceptAsync(listener, CancellationToken.None);
    cancellation.Cancel();
    try { using var unexpected = await first; throw new Exception("The canceled accept consumed a client."); }
    catch (OperationCanceledException ex) { Check(ex.CancellationToken == cancellation.Token, "accept cancellation token"); }
    var endpoint = (System.Net.IPEndPoint)listener.LocalEndpoint;
    using var connector = new System.Net.Sockets.TcpClient();
    await connector.ConnectAsync(endpoint.Address, endpoint.Port);
    using var accepted = await next.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    Check(accepted.Connected, "next accept after cancellation");
}
finally { listener.Stop(); }
Console.WriteLine($"Portable host collections oracle: {checks} checks; 0 differences.");

[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference Cycle(compat::ManagedILInterpreter.PortableResettableWeakTable<object, object?> t)
{
    object k = new();
    t.Add(k, new[] { k });
    return new WeakReference(k);
}

sealed class TracedSequence : IEnumerable<int>
{
    public string Trace { get; private set; } = "";
    public IEnumerator<int> GetEnumerator()
    {
        Trace += "G";
        return Enumerate();
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    private IEnumerator<int> Enumerate()
    {
        try { Trace += "M"; yield return 0; }
        finally { Trace += "D"; }
    }
}

sealed class ShortStream(byte[] bytes) : MemoryStream(bytes)
{
    public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));
}

sealed class NonArrayMemory(int count) : MemoryManager<byte>
{
    private readonly byte[] bytes = new byte[count];
    public override Span<byte> GetSpan() => bytes;
    public override MemoryHandle Pin(int index = 0) => throw new NotSupportedException();
    public override void Unpin() { }
    protected override void Dispose(bool disposing) { }
}
