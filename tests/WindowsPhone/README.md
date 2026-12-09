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

## Isolated read-only Cecil control

The upstream historical [Cecil 0.9.6 tag](https://github.com/jbevain/cecil/tree/0.9.6)
has a Windows Phone configuration. Supply that checkout and the real SDK
reference directories; the script does not install an SDK or fetch dependencies.

```powershell
pwsh -File tests/WindowsPhone/verify-cecil-reader.ps1 -CecilSource <cecil-0.9.6> -Wp70References <wp70-dir> -Wp75References <wp71-dir>
```

The script builds two phone-targeted Cecil and probe assemblies. A separate
.NET Framework 4.8 launcher checks the hashes of the binaries it actually
loaded, feeds the modern guest in as bytes, and verifies decoded addition,
generic list operands and the typed catch region. Result on each profile:
`ADD=4|LOOP=48|HANDLERS=1`. This does not execute guest code or run on a phone.

The reference diagnostic accepts optional `-Wp70Cecil` and `-Wp75Cecil` paths
to the corresponding DLLs produced by this control. In that experiment,
full interpreter compilation still fails (108 distinct WP7.0 diagnostic
strings, 106 WP7.5). Remaining gaps include the task, span/memory, JSON
and modern collection dependencies. Cecil 0.9.6 is a reading feasibility
probe, not a production dependency or permission to downgrade Cecil in the
existing hosts. Keep newer parser semantics when implementing the full phone
host, and test real phone behavior before claiming support.

## Legacy host byte view and frame timer

The reader control also compiles two isolated host primitives using the
`MANAGEDIL_LEGACY_HOST` flag. That flag is not defined by the existing
`net10.0` or `netstandard2.0` targets.

- `HostByteView` is an array window. It performs bounds-checked slices
  without copying, reads little-endian integers, and exposes just the
  selected bytes through a read-only stream. The control parses the
  unchanged guest DLL from a nonzero offset in a padded array; it also
  verifies shared backing storage, overlap-safe copies and bounds failures.
- `FrameTimers` takes a host-supplied monotonic millisecond clock and a
  bounded timer capacity. Callbacks run only inside the host's pump, never
  on a CLR thread. Tests cover the 99/100 ms boundary, FIFO at the same
  deadline, cancellation, per-pump callback limits, next-frame dispatch
  of newly scheduled callbacks, and recovery after a throwing callback.

These tests run the exact WP7.0 and WP7.5-targeted binaries in the desktop
control and check their hashes. They do not prove runtime deployment or
guest async execution on a phone. Neither primitive implements TPL. The
complete phone build still needs package storage and BCL integration.

### Actual VM frame-delay control (desktop only)

Repeat the Desktop control above with `-p:FrameTimerProbe=true` on
`dotnet pack`, then `-p:FrameTimerProbeTest=true` on the Desktop
`dotnet build`. Use a new local package version. The private frame timer
replaces the VM's usual host delay only in the experimental package, and
the package image stream uses `HostByteView` there. The current image
adapter still takes `ReadOnlyMemory<byte>`; only the legacy view itself
compiles without it.

The control invokes a real async method in the .NET 10 guest and drives
`IlSession.RunPendingWork()` with an injected monotonic clock. The
method stays suspended at 99 ms and does not resume at 100 ms until
the host pumps. A second pending delay cancels, runs the guest catch,
and never fires later. Expected extra output:
`FRAME DELAY AND CANCELLATION PASSED`.

Do not publish the experimental package. Default builds retain their
existing host timers and APIs. The experiment still uses the rest of the
desktop-compatible interpreter, not a full WP7 execution engine.

## Phone-format smoke packages (no phone execution asserted)

Build on Windows with PowerShell 7, .NET 4.8 reference assemblies for the
desktop control and the original WP SDK profiles:

```powershell
pwsh -File tests/WindowsPhone/build-phone-smoke.ps1 -CecilSource <cecil-0.9.6> -Wp70References <wp70-dir> -Wp75References <wp71-dir>
```

The XAPs contain the mobile reader and local smoke UI. The net10.0 sample is
embedded as `guest.bin` inside the app's resources, never an application
assembly; the .NET 10 DLL is decoded, not executed. Expected phone display
is `WP7 READER PROBE PASSED` with `ADD=4|LOOP=48|HANDLERS=1`. This would
test the phone CLR loading, byte-view semantics and frame timer controls,
not the complete interpreter or guest async. The smoke app has no networking
capability and packages no Microsoft SDK DLLs or emulator files.

On Windows build 26300, the Microsoft-signed XDE and its original Mango
image did not boot the guest OS. Initially XDE could not find its side-by-side
DirectX dependency; after restoring the original x86 DLLs to a temp
directory and using a writable emulator config, the window reported
`Internal error`. Software/GPU-disabled mode reported the same.
The legacy VMM service was absent (SC 1060); this establishes an environment
gap, not necessarily the sole cause. No system drivers or settings changed.
The packages passed structure checks but could not be installed or launched
in a real WP7 environment in this run.
