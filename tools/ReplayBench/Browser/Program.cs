using var http = new HttpClient { BaseAddress = new Uri(args[0]) };
try
{
    var workload = await ReplayWorkload.ReadAsync(path => http.GetByteArrayAsync("data/" + path));
    using var session = workload.LoadFirst();
    workload.CheckTrace(session, workload.A);
    workload.Replace(session, workload.B);
    workload.CheckTrace(session, workload.B);
    await http.PostAsync("result", new StringContent($"passed\nMatched {workload.A.Trace.Length - 1} and {workload.B.Trace.Length - 1} updates."));
}
catch (Exception error)
{
    await http.PostAsync("result", new StringContent(error.ToString()));
}
