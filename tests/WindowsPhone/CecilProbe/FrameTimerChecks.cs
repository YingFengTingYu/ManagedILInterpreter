using System;
using ManagedILInterpreter.LegacyHost;

namespace Wp7CecilProbe
{
    internal static class FrameTimerChecks
    {
        internal static void Verify()
        {
            long now = 0;
            string trace = "";
            var q = new FrameTimers(delegate { return now; }, 3);
            q.Schedule(100, delegate {
                trace += "A";
                q.Schedule(0, delegate { trace += "C"; });
            });
            var canceled = q.Schedule(100, delegate { trace += "X"; });
            q.Schedule(100, delegate { trace += "B"; });
            Reject(delegate { q.Schedule(100, delegate { }); });
            Require(q.Cancel(canceled) && !q.Cancel(canceled));
            now = 99;
            Require(q.Pump(4) == 0 && trace == "");
            now = 100;
            Require(q.Pump(1) == 1 && trace == "A" && q.HasPending);
            Require(q.Pump(5) == 2 && trace == "ABC" && !q.HasPending);

            q.Schedule(0, delegate {
                trace += "D";
                q.Schedule(0, delegate { trace += "E"; });
                Reject(delegate { q.Pump(1); });
            });
            Require(q.Pump(8) == 1 && trace == "ABCD");
            Require(q.Pump(8) == 1 && trace == "ABCDE");
            q.Schedule(0, delegate { throw new InvalidOperationException("callback failure"); });
            q.Schedule(0, delegate { trace += "F"; });
            Reject(delegate { q.Pump(8); });
            Require(q.Pump(1) == 1 && trace == "ABCDEF");
            now = 99;
            Reject(delegate { q.Pump(1); });
        }

        private static void Reject(Action call)
        {
            try { call(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Expected a host frame timer failure.");
        }

        private static void Require(bool condition)
        {
            if (!condition) throw new InvalidOperationException("Host frame timer assertion failed.");
        }
    }
}
