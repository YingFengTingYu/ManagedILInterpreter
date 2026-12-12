# Guest target compatibility

Install the .NET 11 SDK and the .NET 10 runtime. From the repository root:

```sh
dotnet build tests/TargetCompatibility/Guest -c Release
dotnet build tests/TargetCompatibility/Host -c Release
dotnet tests/TargetCompatibility/Host/bin/Release/net10.0/Host.dll \
  tests/TargetCompatibility/Guest/bin/Release/net10.0/TargetCompatibility.Guest.dll \
  tests/TargetCompatibility/Guest/bin/Release/net11.0/TargetCompatibility.Guest.dll
```

The guest is built twice from the same source, then passed to the host as DLL
bytes. The host has no project reference to the guest. This checks a small
shared surface; passing does not imply that all .NET 11 APIs are available.
The data printed on the first line identifies the runtime used by the host.
To check an installation with only the .NET 11 runtime, run the same host
with the dotnet host's `--roll-forward Major` option.

`WideAwait` keeps an `Int128` and a struct containing another `Int128` live
across an await. Two methods await the same incomplete task. The host uses
`InvokeStaticAsync` to process queued work, and the guest checks both results
against a synchronous await. The .NET 10 guest uses a compiler-generated state
machine. The .NET 11 guest enables `runtime-async=on` to exercise suspension
and resumption in the interpreter's own evaluation stack.

## Portable Int128 addition

`PortableInt128` stores two unsigned 64-bit limbs. It does not implement host
generic math interfaces. On a .NET 10 test host, compile the interpreter with
`-p:DefineConstants=MANAGEDIL_PORTABLE_INT128` to route guest
`IAdditionOperators<Int128, Int128, Int128>` checked and unchecked additions to
it. The VM still boxes Int128 using the modern type at its integration boundary;
other operators and the default production path are unchanged.

Run the guest tests above (including the checked and wrapping cases), then run
`dotnet run --project tests/TargetCompatibility/NumericOracle -c Release` to
compare the portable helper against stock .NET 10 Int128 on seeded arbitrary
limbs and explicit edge cases. The oracle calls the helper through the actual
`netstandard2.0` Portable project, not through the interpreter's modern scalar.

## Wide scalar checkpoints

- Build `Guest` with a .NET 11 SDK for both guest targets. An interpreter built for .NET 10 running those files is a guest compatibility check, not a portable host check.
- `HalfOracle`, `WideOracle`, `WideCastOracle`, and `ConversionOracle` compare a real netstandard2.0 component assembly's helpers against .NET 10. The .NET 8 `OldHostComponentSmoke` additionally compares the assembly it loaded to the exact file passed (TFM and SHA-256). These checks do not exercise production wide-value storage and every guest call path.
- `SurfaceAudit <baseline-interpreter.dll> [candidate-interpreter.dll]` inventories exact generated scalar dispatch keys, metadata rows (including parameter names and defaults), known interfaces, and closed scalar interfaces. Its reference is commit `101203b6a892412060486f92b75257d1547d779e`; build it with the framework-catalog writer's enum-constant fix if needed, without changing its binding sources. The pinned table can be forced on a modern build with `-p:DefineConstants=MANAGEDIL_PORTABLE_GUEST_INTERFACES`.
- A full netstandard2.0 build must still compile all bindings, prove the package contains an actual portable assembly, and run both unchanged guest inputs on an older host that resolves that exact assembly. The component oracle and the forced modern tests do not replace this criterion.

## VM storage and scalar adapters

To exercise portable wide values inside the actual interpreter on a modern host, build `Host` with
`-p:DefineConstants=MANAGEDIL_PORTABLE_WIDE_STORAGE%3bMANAGEDIL_PORTABLE_BITS%3bMANAGEDIL_PORTABLE_GUEST_INTERFACES%3bMANAGEDIL_PORTABLE_DURATION%3bMANAGEDIL_PORTABLE_MATH`
and invoke it with `--wide-only` followed by the exact net10.0 and net11.0 guest DLLs. This targeted mode
covers the 128-bit scalar dispatch, constrained arithmetic and byte interfaces, boxing, array storage,
memory reinterpretation, and the scalar adapters. It is not a portable host: the modern Half call table
remains selected, while the storage probe exercises the portable Half representation. Run the same DLLs
again without flags on the normal host for the full probe list.

