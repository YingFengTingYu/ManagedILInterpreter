namespace SchedulingGuest;

public static partial class Probe
{
    private static int thread;
    private static string trace;
    private static Task<string> pending;
    private static int Id() => Thread.CurrentThread.ManagedThreadId;

    private static void Mark(string value) => trace += Id() == thread ? value : "wrong-thread";

    public static string Start()
    {
        thread = Id();
        trace = "";
        pending = Run();
        return trace;
    }

    public static bool Done() => pending.IsCompleted;
    public static string Result() => pending.GetAwaiter().GetResult();

    private static async Task<string> Run()
    {
        var worker = new Thread(() => Mark("worker"));
        try { worker.Start(); }
        catch (PlatformNotSupportedException) { Mark("single "); }

        ThreadPool.QueueUserWorkItem(state => Mark((string)state), "pool ");
        ThreadPool.QueueUserWorkItem(state => Mark(state == null ? "null " : "bad-state "));
        var work = Task.Run(() => { Mark("run "); return 42; });
        Mark("queued ");
        int answer = await work;
        Mark(answer == 42 ? "await " : "bad-result ");
        await Task.Run(async () => { await Task.Yield(); Mark("nested "); });
        try { await Task.Run((Action)(() => throw new InvalidOperationException())); }
        catch (InvalidOperationException) { Mark("fault "); }
        var nested = await Task.Run(async () => { await Task.Yield(); return 8; });
        Mark(nested == 8 ? "eight " : "bad ");
        return trace;
    }

    public static async Task<string> NestedQueue()
    {
        thread = Id();
        trace = "";
        await Task.Run(async () =>
        {
            var completed = new TaskCompletionSource<int>();
            ThreadPool.QueueUserWorkItem(_ => { Mark("global "); completed.SetResult(1); });
            ThreadPool.QueueUserWorkItem(s => Mark(s), "local ", preferLocal: true);
            var first = Task.Run(() => Mark("first "));
            var second = Task.Run(() => Mark("second "));
            await Task.WhenAll(first, second, completed.Task);
        });
        return trace;
    }

    public static async Task<string> Cancellations()
    {
        var canceled = Task.Run(() => 1, new CancellationToken(true));
        bool preImmediate = canceled.IsCanceled;
        var proxy = Task.Run((Func<Task>)(() => Task.CompletedTask), new CancellationToken(true));
        var source = new CancellationTokenSource();
        var late = Task.Run(() => 2, source.Token);
        source.Cancel();
        bool immediate = late.IsCanceled;
        try { await late; }
        catch (OperationCanceledException) { }
        var faulted = Task.Run((Action)(() => throw new OperationCanceledException()));
        try { await faulted; }
        catch (OperationCanceledException) { }
        try { await canceled; }
        catch (OperationCanceledException) { }
        return (preImmediate ? "sync " : "queued ") + (proxy.IsCanceled ? "proxy " : "bad ") +
            (canceled.IsCanceled ? "pre " : "bad ") + (immediate ? "immediate " : "deferred ") +
            (late.IsCanceled ? "canceled " : "bad ") + (faulted.IsFaulted ? "fault" : "bad");
    }

    public static async Task<string> Delays()
    {
        thread = Id();
        trace = "";
        if (ReferenceEquals(Task.CompletedTask, Task.Delay(0)) && Task.Delay(TimeSpan.FromTicks(-1)).IsCompleted)
            Mark("zero ");
        var later = Task.Delay(TimeSpan.FromMilliseconds(12), TimeProvider.System, CancellationToken.None);
        if (!later.IsCompleted) Mark("pending ");
        await later;
        Mark("elapsed ");
        using var source = new CancellationTokenSource();
        var infinite = Task.Delay(Timeout.InfiniteTimeSpan, source.Token);
        var observing = ObserveCancellation(infinite, source.Token);
        source.Cancel();
        if (infinite.IsCanceled && !observing.IsCompleted) Mark("canceled ");
        await observing;
        if (Task.Delay(0, source.Token).IsCanceled) Mark("pre ");
        try { _ = Task.Delay(-2, source.Token); }
        catch (ArgumentOutOfRangeException error) { Mark(error.ParamName + " "); }
        try { _ = Task.Delay(TimeSpan.FromMilliseconds(4294967295L)); }
        catch (ArgumentOutOfRangeException error) { Mark(error.ParamName + " "); }
        try { _ = Task.Delay(TimeSpan.FromTicks(0), (TimeProvider)null); }
        catch (ArgumentNullException error) { Mark(error.ParamName + " "); }
        return trace;
    }

