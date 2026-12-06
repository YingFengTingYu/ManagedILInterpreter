if (args.Length != 1) throw new ArgumentException("Supply the directory containing workload.json, A/ and B/.");
var directory = Path.GetFullPath(args[0]);
var workload = await ReplayWorkload.ReadAsync(path => File.ReadAllBytesAsync(Path.Combine(directory, path)));
Console.Write(ReplayMeasurement.Run(workload));