`BitOracle` and `ScalarAdapterOracle` additionally compare the netstandard2.0 bit operations, native
multiplication, guards, TimeSpan, Guid, Math and MathF implementations against the pinned modern host.
Half transcendentals that have no exact validated implementation remain subject to the generator's
missing-binding diagnostics.

## Primitive numeric interfaces and VB error state

Build the modern test host with
`-p:DefineConstants=MANAGEDIL_PORTABLE_PRIMITIVE%3bMANAGEDIL_PORTABLE_VB%3bMANAGEDIL_PORTABLE_BIGINT`
to check the ported narrow and native-width integer contracts, and the
per-session VB error state, and BigInteger bit, endian, and parse paths, inside
the interpreter with unchanged guest inputs.
Run the same inputs again without these constants to test the default host.

`PrimitiveIntegerOracle` compares arithmetic, bit operations, endian reads,
checked/saturating/truncating creation, and culture-aware string, UTF-16 and UTF-8
parsing against stock .NET 10. `VisualBasicOracle` compares number maps,
exceptions, capture and lazy property reads with the default host.
`BigIntegerOracle` compares variable-width counts, shifts, rotation, byte I/O,
and signed binary parsing against stock .NET 10. All three consume the actual netstandard2.0 component library; the complete interpreter
package remains subject to the portable build and package-selection gate above.

## Legacy overload and parsing checks

Use `MANAGEDIL_PORTABLE_OVERLOADS`, `MANAGEDIL_PORTABLE_DECIMAL`, and
`MANAGEDIL_PORTABLE_FLOAT_PARSING` (join compiler constants with `%3b` in
an MSBuild command-line property) to exercise the same glue that selects
portable implementations in the older runtime. To exercise portable wide
storage, creation and parsing together, build with
`MANAGEDIL_PORTABLE_WIDE_STORAGE%3bMANAGEDIL_PORTABLE_GUEST_INTERFACES`
and run the host with `--wide-parse-only`.

The portable component is exercised by `ScalarOverloadsOracle`,
`DecimalOracle`, `WideParsingOracle`, `FloatParsingOracle`, and
`SingleExpOracle`. They compare the real netstandard2.0 code against a pinned
runtime for overload validation, exact decimal layouts, IEEE parse bits, numeric
conversion, and the single-precision exponential implementation. Exponential
NaN payloads, which depend on arithmetic, are compared by classification.

When a portable build still fails after generated source is written, run
`SurfaceAudit --generated-source <baseline.dll> <ScalarBindings.g.cs>`.
It checks all actual generated scalar dispatch keys and their metadata rows,
including missing overloads that would not trigger a member-family diagnostic.
This check does not replace the full assembly and interface audit.

## Package asset verification

The portable target builds against the actual .NET Standard 2.0 contract.
Build a test package in a private output directory, then run the same two IL
inputs on two hosts. Use a distinct package version for each candidate so the
NuGet cache cannot select an earlier binary. From the repository root:

```sh
feed="$PWD/out/portable-feed"
version=0.1.0-portable-test
dotnet pack src/ManagedILInterpreter -c Release -p:PortablePackage=true \
  -p:PackageVersion="$version" -o "$feed"
unzip -o "$feed/ManagedILInterpreter.$version.nupkg" -d "$feed/extracted"
dotnet build tests/TargetCompatibility/Host -c Release \
  -p:PortablePackageVersion="$version" -p:RestoreAdditionalProjectSources="$feed"
dotnet8 tests/TargetCompatibility/Host/bin/Release/net8.0/Host.dll \
  --expect-portable "$feed/extracted/lib/netstandard2.0/ManagedILInterpreter.dll" \
  tests/TargetCompatibility/Guest/bin/Release/net10.0/TargetCompatibility.Guest.dll \
  tests/TargetCompatibility/Guest/bin/Release/net11.0/TargetCompatibility.Guest.dll
```

Replace `dotnet8` with the path to an installation of the .NET 8 runtime.
The runner verifies the actual selected assembly's target framework and SHA-256
against the unpacked package, and reports its MVID. Run the identical two guest
DLLs on the normal .NET 10 host, and use `SurfaceAudit` to verify the exact
generated bindings and interface metadata against the pinned baseline.

`HostCollectionsOracle` covers the portable collection, coding, stream, text,
and listener adapters. `CollationOracle` compares the host collation path and
the legacy length-recovery path. `PortableCompressionOracle` checks all five
deflate strategies, eleven levels, and raw/zlib/gzip streams through segmented
reads and writes. The portable encoder and the platform encoder may emit
different valid compressed byte streams for the same data.
