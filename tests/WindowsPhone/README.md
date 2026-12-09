# Windows Phone 7 portability experiment

This is an isolated experiment, not a supported Windows Phone target.
The existing .NET 10 and .NET Standard 2.0 library projects are unchanged.

## Desktop control

From the repository root, build one real .NET 10 guest DLL, then run its
arithmetic, generic list/loop and exception tests through the portable library:

```powershell
dotnet build tests/WindowsPhone/Guest -c Release
$version = '0.1.0-wp7control.' + [DateTime]::UtcNow.Ticks
$feed = Join-Path $PWD 'artifacts/wp7-control-feed'
dotnet pack src/ManagedILInterpreter -c Release -p:PortablePackage=true "-p:PackageVersion=$version" -o $feed
dotnet build tests/WindowsPhone/Desktop -c Release "-p:CorePackageVersion=$version" "-p:RestoreAdditionalProjectSources=$feed"
& tests/WindowsPhone/Desktop/bin/Release/net48/Desktop.exe tests/WindowsPhone/Guest/bin/Release/net10.0/Wp7GuestProbe.dll
```

On Windows with .NET Framework 4.8, expected output: `5|15|-1`. The control checks the interpreter's
TargetFrameworkAttribute. It does not use the desktop CLR to load the guest and
does not simulate a Windows Phone runtime.

## Compile the same sources against genuine phone references

Supply the two installed Windows Phone SDK reference-profile directories
(7.0 and 7.1 in SDK naming; 7.1 is the 7.5 phone release). Do not substitute
desktop .NET Framework, desktop Silverlight or NuGet facade assemblies.

```powershell
pwsh -File tests/WindowsPhone/compare-references.ps1 -Wp70References <wp70-dir> -Wp75References <wp71-dir>
```

This opt-in diagnostic first builds the real netstandard2.0 baseline to
generate the bindings. It then compiles the same source set with only the
selected phone SDK references. Missing dependencies are intentional findings,
not silently replaced with desktop binaries. Each profile's compiler log and
the JSON comparison include the concrete errors and input hashes. A nonzero
exit code means at least one reference-only build did not compile.

Passing the comparison would not prove the runtime works. The next acceptance
step is packaging the actual interpreter and the exact same guest bytes into
an XAP, then executing `Wp7Host.Probe.Run` on a WP 7.5 emulator or device, and
repeating on WP 7.0 if it is claimed as supported. Keep the guest payload
as data; do not list it as an application assembly in the XAP manifest.
