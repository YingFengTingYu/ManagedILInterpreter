using System.Diagnostics;
using System.Text;
using ManagedILInterpreter;

internal static class ReplayMeasurement
{
    internal static string Run(ReplayWorkload workload)
    {
        // Start in a fresh host after package I/O. Nothing has loaded or inspected guest IL yet.
        long start = Stopwatch.GetTimestamp();
        using var session = workload.LoadFirst();
        long loaded = Stopwatch.GetTimestamp();
        long reset = workload.Invoke(session, "Reset");
        long initialized = Stopwatch.GetTimestamp();
        long tick = workload.Invoke(session, "Tick");
        long playable = Stopwatch.GetTimestamp();

        ReplayWorkload.Check(reset, workload.A.Trace[0], "Reset", 0);
        ReplayWorkload.Check(tick, workload.A.Trace[1], "Tick", 1);
        var report = new StringBuilder();
        report.AppendLine(FormattableString.Invariant(
            $"cold_ms load={Ms(start, loaded):F3} reset={Ms(loaded, initialized):F3} first_tick={Ms(initialized, playable):F3} total={Ms(start, playable):F3}"));
        workload.CheckTrace(session, workload.A);
        workload.Replace(session, workload.B);
        workload.CheckTrace(session, workload.B);
        report.AppendLine($"matched_updates a={workload.A.Trace.Length - 1} b={workload.B.Trace.Length - 1}");
        return report.ToString();
    }

    private static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
}
