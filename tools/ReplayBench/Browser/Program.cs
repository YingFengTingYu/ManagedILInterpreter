using var http = new HttpClient { BaseAddress = new Uri(args[0]) };
try
{
    var workload = await ReplayWorkload.ReadAsync(path => http.GetByteArrayAsync("data/" + path));
    string report = await ReplayMeasurement.RunAsync(workload, "wasm_linear",
        () => (long)BrowserMemory.LinearBytes(), BrowserMemory.NavigationMilliseconds);
    await http.PostAsync("result", new StringContent("passed\n" + report));
}
catch (Exception error)
{
    await http.PostAsync("result", new StringContent(error.ToString()));
}

internal static partial class BrowserMemory
{
    [System.Runtime.InteropServices.JavaScript.JSImport("linearBytes", "replay")]
    internal static partial double LinearBytes();

    [System.Runtime.InteropServices.JavaScript.JSImport("navigationMilliseconds", "replay")]
    internal static partial double NavigationMilliseconds();
}
