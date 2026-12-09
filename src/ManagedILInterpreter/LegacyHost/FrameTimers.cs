#if MANAGEDIL_LEGACY_HOST
using System;
using System.Collections.Generic;

namespace ManagedILInterpreter.LegacyHost
{
    // Single-threaded timer source for a host that pumps once per game frame.
    // No timers or callbacks are dispatched by the CLR on another thread.
    internal sealed class FrameTimers
    {
        internal sealed class Ticket
        {
            internal readonly long Due;
            internal readonly long Sequence;
            internal readonly Action Callback;
            internal Ticket(long due, long sequence, Action callback)
            {
                Due = due;
                Sequence = sequence;
                Callback = callback;
            }
        }

        private readonly Func<long> currentMilliseconds;
        private readonly int capacity;
        private readonly List<Ticket> timers = new List<Ticket>();
        private long lastTime;
        private long sequence;
        private bool pumping;

        internal FrameTimers(Func<long> monotonicMilliseconds, int capacity)
        {
            if (monotonicMilliseconds == null) throw new ArgumentNullException("monotonicMilliseconds");
            if (capacity <= 0) throw new ArgumentOutOfRangeException("capacity");
            currentMilliseconds = monotonicMilliseconds;
            this.capacity = capacity;
        }

        internal bool HasPending { get { return timers.Count != 0; } }
        internal int Count { get { return timers.Count; } }

        internal void Clear() { timers.Clear(); }

        internal Ticket Schedule(long delayMilliseconds, Action callback)
        {
            if (delayMilliseconds < 0) throw new ArgumentOutOfRangeException("delayMilliseconds");
            if (callback == null) throw new ArgumentNullException("callback");
            if (timers.Count >= capacity) throw new InvalidOperationException("The host frame timer limit was exceeded.");
            var due = checked(ReadClock() + delayMilliseconds);
            var ticket = new Ticket(due, checked(++sequence), callback);
            int at = timers.Count;
            while (at > 0 && timers[at - 1].Due > due) at--;
            timers.Insert(at, ticket);
            return ticket;
        }

        internal bool Cancel(Ticket ticket)
        {
            return ticket != null && timers.Remove(ticket);
        }

        internal int Pump(int maxCallbacks)
        {
            if (maxCallbacks <= 0) throw new ArgumentOutOfRangeException("maxCallbacks");
            if (pumping) throw new InvalidOperationException("Cannot pump the host frame timer recursively.");
            long frameTime = ReadClock();
            long lastSequence = sequence;
            int count = 0;
            pumping = true;
            try
            {
                while (count < maxCallbacks)
                {
                    int next = 0;
                    while (next < timers.Count && timers[next].Due <= frameTime && timers[next].Sequence > lastSequence) next++;
                    if (next >= timers.Count || timers[next].Due > frameTime) break;
                    var ready = timers[next];
                    timers.RemoveAt(next);
                    count++;
                    ready.Callback();
                }
                return count;
            }
            finally { pumping = false; }
        }

        private long ReadClock()
        {
            long now = currentMilliseconds();
            if (now < lastTime) throw new InvalidOperationException("The host must supply a monotonic millisecond clock.");
            lastTime = now;
            return now;
        }
    }
}
#endif
