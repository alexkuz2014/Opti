# Private SCD folder staging — build preparation, not a release

Opti currently distributes the independently qualified framework-dependent Windows x64 package. It still needs the official supported .NET Desktop Runtime 10 x64. There is **no qualified self-contained package** yet. Do not replace the existing stable package, automatic release workflows or the source-only RuntimeBootstrapper with this staging tool.

## Why a complete folder

A complete self-contained folder avoids using single-file extraction as the runtime dependency strategy. The existing legacy developer publish scripts use single-file configuration and flatten the published EXE into `artifacts/`; merely changing `PublishSingleFile` would discard the other required files. Windows serviceability and all redistribution obligations still apply. Microsoft explains [folder publishing](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-publish), [deployment modes](https://learn.microsoft.com/en-us/dotnet/core/deploying/), [single-file extraction behavior](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/) and [self-contained runtime servicing](https://learn.microsoft.com/en-us/dotnet/core/versions/lts-current). Folder deployment may reduce bundle extraction/startup overhead; no startup time, memory, or game improvement is claimed until measured.

## Build and stage in a fresh private workspace

These are **future build commands**, not an action already executed, not a runtime installation guide and not public release authorization. Use a reviewed exact clean source, SDK and runtime pack version. Acquire and independently validate the complete NuGet inputs and licenses through the separately approved signed-package qualification. No network or installer action occurs in `scd-folder-candidate.py`. The commands below assume the offline restore configuration and cache have already been independently prepared. `--configfile` must refer to the reviewed offline sources; don't silently retry with external feeds. Use three distinct fresh artifact roots, no mixed ordinary/DEV `obj` or output tree.

```powershell
# Example in a clean source checkout; set $Work and $LocalNugetConfig to own, fresh private locations.
# Runtime pack patch is illustrative exact pin for a separately reviewed build, not a floating-current assertion.
$common = @('-r','win-x64','-p:Configuration=Release','-p:SelfContained=true','-p:PublishSingleFile=false',
    '-p:PublishTrimmed=false','-p:EnableCompressionInSingleFile=false',
    '-p:IncludeAllContentForSelfExtract=false','-p:DebugType=none','-p:DebugSymbols=false',
    '-p:RuntimeFrameworkVersion=10.0.16','-p:OptiIncludeExperimentalCapture=false')
foreach ($variant in 'ordinary','dev','cli') {
    $project = if ($variant -eq 'cli') { 'src/Opti.Cli/Opti.Cli.csproj' } else { 'src/Opti.App/Opti.App.csproj' }
    $isDev = if ($variant -eq 'dev') { 'true' } else { 'false' }
    $build = Join-Path $Work "build-$variant"
    $output = Join-Path $Work "publish-$variant"
    if ((Test-Path $build) -or (Test-Path $output)) { throw 'Use an isolated fresh output root' }
    # ArtifactsPath is propagated consistently to restore and publish; split roots by variant.
    dotnet restore $project @common "-p:ArtifactsPath=$build" "-p:DevBuild=$isDev" --configfile $LocalNugetConfig
    if ($LASTEXITCODE -ne 0) { throw 'Offline restore failed' }
    dotnet publish $project -c Release @common "-p:ArtifactsPath=$build" "-p:DevBuild=$isDev" --no-restore -o $output
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
}
$commit = (git rev-parse HEAD).Trim()
$tree = (git rev-parse 'HEAD^{tree}').Trim()
$sdk = (dotnet --version).Trim()
python -B build/scd-folder-candidate.py --ordinary (Join-Path $Work publish-ordinary) `
    --dev (Join-Path $Work publish-dev) --cli (Join-Path $Work publish-cli) `
    --stage (Join-Path $Work static-stage) --source-commit $commit --source-tree $tree --version 2.4.0 --sdk $sdk
if ($LASTEXITCODE -ne 0) { throw 'Static staging rejected the candidate' }
```

The stage contains three **separate complete folders**, `ordinary/Opti.exe`, `dev/Opti.Dev.exe`, and `cli/opti-cli.exe`, with every accepted runtime/native/managed/satellite dependency alongside its executable. Only the DEV **apphost** filename is changed while copying; `Opti.dll`, `.runtimeconfig.json`, `.deps.json` and managed assembly identity are untouched. This is compatible with the [apphost's embedded managed DLL filename semantics](https://github.com/dotnet/runtime/blob/main/src/native/corehost/apphost/apphost.c); the existing DEV report path checks exact `Opti.Dev.exe`, so a variant-directory name alone is not sufficient. No product binary is launched and this tool does not sign or verify the vendor packages.

## Static gate and limits

The tool requires caller-owned, quiescent, fresh output trees and an absent destination with ordinary directory ancestors. No output is flattened, overwritten or automatically removed. It checks .NET 10 SCD included framework declarations, exact runtime-pack target/RID/core/desktop ownership, expected native x64 PE markers and unbundled apphost marker, required dependency members, known ru/en satellites, non-identical ordinary/DEV managed entry hashes, and consistency of variant versions/runtime patch. Unexpected/unowned files, reparse links/hardlinks, unsafe or case-colliding Windows names, missing deps, FDD configs, single-file bundles, and non-binary dependency assets fail closed. Every accepted source leaf and staged copy is hashed and re-read. Source identity is explicitly a **caller claim**, not attested build provenance. Source and file stability checks are a same-process static snapshot of trusted owned inputs, not race-proof Windows ACL/launch custody. A candidate that encounters unexpected genuine SDK output must be independently inspected; do not broaden the allowlist based on guesses.

A successful `STATIC-REVIEW.json` contains only member-relative names/hashes, static package identities, source-claim hashes and explicit false native/trust/rights/publication flags. It is not a distributable ZIP, nor `scd-clean-host-contract.py`'s proof receipt or a release authorization. If a copy fails, any newly created stage is incomplete and has no receipt. Inspect it and discard only that own stage manually. Do not launch an incomplete candidate.

The existing [clean-host contract](scd-clean-host-qualification.md) remains mandatory: genuine isolated Windows without existing runtime, exact independently bound FDD negative controls and SCD positive launch, normal UAC and protected source/path custody, DEV/ordinary report distinction and all hard-off safety paths; authentic source and actual exact package and native leaf identities, verified NuGet signatures and per-member rights/notices. The `build/stable-metadata` PE reader should independently confirm actual ordinary/DEV build flags, source revision and experimental-capture gates on the real managed assemblies. No redistribution/installation or public upload is approved by static checks.

The local portable tests execute the actual staging command on explicitly synthetic folder trees and verify copy/hash preservation and negative cases. They do not execute Windows binaries. The SDK environment used here contains WindowsDesktop reference assemblies but not authenticated win-x64 runtime packs/apphost, so the real SCD publish/native no-runtime qualification was not attempted. Existing stable release and workflows are unchanged.
