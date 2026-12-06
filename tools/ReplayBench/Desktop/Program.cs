if (args.Length != 1) throw new ArgumentException("Supply the directory containing workload.json, A/ and B/.");
var directory = Path.GetFullPath(args[0]);
var workload = await ReplayWorkload.ReadAsync(path => File.ReadAllBytesAsync(Path.Combine(directory, path)));
using var process = System.Diagnostics.Process.GetCurrentProcess();
long ReadPrivateBytes()
{
    process.Refresh();
    return process.PrivateMemorySize64;
}
DateTime processStart = process.StartTime.ToUniversalTime();
Console.Write(await ReplayMeasurement.RunAsync(workload, "private", ReadPrivateBytes,
    () => (DateTime.UtcNow - processStart).TotalMilliseconds));
