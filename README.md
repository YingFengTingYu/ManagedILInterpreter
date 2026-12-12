# ManagedILInterpreter

A C# interpreter for running managed DLLs in a .NET 10 host, including hosts published with NativeAOT. The host supplies the DLL bytes and invokes guest methods by signature.

From the host project directory, install the [NuGet package](https://www.nuget.org/packages/ManagedILInterpreter/0.1.0).

```sh
dotnet add package ManagedILInterpreter --version 0.1.0
```

The [headless WindEngine and Flipside checks](tests/HeadlessCore/README.md) compare interpreted resource loading, fixed-point physics and race checksums with direct CLR execution.

## Host targets in this checkout

The default build and package target .NET 10. To produce a local package containing both the .NET 10 and .NET Standard 2.0 implementations, run this command from the repository root.

```sh
dotnet pack src/ManagedILInterpreter -c Release -p:PortablePackage=true -o artifacts/feed
```

Both implementations share the interpreter and guest API bindings. The portable build supplies adapters for older host APIs, including wide arithmetic and compression. The [compatibility tests](tests/TargetCompatibility/README.md) check guest results on each host. Compressed bytes may differ.

The [Windows Phone 7 experiment](tests/PortableIL/README.md) builds a separate, verifiable integer interpreter for a small subset of modern DLLs. The [phone probes](tests/WindowsPhone/README.md) cover metadata and host services. The full interpreter and the headless race require a desktop host in these tests.

## Call a guest method

Build this class in a library named `Guest.dll`:

```csharp
namespace Demo;

public static class Calculator
{
    public static int Add(int left, int right) => left + right;
}
```

In the host, open a session and select the overload by its return and parameter types:

```csharp
using ManagedILInterpreter;

using var session = IlSession.Load("Guest.dll", new Dictionary<string, byte[]>
{
    ["Guest.dll"] = File.ReadAllBytes("Guest.dll")
});

var sum = (int)session.InvokeStatic(
    "Demo.Calculator", "Add", typeof(int), [typeof(int), typeof(int)], 20, 22)!;

Console.WriteLine(sum); // 42
```

Include private dependencies in the same dictionary, keyed by package-relative path. The session takes a snapshot of the files. Each session has its own guest statics and executes one call at a time.

`InvokeStatic` accepts public static, non-generic methods. Arguments and results can be strings, booleans, signed or unsigned 8-, 16-, 32- or 64-bit integers, `float`, `double`, `decimal`, byte arrays, or enums with matching type, assembly identity and underlying type. Byte arrays are copied on input and output. Repeated references to one input array share the guest copy. Use `session.CreateInstance(typeName, parameterTypes, arguments)` for a concrete non-generic guest class and call `handle.Invoke(methodName, returnType, parameterTypes, arguments)`. Dispose the handle to release its reference. Disposing the session invalidates every handle. A `void` method returns `null`. The default budget per outermost call is one million instructions, one second and a maximum call depth of 256. Pass an `IlLimits` to `Load` to change it.

Call `IlSession.Inspect(package, options, libraries)` before loading a package to obtain public entry signatures,
their host-callability, private dependency edges with requested and supplied identities, and known compatibility
issues. Inspection uses package metadata and the reachable-method checks without running guest initializers.
Dynamic dispatch and reflected calls can require additional checks at execution time.

Use `session.Replace(package, typeName, methodName, returnType, parameterTypes, arguments, accept)` to run an
entry point on a candidate while the active package continues serving calls. The optional acceptance predicate
receives its result. A successful swap keeps the candidate's initialized state and invalidates old instance
handles. A failed load, probe or acceptance check leaves the active state in service. A concurrent successful
replacement takes precedence over a stale candidate. The session reuses its options, limits and libraries
unless replacement libraries are supplied.

## Single-threaded tasks

A session runs one guest call or callback at a time. Guest `Task.Run` delegates and
`ThreadPool.QueueUserWorkItem` callbacks run on the same logical
guest thread. Starting a guest `Thread` raises `PlatformNotSupportedException`.

For a public static guest method such as `Task<int> ScoreAsync(int points)`, pass
the awaited result type to the host. Use `typeof(void)` for a method returning `Task`.

```csharp
var score = (int)(await session.InvokeStaticAsync(
    "Demo.Rules", "ScoreAsync", typeof(int), [typeof(int)], [42]))!;
```

`InvokeStaticAsync` advances queued work in batches and yields to the host between
turns. Its optional cancellation token cancels the host wait. A game loop can drive
fire-and-forget work from synchronous entries by calling `session.RunPendingWork()`
once per frame. Each call processes up to 64 queued items by default and returns
`true` while callbacks or host I/O remain. Package replacement and disposal discard
the previous package's queue.

Guest `Task.Delay` supports millisecond and `TimeSpan` durations, cancellation tokens and
`TimeProvider.System`. Positive delays resume on a later host turn. Canceling a delay
settles its task immediately and queues its awaiting code. A guest can schedule or rearm
`CancellationTokenSource.CancelAfter` with either duration type. `Timeout.Infinite`
disables the countdown. `TryReset` and disposal also disarm a pending cancellation.

The 16 `Task.Factory.StartNew` overloads on the default factory accept `Action` or
`Func<TResult>`, optional state, cancellation tokens, creation options and the default
scheduler. An async delegate returns a nested task. `LongRunning` work stays on the
guest thread and a parent waits for attached children unless it used `DenyChildAttach`.

Completed tasks support synchronous waits. An infinite wait on a directly scheduled
delegate can execute it inline. Waiting indefinitely on a pending promise or on the
proxy returned by `Task.Run(Func<Task>)` raises `PlatformNotSupportedException`.
`Wait(0)` polls without running callbacks. The interpreter applies its execution
limits to each guest entry and each host-driven batch.

Run `./tests/SingleThread/verify.ps1` to compare the same guest DLL directly on the
single-threaded .NET 10 browser runtime and through the interpreter in headless Chrome.

## Choose a guest language

The [shop example](examples/Shop/README.md) runs the same catalog, orders and refunds through five independently built rule DLLs. Each row ships its entry DLL and `ShopContracts.dll`. The JSON catalog is input to the host.

| Language | Build toolchain | Additional guest files | When to use this layout |
| --- | --- | --- | --- |
| C# | .NET SDK, C# compiler | None | Share DTOs and implement rules with ordinary .NET collections. |
| F# | .NET SDK, F# compiler | Matching `FSharp.Core.dll` | Represent the transaction outcomes as a discriminated union and match each case. |
| VB.NET | .NET SDK, VB compiler | None for this example | Integrate a VB rules module using `Select Case` and strict typing. |
| GSharp | .NET 11 SDK on Windows x64, Gsharp.NET.Sdk 0.6.46 | `Gsharp.Runtime.Values.dll` | Use a GSharp slice for price tiers and build a real `.gsproj`. |
| IronPython | .NET SDK, IronPython 3.4.2, DLR 1.3.5 | Python package tree, IronPython and DLR DLLs, Mono.Unix and the supported expressions DLL | Let players replace rules by editing individual Python modules. |

## Build the package

From the repository root, using a .NET SDK with C# 14 and .NET 10 targeting support:

```sh
dotnet pack src/ManagedILInterpreter -c Release -o artifacts/packages
```

Add the resulting `artifacts/packages` directory to the host's NuGet sources and reference `ManagedILInterpreter` version `0.1.0`. Keep nuget.org or a mirror configured for Mono.Cecil and System.Formats.Nrbf.

To run the same guest on ordinary .NET and Windows x64 NativeAOT, install the NativeAOT C++ build tools and run this PowerShell script after packing:

```powershell
./tests/ManagedILInterpreter.Smoke/verify.ps1 -Version 0.1.0 -Feed artifacts/packages
```

Guests that use expression trees or the C# dynamic binder may need implementation DLLs. Supply the supported `System.Linq.Expressions.dll` and, for C# dynamic binding, `Microsoft.CSharp.dll` as guest dependencies or through the `libraries` parameter of `Load`. The package embeds [framework metadata](https://github.com/YingFengTingYu/ManagedILInterpreter/blob/main/tools/ManagedILInterpreter.FrameworkCatalog/README.md) for reflection.

## Multi-assembly compatibility tests

Run `./examples/Shop/verify.ps1 -Platforms win-x64` followed by `./tests/ManagedILInterpreter.Packages/verify.ps1`.
The second script compares the same guest files on the desktop CLR and the x64 NativeAOT interpreter.
It compiles a consumer against an original facade, then replaces that facade with a type forwarder to a
fourth assembly. French-Canadian input exercises a French satellite and German input exercises neutral
resources. The suite checks a missing transitive DLL and a newer DLL with the same simple name.
The packaged interpreter requires an exact assembly identity for this reference.

## License

ManagedILInterpreter's own code, including version 0.1.0, is available under the [MIT License](https://github.com/YingFengTingYu/ManagedILInterpreter/blob/main/LICENSE).

The Mono compatibility profile uses number-format data for `en`, `en-US`, `zh` and `zh-CN` from [LeanCLR's locale tables](https://github.com/focus-creative-games/leanclr/blob/71e023be66f17e98f649c5316903b861a5f852bd/src/runtime/icalls/system_globalization_culturedata.cpp). Packages built from this source include [LeanCLR's MIT notice](https://github.com/YingFengTingYu/ManagedILInterpreter/blob/main/licenses/LeanCLR/LICENSE).
