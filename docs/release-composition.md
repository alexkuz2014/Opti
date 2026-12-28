# Win-x64 release composition: private review evidence

This is an inventory tool for maintainers, not a publisher, distribution package, signature verifier, or license approval. The workflows and releases are unchanged. The ordinary and DEV builds have different privacy properties; the DEV executable is intentionally not an input and does not belong in ordinary distribution.

## Produce a local candidate inventory

From the repository root, run Python 3.10+ and use a **new** output directory:

```text
python build/release-composition.py --app path/to/Opti.exe --cli path/to/opti-cli.exe --nuget-cache path/to/restored/packages --out path/to/new-local-review
python -B -m unittest discover -s tests/release -p test_release_composition.py
```

The cache can be a NuGet global-packages directory or a flat directory of exact `.nupkg` files. Use independently trusted package inputs, such as the cache from the exact candidate's verified restore. This tool does not contact feeds or authenticate publishers. Never execute an EXE to get this inventory. The tool reads a bounded .NET 10 single-file v6.0 manifest plus two embedded metadata JSON files; it does not extract code or copy executables. It records SHA-256 for the two inputs and exact available package archives and legal files. The archive's `.nuspec` identity must match the name and version named by the executable.

- `review.json`: artifact versions and SHA-256 fingerprints, actual manifest file paths, candidate attribution from embedded `.deps.json`, runtime framework versions from embedded `.runtimeconfig.json`, known Windows license exceptions, unmatched/ambiguous file names, exact NuGet declarations, and outstanding review. A matched name is **not** per-file provenance. The native PE app host and any other non-manifest content do not acquire a verified package owner by inference. The embedded package graph also includes dependency components without a file directly listed for them; it is not an exhaustive map of shipped bytes.
- `composition.cdx.json`: CycloneDX 1.5 inventory for the two artifacts and their **declared** NuGet/runtime packages. Package license expressions are upstream package declarations, not concluded license rights. Use it with the companion review, not as the only evidence.
- `notices/`: verbatim candidate texts found in the exact local archives, including nested files named by the manifest. Missing evidence is reported, not replaced with a generic MIT or Apache text. A text called NOTICE does not prove complete licensing terms. The upstream copyright and NOTICE belong with the component, not with a machine-local path.

Default exit 0 means the private report was written, not that distribution is approved. `--require-cleared` always returns 2 with current evidence: this tool does not grant legal approval. Invalid inputs return 1, and an existing destination is never reused. Do not feed this command into a publishing workflow as a substitute for review.

## Observed public 2.1.0, not a cleared candidate

The [2.1.0 release](https://github.com/alexkuz2014/Opti/releases/tag/v2.1.0) is at source commit [6a133551](https://github.com/alexkuz2014/Opti/commit/6a13355168f3c3da783aaff7a50ea479ddaf579d). Static examination of the downloaded GUI and CLI gave this baseline:

| Evidence | GUI | CLI |
|---|---:|---:|
| Single-file manifest entries | 279 | 216 |
| Ordinary packages in embedded dependency graph | 23 | 24 |
| Runtime packs | Core 10.0.16, Windows Desktop 10.0.16 | Core 10.0.16 |
| Paths with no unique mapping from the embedded dependency graph | 19 | 7 |

The union has 25 ordinary package identities, plus the two runtime pack identities. The GUI graph includes CommunityToolkit.Mvvm; the CLI adds System.CodeDom and System.Diagnostics.EventLog. SQLitePCLRaw.lib.e_sqlite3 2.1.14 declares the native `e_sqlite3.dll` in both graphs. Seven architecture-specific native paths in each executable matched bytes from [TraceEvent 3.1.16](https://www.nuget.org/packages/Microsoft.Diagnostics.Tracing.TraceEvent/3.1.16) in a separate static comparison; 12 additional GUI paths matched Russian satellites from the 10.0.16 Windows Desktop runtime archive. The composer intentionally keeps these paths in its unmatched report because that report maps names from the embedded dependency graph only. Matching bytes to a NuGet package does not resolve its licensing terms or prove the release build inputs. The host can be supplied by a separate SDK pack, but its selected version and bytes need build evidence, not inference from the Core runtime version. The versioned [Core runtime](https://www.nuget.org/packages/Microsoft.NETCore.App.Runtime.win-x64/10.0.16) and [Windows Desktop runtime](https://www.nuget.org/packages/Microsoft.WindowsDesktop.App.Runtime.win-x64/10.0.16) packages are useful primary sources.

Of the 27 graph packages checked, 18 did not carry an obvious full license text in the exact archive, although some did carry notices. Missing texts are review items, not evidence that the publisher's documented license does not apply. The earlier root `THIRD-PARTY-NOTICES.md` is a summary, not the package's complete evidence. Package-level MIT declarations and the supplied MIT text do not settle per-binary Windows terms. Keep the following distinct:

- Microsoft describes the [Windows .NET license mapping](https://github.com/dotnet/core/blob/main/license-information-windows.md), including special terms for Windows single-file components and certain WPF DLLs. That mapping identifies `PresentationNative_cor3.dll`, `vcruntime140_cor3.dll` and `wpfgfx_cor3.dll` under the [.NET Library License](https://dotnet.microsoft.com/en-us/dotnet_library_license.htm), and `D3DCompiler_47_cor3.dll` under the [Windows SDK license](https://learn.microsoft.com/legal/windows-sdk/license); these files are present in the 2.1.0 GUI. Confirm the exact approved redistribution terms, required texts/notices and handling of end-user terms separately. There is no claim of license compliance here.
- Microsoft describes its [runtime distribution materials](https://github.com/dotnet/runtime/blob/main/docs/project/licensing-assets.md). Preserve version-matched full license and third-party notice texts, including notices obtained from an authoritative upstream source when not present in the archive. Keep the [Apache-2.0 redistribution requirements](https://www.apache.org/licenses/LICENSE-2.0) in scope for the exact SQLitePCLRaw packages. The [SQLite public-domain statement](https://www.sqlite.org/copyright.html) covers original SQLite, not automatically a wrapper or additions in a particular distributed native build.
- Project-level license and redistribution authority for Opti are separate, owner-reviewed decisions. Do not create a new project license or substitute a notice summary for those decisions.

## Before any future promotion

Reconcile every signed executable hash, path and actual publish input against one isolated, approved build. Keep the exact SDK, selected apphost pack, dependency graph, and any extra platform assets. Require a reviewed mapping for every native/helper file and license exception, and finish the exact text/notice set before giving a distribution package any approval label. Keep the inventory with reviewer decisions, check the exact signed output again after signing, and do not silently replace any previous release. Never add diagnostics or unrestricted machine data to release evidence.