    public static async Task<string> TimedCancellation()
    {
        thread = Id();
        trace = "";
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(60000));
        var done = new TaskCompletionSource<int>();
        source.Token.Register(() => { Mark("first "); done.SetResult(1); });
        source.Token.Register(() => Mark("second "));
        source.CancelAfter(TimeSpan.Zero);
        if (!source.IsCancellationRequested) Mark("scheduled ");
        await done.Task;
        source.CancelAfter(0);
        if (!source.TryReset()) Mark("once ");

        using var reset = new CancellationTokenSource();
        reset.Token.Register(() => Mark("stale "));
        reset.CancelAfter(0);
        if (reset.TryReset()) Mark("reset ");
        reset.Cancel();

        using var disabled = new CancellationTokenSource(0);
        if (disabled.IsCancellationRequested) Mark("ctor ");
        using var disarmed = new CancellationTokenSource();
        disarmed.CancelAfter(0);
        disarmed.CancelAfter(Timeout.InfiniteTimeSpan);
        using var disposed = new CancellationTokenSource();
        var saved = disposed.Token;
        disposed.CancelAfter(0);
        disposed.Dispose();
        await Task.Delay(10);
        if (!disarmed.IsCancellationRequested && !saved.IsCancellationRequested) Mark("disarmed ");
        try { disposed.CancelAfter(0); }
        catch (ObjectDisposedException) { Mark("disposed "); }
        try { disposed.CancelAfter(-2); }
        catch (ArgumentOutOfRangeException error) { Mark(error.ParamName + " "); }
        try { source.CancelAfter(TimeSpan.MaxValue); }
        catch (ArgumentOutOfRangeException error) { Mark(error.ParamName + " "); }

        using var manual = new CancellationTokenSource(60000);
        var manualDelay = Task.Delay(60000, manual.Token);
        await manual.CancelAsync();
        if (manualDelay.IsCanceled) Mark("manual ");

        using var timed = new CancellationTokenSource();
        var delay = Task.Delay(Timeout.Infinite, timed.Token);
        timed.CancelAfter(8);
        await ObserveCancellation(delay, timed.Token);
        return trace;
    }

    private static async Task ObserveCancellation(Task task, CancellationToken token)
    {
        try { await task; }
        catch (TaskCanceledException error)
        {
            if (error.CancellationToken == token && ReferenceEquals(error.Task, task)) Mark("token ");
        }
    }

    public static async Task<int> AsyncEntry(int value) => await Task.Run(() => value + 1);
    public static async Task VoidEntry() => await Task.Yield();
    public static async Task<int> FaultEntry()
    {
        await Task.Yield();
        throw new InvalidOperationException("guest-fault");
    }

    private static TaskCompletionSource<int> source;
    public static Task<int> FromHost() => (source = new TaskCompletionSource<int>()).Task;
    public static void Release() => source.SetResult(9);

    private static int count;
    public static int Burst()
    {
        count = 0;
        ThreadPool.QueueUserWorkItem(Repeat);
        return count;
    }
    private static void Repeat(object state)
    {
        if (++count < 200) ThreadPool.QueueUserWorkItem(Repeat);
    }
    public static int Count() => count;

    public static string Waits()
    {
        thread = Id();
        trace = "";
        Task.CompletedTask.Wait();
        Mark(Task.FromResult(7).Result == 7 ? "complete " : "bad ");
        var inline = Task.Run(() => { Mark("inline "); return 3; });
        try { Mark(inline.Result == 3 ? "result " : "bad "); }
        catch (PlatformNotSupportedException) { Mark("run-pnse "); }
        var action = Task.Run(() => Mark("action "));
        action.Wait();
        var proxy = Task.Run(async () => { await Task.Yield(); });
        try { proxy.Wait(); Mark("bad-proxy "); }
        catch (PlatformNotSupportedException) { Mark("proxy-pnse "); }
        var cold = new Task(s => Mark((string)s), "cold ");
        Mark(cold.Status == TaskStatus.Created ? "created " : "bad ");
        cold.Start();
        cold.Wait();
        try { cold.Start(); Mark("bad-start "); }
        catch (InvalidOperationException) { Mark("once "); }
        var never = new TaskCompletionSource<int>().Task;
        Mark(never.Wait(0) ? "bad " : "poll ");
        try { Mark(never.Wait(10) ? "bad " : "timed-out "); }
        catch (PlatformNotSupportedException) { Mark("timed-pnse "); }
        try { Task.FromException(new InvalidOperationException()).Wait(); }
        catch (AggregateException ex) { Mark(ex.InnerException is InvalidOperationException ? "aggregate " : "bad "); }
        try { never.Wait(); Mark("bad-wait "); }
        catch (PlatformNotSupportedException) { Mark("wait-pnse "); }
        try { _ = never.Result; Mark("bad-result "); }
        catch (PlatformNotSupportedException) { Mark("result-pnse "); }
        return trace;
    }
}
