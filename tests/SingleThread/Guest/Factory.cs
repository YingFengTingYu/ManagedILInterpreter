namespace SchedulingGuest;

public static partial class Probe
{
    public static async Task<string> FactoryOverloads()
    {
        thread = Id();
        trace = "";
        var factory = Task.Factory;
        var token = CancellationToken.None;
        var option = TaskCreationOptions.LongRunning;
        var scheduler = TaskScheduler.Current;
        Action action = () => Mark("A");
        Action<object> withState = s => Mark((string)s);
        Func<int> function = () => Id() == thread ? 2 : -1;
        Func<object, int> fromState = s => Id() == thread ? (int)s : -1;
        await factory.StartNew(action);
        await factory.StartNew(action, token);
        await factory.StartNew(action, option);
        await factory.StartNew(action, token, option, scheduler);
        await factory.StartNew(withState, "B");
        await factory.StartNew(withState, "B", token);
        await factory.StartNew(withState, "B", option);
        var stateful = factory.StartNew(withState, "B", token, option, scheduler);
        if ((string)stateful.AsyncState != "B" || stateful.CreationOptions != option) Mark("bad ");
        await stateful;
        int sum = await factory.StartNew(function);
        sum += await factory.StartNew(function, token);
        sum += await factory.StartNew(function, option);
        sum += await factory.StartNew(function, token, option, scheduler);
        sum += await factory.StartNew(fromState, 3);
        sum += await factory.StartNew(fromState, 3, token);
        sum += await factory.StartNew(fromState, 3, option);
        sum += await factory.StartNew(fromState, 3, token, option, scheduler);
        if (sum == 20 && scheduler == TaskScheduler.Default) Mark(" results ");
        try { _ = factory.StartNew((Action)null); }
        catch (ArgumentNullException e) { Mark(e.ParamName + " "); }
        try { _ = factory.StartNew((Func<int>)null); }
        catch (ArgumentNullException e) { Mark(e.ParamName + " "); }
        try { _ = factory.StartNew(action, token, option, null); }
        catch (ArgumentNullException e) { Mark(e.ParamName + " "); }
        try { _ = factory.StartNew(action, (TaskCreationOptions)128); }
        catch (ArgumentOutOfRangeException e) { Mark(e.ParamName + " "); }
        return trace;
    }

    public static async Task<string> FactoryScheduling()
    {
        thread = Id();
        trace = "";
        var source = new CancellationTokenSource();
        var canceled = Task.Factory.StartNew(() => Mark("bad "), source.Token);
        source.Cancel();
        if (!canceled.IsCompleted) Mark("queued ");
        try { await canceled; }
        catch (OperationCanceledException e) { if (e.CancellationToken == source.Token) Mark("token "); }
        await Task.Run(async () =>
        {
            var global = Task.Factory.StartNew(() => Mark("global "), TaskCreationOptions.PreferFairness);
            var local = Task.Factory.StartNew(() => Mark("local "));
            await Task.WhenAll(global, local);
        });
        var promise = new TaskCompletionSource<int>();
        var outer = Task.Factory.StartNew(async () => await promise.Task);
        var inner = await outer;
        if (outer.IsCompletedSuccessfully && !inner.IsCompleted) Mark("nested ");
        promise.SetResult(9);
        if (await inner == 9) Mark("value ");
        return trace;
    }

    public static async Task<string> FactoryChildren()
    {
        thread = Id();
        trace = "";
        TaskCompletionSource<int> child = null;
        var parent = Task.Factory.StartNew(() =>
        {
            child = new TaskCompletionSource<int>(TaskCreationOptions.AttachedToParent);
        });
        try { parent.Wait(); }
        catch (PlatformNotSupportedException) { Mark("waiting "); }
        if (parent.Status == TaskStatus.WaitingForChildrenToComplete) Mark("attached ");
        child.SetResult(0);
        await parent;
        await Task.Factory.StartNew(() =>
        {
            child = new TaskCompletionSource<int>(TaskCreationOptions.AttachedToParent);
        }, TaskCreationOptions.DenyChildAttach);
        if (!child.Task.IsCompleted) Mark("detached ");
        child.SetResult(0);

        var multiple = Task.Factory.StartNew(() =>
        {
            Task.Factory.StartNew((Action)(() => throw new FormatException()), TaskCreationOptions.AttachedToParent);
            Task.Factory.StartNew((Action)(() => throw new ArgumentException()), TaskCreationOptions.AttachedToParent);
        });
        try { await multiple; }
        catch (AggregateException e) { Mark(e.InnerException is ArgumentException ? "second-first " : "first-second "); }

        var fault = Task.Factory.StartNew(() =>
        {
            Task.Factory.StartNew((Action)(() => throw new FormatException()), TaskCreationOptions.AttachedToParent);
        });
        try { await fault; }
        catch (AggregateException e) { if (e.InnerException is FormatException) Mark("fault "); }

        await Task.Factory.StartNew(() =>
        {
            var handled = Task.Factory.StartNew((Action)(() => throw new FormatException()), TaskCreationOptions.AttachedToParent);
            try { handled.Wait(); }
            catch (AggregateException) { Mark("observed "); }
        });
        return trace;
    }
}
