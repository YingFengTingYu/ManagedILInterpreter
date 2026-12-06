# Framework metadata catalog

When you build the interpreter, this tool reads the Windows x64 .NET 10.0.15 runtime pack and writes `FrameworkCatalog.deflate` under the interpreter project's intermediate output directory. MSBuild embeds it in `ManagedILInterpreter.dll`. A consuming application uses the embedded catalog on every host platform.

Guest reflection reads type declarations, member signatures, generic constraints, interface mappings, type forwarders and selected attributes from this catalog. The generator preserves declaration order, original metadata tokens, signature blobs and user-string offsets. A token is resolved against its source module. Guest assemblies supply their own metadata.

The catalog omits method bodies and field initialization data. Executable behavior comes from the interpreter's framework bindings and the IL assemblies supplied by the host. Framework tokens and platform-specific declarations follow the pinned runtime pack; pointer width and guest structure layout follow the host.

The runtime pack version is set in [ManagedILInterpreter.csproj](../../src/ManagedILInterpreter/ManagedILInterpreter.csproj). Restore the project before building. Changing the version can change reflected metadata, even when public API signatures match.
