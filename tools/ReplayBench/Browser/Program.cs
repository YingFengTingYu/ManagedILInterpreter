using var http = new HttpClient { BaseAddress = new Uri(args[0]) };
try
{
    var workload = await ReplayWorkload.ReadAsync(path => http.GetByteArrayAsync("data/" + path));
    string report = ReplayMeasurement.Run(workload);
    await http.PostAsync("result", new StringContent("passed\n" + report));
}
catch (Exception error)
{
    await http.PostAsync("result", new StringContent(error.ToString()));
}
