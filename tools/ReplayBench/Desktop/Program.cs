if (args.Length != 1) throw new ArgumentException("Supply the directory containing workload.json, A/ and B/.");
var directory = Path.GetFullPath(args[0]);
var workload = await ReplayWorkload.ReadAsync(path => File.ReadAllBytesAsync(Path.Combine(directory, path)));
using var session = workload.LoadFirst();
workload.CheckTrace(session, workload.A);
workload.Replace(session, workload.B);
workload.CheckTrace(session, workload.B);
Console.WriteLine($"Matched {workload.A.Trace.Length - 1} and {workload.B.Trace.Length - 1} updates.");
