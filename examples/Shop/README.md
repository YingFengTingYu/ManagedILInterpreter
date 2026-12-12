# Replaceable shop rules

All five rule DLLs export `Shop.Rules.Run(string catalog)` and return one string. The host only references the ManagedILInterpreter NuGet package. It can load a new shop by changing the package directory and the entry DLL name. The CLR oracle loads the very same guest files. [Host](Host/Program.cs) · [CLR oracle](../../tests/Shop/Oracle/Program.cs)

## Run from a clean checkout

Use PowerShell 7.4 or newer. For all five compilers on Windows x64, install the .NET 11 SDK with the .NET 10 targeting pack and runtime. Allow NuGet access to nuget.org or an equivalent mirror. The GSharp compiler and the IronPython implementation come from pinned packages during restore. From the repository root run

```powershell
./examples/Shop/verify.ps1
```

The script packs the current source with a fresh local version, builds the independent host, verifies the restored NuGet archive's SHA-512, and checks the guest DLLs first on desktop .NET and then through the interpreter. It also checks the backpack fixtures and two kinds of session replacement. It leaves the runnable files under `artifacts/shop-check`.

The catalog starts with five items at 10 each. A purchase of two or more takes 2 off each unit. Positive quantities buy stock and negative quantities refund the most recently purchased units at their original prices. The first round buys one and three, then declines an order for two. The second refunds two, sells three and declines the last order. Each receipt records cumulative sales revenue, remaining stock and cumulative declines. [Input](catalog.json) · [Shared DTOs and till](Contracts/Catalog.cs)

| Round | Revenue | Stock | Declines |
| --- | ---: | ---: | ---: |
| 1 | 34 | 1 | 1 |
| 2 | 42 | 0 | 2 |

Each implementation prints `34/1/1|42/0/2`. To run one again, change the directory and DLL in this command. The last argument is an optional expected receipt.

```powershell
dotnet artifacts/shop-check/managed/ShopHost.dll artifacts/shop-check/packages/FSharp FSharpShop.dll run examples/Shop/catalog.json '34/1/1|42/0/2'
```

## Build just one guest and host

The single-language route only restores the selected compiler and its guest dependencies. For example, to build the C# guest and a host against today's checkout, run the following from the repository root. Change `CSharp` and `CSharpShop.dll` using the table below for another guest.

```powershell
$version = '0.1.0-local.' + [DateTime]::UtcNow.Ticks
$feed = Join-Path $PWD 'artifacts/local-feed'
dotnet pack src/ManagedILInterpreter -c Release "-p:PackageVersion=$version" -o $feed
dotnet build examples/Shop/Host -c Release "-p:CorePackageVersion=$version" "-p:RestoreAdditionalProjectSources=$feed" -o artifacts/local-host
./examples/Shop/build-guests.ps1 -Language CSharp
dotnet artifacts/local-host/ShopHost.dll artifacts/shop/packages/CSharp CSharpShop.dll run examples/Shop/catalog.json
```

The staging script runs `dotnet build <guest-project> -c Release` and copies the files below from that project's output. Every guest also needs `ShopContracts.dll`. It owns the catalog schema and the till used by the four compiled rules. The Python rule keeps its own sale history in a Python list. [Build and staging script](build-guests.ps1)

