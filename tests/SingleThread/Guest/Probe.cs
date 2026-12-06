namespace SchedulingGuest;

public static class Probe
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
        try { new Thread(() => Mark("worker")).Start(); }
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
