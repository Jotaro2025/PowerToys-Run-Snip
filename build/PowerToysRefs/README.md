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
runtime requirement (PowerToys 0.100–0.102 run on .NET 10, and PowerToys
0.103+ runs on .NET 11 — e.g. `0.103.3551.0` references `System.Runtime 11.0.0.0`):
the references only fix the API surface the code compiles against.

Because referencing a .NET 11 PowerToys 0.103+ install directly from a
`net10.0-windows` project triggers `MSB3277`/`CS1705` version-conflict errors
at compile time, all three `.csproj` files (plus `scripts/pack-release.ps1`,
`build/build-installer.ps1`, and `scripts/deploy-local.ps1`'s build step) now
default to `build/PowerToysRefs`. The resulting `net10.0-windows` plugin DLL
loads cleanly in both .NET 10 (0.100–0.102) and .NET 11 (0.103+) hosts.

The trade-off is that host API changes after 0.97.0 are not detected by CI —
refresh these DLLs (from a .NET 10 PowerToys install, or alongside a future
target-framework bump to `net11.0-windows`), update the table above, and
re-run the full test suite whenever the plugin starts using newer host APIs
or a PowerToys release notes a breaking plugin-API change.