| Directory and project | Entry DLL | Deployment detail |
| --- | --- | --- |
| [CSharp](CSharp/Rules.cs) · [project](CSharp/CSharpShop.csproj) | `CSharpShop.dll` | The DTOs call `JsonSerializer.Deserialize<T>` inside the guest. |
| [FSharp](FSharp/Rules.fs) · [project](FSharp/FSharpShop.fsproj) | `FSharpShop.dll` | Ship the compiler-selected `FSharp.Core.dll`. A discriminated union distinguishes a sale, refund and decline. |
| [VisualBasic](VisualBasic/Rules.vb) · [project](VisualBasic/VisualBasicShop.vbproj) | `VisualBasicShop.dll` | The strict VB module uses a typed `Select Case`. The project explicitly sets the root namespace so the entry type is `Shop.Rules`. |
| [GSharp](GSharp/Rules.gs) · [project](GSharp/GSharpShop.gsproj) | `GSharpShop.dll` | Build the `.gsproj` with Gsharp.NET.Sdk 0.6.46. The price-tier slice introduces a dependency on `Gsharp.Runtime.Values.dll`. |
| [IronPython](IronPython/Rules.cs) · [project](IronPython/PythonShop.csproj) | `PythonShop.dll` | Keep the package tree below intact. The entry DLL creates one engine per guest session and executes the Python source there. |

## Run the .NET Framework host on Mono

The same host entry point can target .NET Framework 4.8 while loading the
package's `netstandard2.0` asset. On Linux install Mono with its .NET Standard
facades (for Debian, `mono-devel`), the .NET 11 SDK, and PowerShell 7.4 for
the guest staging script. Use the same guest project targets and catalog:

```sh
version=0.1.0-netstandard2.preview2
feed="$PWD/artifacts/mono-feed"
dotnet pack src/ManagedILInterpreter -c Release -p:PortablePackage=true \
  -p:PackageVersion="$version" -o "$feed"
dotnet build examples/Shop/Host -c Release -p:ShopHostMono=true \
  -p:CorePackageVersion="$version" -p:RestoreAdditionalProjectSources="$feed"
pwsh -File examples/Shop/build-guests.ps1
mono examples/Shop/Host/bin/Release/net48/ShopHost.exe \
  artifacts/shop/packages/CSharp CSharpShop.dll run examples/Shop/catalog.json '34/1/1|42/0/2'
```

Set `SHOP_EXPECT_PORTABLE_ASSET` to the unpacked package's
`lib/netstandard2.0/ManagedILInterpreter.dll` to check the loaded binary's TFM
and SHA-256. The Mono host stages the actual Visual Basic runtime asset
because some distributions omit it from the GAC. On Unix the pinned
IronPython terminal probe checks redirected guest I/O without authorizing
any native file-descriptor access.

## Call the public API

Key each DLL and resource by its package-relative path using forward slashes. The entry DLL and `ShopContracts.dll` sit at the root of the staged examples. For IronPython add the files in the next section. A disposed session releases the guest state. Open a new session over the replacement package to pick up edited code.

```csharp
var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
    .ToDictionary(p => Path.GetRelativePath(folder, p).Replace('\\', '/'), File.ReadAllBytes);
var package = new IlPackage(entryDll, files);
var options = new IlSessionOptions { PackageFileSystem = true, SystemInformation = true };
using var session = IlSession.Load(options, package, new IlLimits(100_000_000, TimeSpan.FromMinutes(3)));
string receipt = (string)session.InvokeStatic(
    "Shop.Rules", "Run", typeof(string), [typeof(string)], catalogJson)!;
```

The four compiled examples can also use the original `IlSession.Load(entryDll, files, limits)` overload. The Python engine uses platform queries and package file access. Its search path is the package root. Within the guest this is `/package`, with a separate writable in-memory `/tmp`. The host hands the JSON over as a string.

## IronPython package

```text
PythonShop.dll
ShopContracts.dll
IronPython.dll
IronPython.Modules.dll
Microsoft.Dynamic.dll
Microsoft.Scripting.dll
Microsoft.Scripting.Metadata.dll
Mono.Unix.dll
System.Linq.Expressions.dll
main.py
inventory/
  __init__.py
  items.py
```

