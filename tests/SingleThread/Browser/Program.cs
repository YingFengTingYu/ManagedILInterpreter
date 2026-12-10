using SchedulingGuest;
using ManagedILInterpreter;

var http = new HttpClient { BaseAddress = new Uri(args[0]) };
try
{
    string immediate = Probe.Start();
    while (!Probe.Done()) await Task.Delay(1);
    string result = Probe.Result();
    await http.PostAsync("progress", new StringContent($"start=[{immediate}] result=[{result}]"));
    string waits = Probe.Waits();
    await http.PostAsync("progress", new StringContent($"waits=[{waits}]"));
    if (immediate != "single queued " || result != "single queued pool null run await nested fault eight " ||
        waits != "complete inline result action proxy-pnse created cold once poll timed-out aggregate wait-pnse result-pnse ")
        throw new Exception("Unexpected single-thread scheduling trace");
    const string dll = "SchedulingGuest.dll";
    var bytes = await http.GetByteArrayAsync(dll);
    using var session = IlSession.Load(new IlSessionOptions { FillRandomBytes = memory => System.Security.Cryptography.RandomNumberGenerator.Fill(memory.Span) },
        new IlPackage(dll, new Dictionary<string, byte[]> { [dll] = bytes }),
        new IlLimits(1_000_000, TimeSpan.FromSeconds(10)));
    T Call<T>(string name) => (T)session.InvokeStatic("SchedulingGuest.Probe", name, typeof(T), [])!;
    static void Equal(string expected, string actual)
    {
        if (actual != expected) throw new Exception($"Expected [{expected}], interpreted [{actual}]");
    }

    Equal(immediate, Call<string>("Start"));
    for (int turn = 0; !Call<bool>("Done"); turn++)
    {
        if (turn >= 64) throw new TimeoutException("Guest did not finish within 64 host turns");
        await Task.Delay(1);
        session.RunPendingWork(1);
    }
    Equal(result, Call<string>("Result"));
    Equal(waits, Call<string>("Waits"));
    // Waits leaves an unwrapped async delegate queued after its synchronous wait fails.
    while (session.RunPendingWork()) await Task.Delay(1);
    if (Call<int>("Burst") != Probe.Burst()) throw new Exception("A callback ran inside the entry");
    while (Probe.Count() < 200) await Task.Delay(1);
    if (!session.RunPendingWork() || Call<int>("Count") != 64)
        throw new Exception("A self-posting callback consumed the host turn");
    while (session.RunPendingWork()) await Task.Delay(1);
    if (Call<int>("Count") != Probe.Count()) throw new Exception("Lost a callback between turns");

    const string owner = "SchedulingGuest.Probe";
    async Task CompareAsync(string name, Func<Task<string>> runOfficial)
    {
        string official = await runOfficial();
        string interpreted = (string)(await session.InvokeStaticAsync(owner, name, typeof(string), [], []))!;
        await http.PostAsync("progress", new StringContent($"{name} official=[{official}] interpreted=[{interpreted}]"));
        Equal(official, interpreted);
    }
    await CompareAsync(nameof(Probe.NestedQueue), Probe.NestedQueue);
    await CompareAsync(nameof(Probe.Cancellations), Probe.Cancellations);
    await CompareAsync(nameof(Probe.Delays), Probe.Delays);
    await CompareAsync(nameof(Probe.TimedCancellation), Probe.TimedCancellation);
    if (session.RunPendingWork()) throw new Exception("A disarmed timer is still pending");
    await CompareAsync(nameof(Probe.FactoryOverloads), Probe.FactoryOverloads);
    await CompareAsync(nameof(Probe.FactoryScheduling), Probe.FactoryScheduling);
    await CompareAsync(nameof(Probe.FactoryChildren), Probe.FactoryChildren);
    var asyncResult = session.InvokeStaticAsync(owner, "AsyncEntry", typeof(int), [typeof(int)], [41]);
    if (asyncResult.IsCompleted || !Equals(await asyncResult, await Probe.AsyncEntry(41)))
        throw new Exception("Async entry did not yield and return its result");
    await session.InvokeStaticAsync(owner, "VoidEntry", typeof(void), [], []);
    try
    {
        await session.InvokeStaticAsync(owner, "FaultEntry", typeof(int), [], []);
        throw new Exception("Missing guest exception");
    }
    catch (InvalidOperationException error) when (error.Message == "guest-fault") { }

    var external = session.InvokeStaticAsync(owner, "FromHost", typeof(int), [], []);
    session.InvokeStatic(owner, "Release", typeof(void), []);
    if (!Equals(await external, 9)) throw new Exception("Lost an external completion");

    using var cancel = new CancellationTokenSource();
    var canceled = session.InvokeStaticAsync(owner, "FromHost", typeof(int), [], [], cancel.Token);
    cancel.Cancel();
    try { await canceled; throw new Exception("Host wait did not cancel"); }
    catch (OperationCanceledException) when (canceled.IsCanceled) { }

    var replaced = session.InvokeStaticAsync(owner, "FromHost", typeof(int), [], []);
    session.Replace(new IlPackage(dll, new Dictionary<string, byte[]> { [dll] = bytes }), owner, "Count", typeof(int), [], []);
    try { await replaced; throw new Exception("Stale task survived replacement"); }
    catch (InvalidOperationException error) when (error.Message.Contains("replaced")) { }
    var disposed = session.InvokeStaticAsync(owner, "FromHost", typeof(int), [], []);
    session.Dispose();
    try { await disposed; throw new Exception("Disposed session left an active task"); }
    catch (ObjectDisposedException) { }
    await http.PostAsync("result", new StringContent("passed\nOfficial and interpreted single-thread traces match"));
}
catch (Exception error)
{
    await http.PostAsync("result", new StringContent($"{error}\n{IlSession.GetGuestStackTrace(error)}"));
}
