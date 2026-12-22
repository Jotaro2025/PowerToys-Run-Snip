# PowerToys reference assemblies for CI / local stub builds

Minimal copies of PowerToys host assemblies (`Wox.Plugin`, `PowerToys.ManagedCommon`,
`PowerToys.Settings.UI.Lib`, `PowerToys.Common.UI`) so the plugin can compile without a
full PowerToys install. `Wox.Plugin`'s transitive dependencies (`NLog`,
`TestableIO.System.IO.Abstractions.Wrappers`) are supplied to the test project as NuGet
PackageReferences — without them the test host crashes with FileNotFoundException when
plugin code calls `Wox.Plugin.Logger.Log`.

```bash
dotnet test -p:EnableWindowsTargeting=true -p:PowerToysInstallDir="$(pwd)/build/PowerToysRefs"
```

Prefer a real PowerToys install for day-to-day development when available.

These checked-in host assemblies target x64. For an ARM64 cross-build, pass
`-r win-arm64 -p:PlatformTarget=AnyCPU`: the plugin first compiles to portable
managed IL, while the RID selects ARM64 runtime assets and ReadyToRun code.
`build/build-installer.ps1` supplies this setting when publishing both architectures.
Runtime verification on ARM64 still requires an ARM64 PowerToys installation.

## Provenance and version

All four assemblies carry FileVersion **0.97.0.0** (checked 2026-12-23),
i.e. they were copied from a PowerToys **0.97.0** install; the exact source
install was not recorded when they were checked in, so treat the hashes
below as the identity of record and re-verify after any refresh:

| File | Bytes | SHA-256 |
|---|---:|---|
| `Wox.Plugin.dll` | 70656 | `356b918c20083ed324be93fc0072293e2de09ba86bb79c0e6b9a032e53c8937d` |
| `PowerToys.ManagedCommon.dll` | 99840 | `a434d7b5428cc3c5ffabdd1a2d2b1d2b7100bc7ab368d550b1b49bca734b6621` |
| `PowerToys.Common.UI.dll` | 13824 | `a18856c4bee46b0b51099f928ed33bcacfe97abd8538abc4a38d2abdfdff82aa` |
| `PowerToys.Settings.UI.Lib.dll` | 1047552 | `61e39a90801098e0f1eb2d6577cb07385f6d722f4cf97c75183b1336d050d9df` |

These are **compile-time references only**: the plugin project references
them with `<Private>false</Private>`, they are never copied into the plugin
folder or shipped, and at runtime the plugin binds to the host's own copies.
That is why 0.97.0 references can coexist with the **PowerToys ≥ 0.100**
runtime requirement (the first .NET 10 host; the plugin targets
`net10.0-windows`): the references only fix the API surface the code
compiles against. The trade-off is that host API changes after 0.97.0 are
not detected by CI — refresh these DLLs from a current (≥ 0.100) PowerToys
install, update the table above, and re-run the full test suite whenever
the plugin starts using newer host APIs or a PowerToys release notes a
breaking plugin-API change.
