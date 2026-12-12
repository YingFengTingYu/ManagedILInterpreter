using System.Reflection;

if (args.Length != 1)
    throw new ArgumentException("Pass the guest probe DLL as the only argument.");

var interpreter = typeof(ManagedILInterpreter.IlSession).Assembly;
var target = interpreter.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName;
if (target != ".NETStandard,Version=v2.0")
    throw new InvalidOperationException("Expected the portable interpreter asset; got " + target);
Console.WriteLine(Wp7Host.Probe.Run(File.ReadAllBytes(args[0])));

#if MANAGEDIL_FRAME_TIMER_PROBE_TEST
var image = File.ReadAllBytes(args[0]);
long now = 0;
using var session = ManagedILInterpreter.IlSession.Load(
    new ManagedILInterpreter.IlSessionOptions { FrameClockMilliseconds = () => now },
    new ManagedILInterpreter.IlPackage("Wp7GuestProbe.dll", new Dictionary<string, byte[]>
    {
        ["Wp7GuestProbe.dll"] = image
    }));
void Call(string method) => session.InvokeStatic("Wp7Guest.Entry", method, typeof(void), Type.EmptyTypes);
int Read() => (int)session.InvokeStatic("Wp7Guest.Entry", "FrameResult", typeof(int), Type.EmptyTypes)!;
void Check(int expected)
{
    int actual = Read();
    if (actual != expected) throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}
Call("StartDelay"); Check(0);
now = 99;
if (!session.RunPendingWork()) throw new InvalidOperationException("The 100 ms delay is not pending.");
Check(0);
now = 100; Check(0);
session.RunPendingWork(); Check(100);
Call("StartCancelableDelay"); Check(0);
Call("CancelDelay"); session.RunPendingWork(); Check(-1);
now = 250; session.RunPendingWork(); Check(-1);
Console.WriteLine("FRAME DELAY AND CANCELLATION PASSED");
#endif
