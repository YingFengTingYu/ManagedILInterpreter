using SchedulingGuest;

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
        waits != "complete inline result action proxy-pnse poll timed-out aggregate wait-pnse result-pnse ")
        throw new Exception("Unexpected single-thread scheduling trace");
    await http.PostAsync("result", new StringContent("passed\nSingle-thread scheduling on browser-wasm"));
}
catch (Exception error)
{
    await http.PostAsync("result", new StringContent(error.ToString()));
}
