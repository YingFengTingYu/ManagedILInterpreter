using System.Diagnostics;
using ManagedILInterpreter;
using PortableGuest;

var package = new IlPackage("PortableGuest.dll", new Dictionary<string, byte[]>
{
    ["PortableGuest.dll"] = File.ReadAllBytes(typeof(Rules).Assembly.Location)
});
using var vm = IlSession.Load(package, new IlLimits(50_000_000, TimeSpan.FromSeconds(30)));
int passes = args.Contains("--repeat") ? 3 : 1;
for (int pass = 1; pass <= passes; pass++)
{
    if (passes > 1) Console.WriteLine($"Pass {pass}");
    Measure(nameof(Rules.Arithmetic), Rules.Arithmetic, 200_000);
    Measure(nameof(Rules.Calls), Rules.Calls, 200_000);
    Measure(nameof(Rules.WideLoop), Rules.WideLoop, 50_000);
    Measure(nameof(Rules.StructLoop), Rules.StructLoop, 10_000);
    Measure(nameof(Rules.StackLoop), Rules.StackLoop, 5_000);
    Measure(nameof(Rules.ScalarLoop), Rules.ScalarLoop, 5_000);
    Measure(nameof(Rules.ListSum), Rules.ListSum, 1_000);
}
if (!args.Contains("--measure-only")) Checks.Run(vm, package);

void Measure(string name, Func<int, int> direct, int count)
{
    int Invoke(int n) => (int)vm.InvokeStatic(typeof(Rules).FullName, name, typeof(int), [typeof(int)], n);
    int expected = direct(count);
    for (int i = 0; i < 4; i++)
        if (Invoke(count / 10) != direct(count / 10)) throw new Exception(name);
    double[] times = new double[7];
    double[] clr = new double[times.Length];
    long[] bytes = new long[times.Length];
    for (int i = 0; i < times.Length; i++)
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        int result = Invoke(count);
        times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        bytes[i] = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (result != expected) throw new Exception(name);
        const int calls = 32;
        start = Stopwatch.GetTimestamp();
        for (int run = 0; run < calls; run++)
            if (direct(count) != expected) throw new Exception(name);
        clr[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds / calls;
    }
    Array.Sort(times);
    Array.Sort(clr);
    Array.Sort(bytes);
    Console.WriteLine($"{name} n={count} median_ms={times[3]:F3} clr_ms={clr[3]:F4} allocated_bytes={bytes[3]} ticks={vm.LastInstructionCount} result={expected}");
}
