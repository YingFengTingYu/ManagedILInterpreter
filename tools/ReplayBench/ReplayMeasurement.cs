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
        MeasureUpdates(workload, session, report);
        workload.Replace(session, workload.B);
        workload.CheckTrace(session, workload.B);
        report.AppendLine($"matched_updates a={workload.A.Trace.Length - 1} b={workload.B.Trace.Length - 1}");
        return report.ToString();
    }

    private static void MeasureUpdates(ReplayWorkload workload, IlSession session, StringBuilder report)
    {
        var trace = workload.A.Trace;
        var samples = new double[trace.Length - 1];
        ReplayWorkload.Check(workload.Invoke(session, "Reset"), trace[0], "Reset", 0);
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            long value = workload.Invoke(session, "Tick");
            long end = Stopwatch.GetTimestamp();
            samples[i] = Ms(start, end);
            ReplayWorkload.Check(value, trace[i + 1], "Tick", i + 1);
        }
        Array.Sort(samples);
        double Percentile(double p) => samples[(int)Math.Ceiling(p * samples.Length) - 1];
        report.AppendLine(FormattableString.Invariant(
            $"frame_ms count={samples.Length} mean={samples.Average():F3} p50={Percentile(.50):F3} p95={Percentile(.95):F3} p99={Percentile(.99):F3} max={samples[^1]:F3}"));
    }

    private static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
}