The host calls the entry DLL through `IlSession`. The guest configures the original IronPython 3.4.2 engine for interpreted execution, runs `main.py` and reads `receipt` from its scope. The example sets `NoImportLib` and uses IronPython's built-in importer to load `inventory`, whose initializer imports `.items`. All three files are regular UTF-8 source files. Keeping the directory name in the package key is necessary for relative import resolution. The replacement test changes only `inventory/items.py`, keeps a neighboring session alive, and invokes it again after the replacement. [Main module](IronPython/main.py) · [Package initializer](IronPython/inventory/__init__.py) · [Transaction rule](IronPython/inventory/items.py)

The DLR is version 1.3.5. The project stages the supported expression-tree implementation from the Microsoft Windows x64 runtime package 8.0.34. Use that exact implementation image for the guest on every player platform. The desktop oracle resolves its framework libraries from the desktop runtime and restores `System.CodeDom` for DLR hosting. The Python example uses built-ins and its own package. Additional Python standard-library imports require their own modules and compatible framework operations. The C# dynamic binder and other language runtimes can still be supplied independently through guest files or `IlPackage` libraries.

## JSON coverage

The catalog exercises a nested product and arrays of orders. The backpack uses a list of guest objects and a string-keyed dictionary. An omitted owner retains the constructor's `"guest"` value. The same C# DLL returns the exception type and `JsonException.Path` under desktop .NET and the interpreter. [Save guest](CSharp/Saves.cs) · [Fixtures](../../tests/Shop)

| Input | Returned value |
| --- | --- |
| Valid backpack, missing owner | `guest/2/4` |
| Reopened backpack after adding one red apple | `guest/2/5/2` (owner, bag count, apples, pears) |
| String in an integer product price | `JsonException $.Product.Price` |
| Boolean in the second bag's quantity | `JsonException $.bags[1].Items['red.apple']` |

The guest's `RestockApple` method reads the backpack, adds one to `Items["red.apple"]` and returns `JsonSerializer.Serialize(save)`. The host owns the save file. Verification writes the returned JSON to `artifacts/shop-check/backpack-managed.json`, compares it with the desktop CLR output, then opens it in a new host process. To read that file again after the default verification, run

```powershell
dotnet artifacts/shop-check/managed/ShopHost.dll artifacts/shop-check/packages/CSharp CSharpShop.dll stock artifacts/shop-check/backpack-managed.json
```

The reader handles the string-and-options overload, public parameterless guest classes, public property setters, scalar string/Boolean/numeric values, nullable values of supported scalar types, vectors, `List<T>` and `Dictionary<string,T>`. The writer emits string dictionary keys as JSON property names and writes each value using its declared value type. The reader honors property naming and skips unknown JSON properties. Parameterized constructors, custom converters, polymorphic contracts and source-generated guest contracts are outside this example. Conversion failures carry a field path. Line numbers, byte positions and syntax-error messages have no parity guarantee.

## Other players and the member benchmark

On Windows install Visual Studio Build Tools with **Desktop development with C++**, the x64/x86 MSVC tools and a Windows SDK for NativeAOT. From the root run

```powershell
./examples/Shop/verify.ps1 -Platforms managed,win-x64,win-x86
```

The script publishes one executable per requested native architecture, checks the reported architecture and dynamic-code flag, and reuses each executable for every DLL and replacement. Add `-Members` for the longer IronPython benchmark and full CLR member-list comparison. For browser NativeAOT-LLVM, after the managed verification install the .NET 10 WebAssembly tools (`dotnet workload install wasm-tools-net10` with SDK 11), Python 3.10 or newer and Chrome. From the root run

```powershell
./tests/Shop/Browser/verify.ps1
```

Use `-Browser <path-to-Chromium-browser>` to select another executable. The browser test reads the staged desktop CLR results and compares all five receipts, both JSON error paths and the backpack writeback. The page stores the browser's own JSON in local storage and reopens it in a fresh interpreter session. It also replaces the Python module and the same-name DLL while a neighboring session stays open. GitHub Actions runs the Windows and Chrome checks from the same staged package. [Platform results and performance measurements](../../tests/Shop/README.md) · [Workflow](../../.github/workflows/verify.yml)
