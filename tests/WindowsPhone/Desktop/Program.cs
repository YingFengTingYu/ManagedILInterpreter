using System.Reflection;

if (args.Length != 1)
    throw new ArgumentException("Pass the guest probe DLL as the only argument.");

var interpreter = typeof(ManagedILInterpreter.IlSession).Assembly;
var target = interpreter.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()?.FrameworkName;
if (target != ".NETStandard,Version=v2.0")
    throw new InvalidOperationException("Expected the portable interpreter asset; got " + target);
Console.WriteLine(Wp7Host.Probe.Run(File.ReadAllBytes(args[0])));
