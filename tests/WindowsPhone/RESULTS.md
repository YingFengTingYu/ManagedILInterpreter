# First WP7 portability pass (2026-12-09)

Base revision: `6673a9193a030fa2d6eea2acb6eb84f78e628fb7`.

- The `.NET 10` guest returned `5|15|-1` on .NET Framework 4.8 through the
  interpreter's packaged `netstandard2.0` assembly. This is a desktop control.
- Genuine SDK 7.1 RTW references were extracted using the file table in the
  Microsoft-signed `WPSDK_en.msi`. Windows Authenticode verification also
  returned Valid for both `mscorlib.dll` files. Profile directories are
  `WindowsPhone` (OS 7.0) and `WindowsPhone71` (retail OS 7.5).
- The reference-only compile used 361 identical source files. It produced 154
  distinct diagnostic strings for 7.0 and 152 for 7.5, 151 shared. These are
  diagnostic strings, not counts of independently missing APIs or required code
  edits. Missing dependency references can mask further errors.
- The two 7.0-only type failures are `IPAddress` and `IPEndPoint` in the
  networking bindings. `ArrayList` is unusable on both: absent in the 7.0
  profile and inaccessible in 7.5. This first pass suggests starting with a
  common offline runtime profile rather than two forks.
- Independently, unmodified Mono.Cecil `0.11.6`
  (`5de7d8cbc91f6fd98dcc24b26b8c398db497809c`) fails against both SDK profiles,
  both with and without its `NET_CORE` switch. Examples common to both are
  `System.IO.Compression`, `HashSet<T>`, and `StrongNameKeyPair`. For the
  first phone build, separate read-only guest image handling from Cecil's
  assembly writing, strong-name signing and optional symbol paths. Then retest
  the full connection with the original managed guest. Do not ship assemblies
  that only compile because they use desktop references.

No interpreter build for WP7, deployable XAP, 7.x runtime run or support claim
yet. No modern library code was changed. The diagnostics do not change
the normal .NET build and don't weaken the existing interpreter restrictions.
