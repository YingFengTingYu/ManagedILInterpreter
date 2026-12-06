namespace Demo;

public static class Calculator
{
    private static int count;
    public static int Add(int left, int right) => PrivateLibrary.Operations.Sum(left, right);
    public static string Add(string? left, string? right) => left + right;
    public static byte[]? Bytes(byte[]? first, byte[]? second)
    {
        if (first != null) first[0]++;
        return second;
    }
    public static async Task<int> AddAsync(int left, int right)
    {
        int thread = Environment.CurrentManagedThreadId;
        return await Task.Run(() => thread == Environment.CurrentManagedThreadId ? Add(left, right) : -1);
    }
    public static async Task<int> TimedFactory(int value)
    {
        using var source = new CancellationTokenSource();
        var wait = Task.Delay(Timeout.Infinite, source.Token);
        source.CancelAfter(1);
        try { await wait; }
        catch (OperationCanceledException error) when (error.CancellationToken == source.Token)
        {
            return await Task.Factory.StartNew(state => (int)state! + 1, value);
        }
        return -1;
    }
    public static decimal Price(decimal value) => value + 0.25m;
    public static DayOfWeek Day(DayOfWeek value) => value;
    public static PrivateLibrary.Flag Flag(PrivateLibrary.Flag value) => value;
    public static string HostFile() => System.IO.File.ReadAllText("missing");
    public static int Next() => ++count;
    public static void Reset() => count = 0;
    public static int SumThrough(int maximum)
    {
        int sum = 0;
        for (int i = 0; i <= maximum; i++) sum += i;
        return sum;
    }
}

public class Counter(int value)
{
    public int Increment(int by) => value += by;
}

public static class BrokenInitializer
{
    static BrokenInitializer() => throw new InvalidOperationException("initialization failed");
    public static int Probe() => 1;
}
