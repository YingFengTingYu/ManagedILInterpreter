using System.Diagnostics;
using System.Text;
using ManagedILInterpreter;

internal static class ReplayMeasurement
{
    internal static async Task<string> RunAsync(ReplayWorkload workload, string hostMetric, Func<long> readHostBytes,
        Func<double> hostStartupMilliseconds)
    {
        // Start in a fresh host after package I/O. Nothing has loaded or inspected guest IL yet.
        long start = Stopwatch.GetTimestamp();
        using var session = workload.LoadFirst();
        long loaded = Stopwatch.GetTimestamp();
        long reset = workload.Invoke(session, "Reset");
        long initialized = Stopwatch.GetTimestamp();
        long tick = workload.Invoke(session, "Tick");
        long playable = Stopwatch.GetTimestamp();
        double hostStartup = hostStartupMilliseconds();

        ReplayWorkload.Check(reset, workload.A.Trace[0], "Reset", 0);
        ReplayWorkload.Check(tick, workload.A.Trace[1], "Tick", 1);
        var report = new StringBuilder();
        report.AppendLine(FormattableString.Invariant(
            $"cold_ms load={Ms(start, loaded):F3} reset={Ms(loaded, initialized):F3} first_tick={Ms(initialized, playable):F3} total={Ms(start, playable):F3}"));
        report.AppendLine(FormattableString.Invariant($"host_to_first_update_ms={hostStartup:F3}"));
        workload.CheckTrace(session, workload.A);
        MeasureUpdates(workload, session, report);
        workload.Replace(session, workload.B);
        workload.CheckTrace(session, workload.B);
        report.AppendLine($"matched_updates a={workload.A.Trace.Length - 1} b={workload.B.Trace.Length - 1}");
        MeasureReplacements(workload, session, report, hostMetric, readHostBytes);
        // A synchronous burst can defer browser finalizers until the host regains control.
        // Keep the current session alive while giving the runtime two turns to drain deferred work.
        await Task.Delay(100);
        GC.Collect();
        await Task.Delay(100);
        SampleMemory(report, "swaps=50 after_idle=true", hostMetric, readHostBytes);
        GC.KeepAlive(session);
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

    private static void MeasureReplacements(ReplayWorkload workload, IlSession session, StringBuilder report,
        string hostMetric, Func<long> readHostBytes)
    {
        int updates = Math.Min(24, Math.Min(workload.A.Trace.Length, workload.B.Trace.Length) - 1);
        report.AppendLine($"updates_per_replacement={updates}");
        // Install and exercise A before the baseline so each sample has one equally warm, live package.
        for (int swaps = 0; swaps <= 50; swaps++)
        {
            var input = (swaps & 1) == 0 ? workload.A : workload.B;
            workload.Replace(session, input);
            for (int i = 1; i <= updates; i++)
                ReplayWorkload.Check(workload.Invoke(session, "Tick"), input.Trace[i], "Tick after replacement", i);

            if (swaps is 0 or 1 or 5 or 10 or 25 or 50)
                SampleMemory(report, $"swaps={swaps}", hostMetric, readHostBytes);
        }
    }

    private static void SampleMemory(StringBuilder report, string checkpoint, string hostMetric, Func<long> readHostBytes)
    {
        long managed = GC.GetTotalMemory(forceFullCollection: true);
        long host = readHostBytes();
        report.AppendLine($"memory_bytes {checkpoint} managed={managed} {hostMetric}={host}");
    }

    private static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
}
