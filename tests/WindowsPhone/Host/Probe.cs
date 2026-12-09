using System;
using System.Collections.Generic;
using ManagedILInterpreter;

namespace Wp7Host
{
    // UI-independent entry point shared by the desktop control and a future phone shell.
    public static class Probe
    {
        public static string Run(byte[] guestBytes)
        {
            var files = new Dictionary<string, byte[]> { { "Wp7GuestProbe.dll", guestBytes } };
            using (var session = IlSession.Load("Wp7GuestProbe.dll", files))
            {
                Check(5, session.InvokeStatic("Wp7Guest.Entry", "Run",
                    typeof(int), new[] { typeof(int), typeof(int) }, 2, 3));
                Check(15, session.InvokeStatic("Wp7Guest.Entry", "GenericLoopAndCatch",
                    typeof(int), new[] { typeof(int) }, 5));
                Check(-1, session.InvokeStatic("Wp7Guest.Entry", "GenericLoopAndCatch",
                    typeof(int), new[] { typeof(int) }, -1));
                return "5|15|-1";
            }
        }

        private static void Check(int expected, object actual)
        {
            if (!(actual is int) || (int)actual != expected)
                throw new InvalidOperationException("Expected " + expected + ", got " + actual);
        }
    }
}
