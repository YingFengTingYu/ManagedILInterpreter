# Shop compatibility and member lookup

[Build and run the examples](../../examples/Shop/README.md) for the projects, packaging layout and expected receipts. The verification uses a source-built NuGet archive and checks its SHA-512 against the independent host's restore assets. The CLR oracle and interpreter open the same staged guest binaries and read the same catalog and save files. [Matrix runner](../../examples/Shop/verify.ps1) · [Oracle](Oracle/Program.cs)

## Member lookup benchmark

From the repository root, run the following in PowerShell. A normal run prints three rows. The pre-optimization run is expected to exit with a failure when the budget expires.

```powershell
./examples/Shop/verify.ps1 -MembersOnly -Work artifacts/member-after
git worktree add --detach artifacts/member-baseline cead078
./examples/Shop/verify.ps1 -MembersOnly -CoreSource artifacts/member-baseline/src/ManagedILInterpreter -Work artifacts/member-before
```

The history for commit `cead078` is needed for the second command. After an ordinary shop check, the shortest repeat using the existing host is

```powershell
dotnet artifacts/shop-check/managed/ShopHost.dll artifacts/shop-check/packages/IronPython PythonShop.dll members
```

The guest asks stock IronPython for the Python-visible members of CLR `System.Int32` through `IPythonMembersList.GetMemberNames` and checks for `__add__` and `bit_length`. Each invocation creates its own engine and language context. The repeat therefore measures the interpreter's warm state with a new binder. The final invocation follows disposal and creates a new session over the same immutable package. Timing starts before `InvokeStatic` and includes method preparation. Reading package files and opening a session occur outside the timer. `LastInstructionCount` includes interpreter budget ticks for library operations. The instruction limit is 100,000,000, the time limit is 180 seconds and the call-depth limit is 256 throughout. A separate guest checks assignability for every reflected `Int32` interface and compares the entire sorted member list with the desktop CLR output. [Timed guest](../../examples/Shop/IronPython/MemberProbe.cs) · [Timer](../../examples/Shop/Host/Program.cs) · [Member list comparison](MemberNames/Rules.cs)

### Where the budget went

An independent Windows x64 baseline sampled 381 guest stacks at intervals of 262,144 ticks. 136 contained the DLR's `ActionBinder.GetExtensionOperator`, and 119 contained IronPython's `OperatorMapping.GetOperatorMapping`. A second diagnostic build timed those two IL method bodies with a stopwatch and recorded the change in the VM counter on entry and exit. That first enumeration reached its time limit after 98,764,032 ticks.

| Baseline guest method | Calls entered | Inclusive ticks | Inclusive wall time |
| --- | ---: | ---: | ---: |
| `ActionBinder.GetExtensionOperator` | 118,287 | 38,229,867 | 81.677 s |
| `OperatorMapping.GetOperatorMapping` | 24,623 | 28,985,333 | 21.780 s |

An exact-name index for ordinary reflection alone still exhausted 100,000,000 instructions. The DLR was also rebuilding enumerators and scanning ancestors for possible `Get`, `Set` and `Delete` operators on every miss. IronPython repeatedly walked its mapping array and invoked both name getters on individual rows.

The interpreter now asks the original binder for its current extension types and uses a per-session index of immutable Cecil declarations to exclude impossible matches. Possible matches go through the DLR's visibility and attribute predicates. The string mapping lookup reads the live table in order and charges a tick per row. The two optional language-specific paths check the full SHA-256 of the implementation images. Modified runtimes use ordinary IL dispatch. Emitted types take the non-indexed path. [Lookups](../../src/ManagedILInterpreter/ManagedVm.OperatorLookup.cs) · [Reflection index](../../src/ManagedILInterpreter/BclMemberLookup.cs)

The DLL replacement test builds three different assemblies named `Reload.dll`. The old and new packages expose different CLR members, method return values and DLR extension properties. It checks positive and negative reflection results, real binder queries and the live neighbor before and after disposal. A separate Python test retains a neighboring engine and its imported module while replacing the first package. [DLL test](Reload/Rules.cs) · [Replacement packages](stage-replacements.ps1)

## Player coverage

The shared input produced `34/1/1|42/0/2` for C#, F#, VB.NET, GSharp and IronPython. The Python neighbor returned `38/1/1|47/0/2` both times. Reopening the first session with the updated module returned `42/1/1|52/0/2`. The DLL variants returned `first/1/0/0`, `second/0/1/0` and `third/0/0/1`.

| Player | Five receipts | Backpack and JSON errors | Same-name package replacement |
| --- | --- | --- | --- |
| Windows x64 desktop CLR | Passed | Passed | Each variant checked in a separate process |
| Windows x64 managed interpreter | Passed | Passed | Python modules and DLR member lookup checked with a live neighbor |
| Windows x64 NativeAOT | Passed | Passed | Both checks passed |
| Windows x86 NativeAOT on x64 Windows | Passed | Passed | Both checks passed |
| Browser NativeAOT-LLVM in Chrome | Passed | Untested | Untested |

Windows used SDK 11.0.100 and .NET 10.0.15. Each native executable reported its expected architecture and `IsDynamicCodeSupported == false`. The browser player used Bootsharp 0.9.0, the .NET 10 Emscripten workload and headless Chrome 158. The player links the workload compression libraries for zipped guests and compressed framework metadata. It enables globalization because IronPython requests the English culture during initialization. The native builds emitted analysis warnings for Mono.Cecil and System.Formats.Nrbf. The browser compiler also warned about `JsGlobalization.GetLocaleInfo`. The browser verification exercises the shop's culture usage only. [Browser build](Browser/ShopBrowser.csproj) · [Browser test](Browser/verify.ps1)
