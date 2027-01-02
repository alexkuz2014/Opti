# Opti 2.4 — self-contained release readiness (source-only)

## Verified baseline and open gap

Published Opti 2.4.0 is a **framework-dependent** win-x64 package. It remains unsigned
and requires the official .NET Desktop Runtime 10 x64. The published tag is
`62f8dcfa644b9ff4553246d4d7a001e9e883c33e`, tested tree
`ed0456176d2667c519f58ecbe3f007ae6591b340`. The local source baseline
`9cc355472108b6a2d5ae2154238465e8361a668c` was independently matched to
all non-`.github` root trees of the published source. The existing stable FDD
candidate producer and its actual Windows retention remain unchanged.

The historical SCD inventory at local checkpoint `423cbc44da0db18b3c90031304345c3a122eea8d`
is not a current SCD restore, and the historical declared input graph at
`6a1310d8adc05a640d2d70ba773dbef7e1eb77ce` does not match the stable baseline:

| Source graph (`*.csproj`, `*.props`, `*.targets`, `Opti.sln`, `global.json`) | Count | SHA-256 of sorted `blob path` lines plus LF |
|---|---:|---|
| Historical SCD profile | 21 | `a60fc4a6a2c566cedfcc62a942fc9e26bc3debb64bde4b0d9896f720281093e2` |
| Stable non-workflow source | 22 | `eba1ace6a022a38102eb93db29be0e8fad76a5f57f274bb75c82a685221fc4da` |

Five differences were observed with local `git ls-tree -r -z`: `Directory.Build.props`,
`Directory.Build.targets`, `src/Opti.Measure/Opti.Measure.csproj`,
`src/Opti.Workflow/Opti.Workflow.csproj`, and a newly present
`build/stable-metadata/StableMetadata.csproj`. In particular, the stable measurement
project removed the old TraceEvent dependency. Do not copy the historical package
list or license conclusions by changing a version string. Re-restore an exact
current candidate and compare its actual package/member graph.

The dormant `experiments/RuntimeBootstrapper` remains source-only: its fixed vendor
metadata and contract tests do not prove a downloaded installer, valid signature,
protected extraction/staging, UAC, actual runtime resolution or a qualified launch.
Do not enable it, download an installer, or accept a license silently. The ordinary
FDD package and its release must not be changed by this experiment.

## New offline contract

`build/scd-clean-host-contract.py --pins <reviewed-pins.json> --receipt <receipt.json>`
checks **structure and exact pinned identity only**. See the synthetic example builder
in `tests/release/test_scd_clean_host_contract.py`. This tool does not produce actual
receipts, launch any process, inspect a host, or grant release or retention authority.
Its success result is `STRUCTURE_AND_PIN_MATCH_ONLY_NATIVE_PROOF_REVIEW_REQUIRED`,
with literal `nativeProofAuthenticated=false`, `retentionAllowed=false`, and
`releaseApproved=false`. A forged but well-formed JSON object is not authenticated
Windows evidence. Independent review must bind the actual runner, source, artifacts,
observations and receipt bytes. Keep synthetic fixtures out of any real witness input.

The contract deliberately requires more than a successful EXE exit:

- Independently reviewed source commit/tree, SDK/RID, package SHA-256 for each
  FDD/SCD package and separate ordinary/DEV executable hashes. No variant substitution.
- Two distinct fresh, isolated native AMD64 Windows 11 build 26200 snapshots,
  each on a reviewed supported edition. This is the first narrow positive fixture,
  not a general Windows support statement.
- Complete read-only pre/post runtime inventory: default registered host, all
  known global Core/Desktop frameworks, alternate roots, hostfxr and relevant
  resolution overrides must be absent. Unknown, incomplete, access-denied or
  network-connected observations do not qualify. No runtime installer or system
  runtime modification is permitted.
- Exact same-source FDD negative control before **and after** each SCD launch,
  with held-process exit observed and missing-runtime/host diagnostic. The accepted
  host error codes are `0x80008083` and `0x80008096`; a generic failure or timeout
  does not prove runtime absence. A host error code alone is not sufficient:
  the read-only inventory, no-app-entry evidence and independent same-snapshot
  execution are also required. The fixture may only suppress the stock apphost GUI
  for the negative control if using the supported `DOTNET_DISABLE_GUI_ERRORS`
  behavior; do not alter global environment settings.
- SCD actual owned process reaches its main window, closes normally, and produces
  no missing runtime prompt. All unsupported capture/automatic update/intervention
  paths remain disabled. Independently validate canonical non-reparse ancestors,
  protected extraction, owner/ACL, loaded exact bytes and normal UAC. A default
  temp directory, process name, or successful app exit is not extraction custody.
- DEV creates only the adjacent synthetic startup report and binds its digest;
  ordinary creates no DEV report. No raw user reports, machine IDs, registry paths,
  command lines or sensitive logs should be retained. Snapshot tokens are random
  per-test receipts, not derived from user/device identity.

References for the host controls (official sources):

- https://github.com/dotnet/runtime/blob/main/docs/design/features/host-error-codes.md
- https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-environment-variables
- https://learn.microsoft.com/en-us/dotnet/core/deploying/
- https://dotnet.microsoft.com/en-us/download/dotnet/10.0

## Required proof sequence — no step activated by this change

1. Independently identify a clean exact candidate and review SDK/runtime pin
   currency and OS compatibility. Restore separately for FDD/SCD and normal/DEV
   from authenticated, reviewed sources. Do not use shared outputs or assume the
   old historical `.nupkg` inventory still applies.
2. Inventory actual current SCD bundle members and exact runtime/compiler/native
   packages with hashes, package identities and signature verification (presence
   of `.signature.p7s` is not verification). Review exact runtime-member license
   mapping and every redistributed license/notice/term. Microsoft package metadata
   or MIT at package level does not establish rights for each bundled native leaf.
   Do not copy historical FDD/SCD rights or SQLite qualifications into a new release.
3. Build separate normal/DEV bundles only after approved scope, verify stable
   product metadata and hard-off capture/update/experimental controls. Bind exact
   package and EXE hashes. Package notices and check artifact infection/security
   scans as appropriate; no claim of signed executables without actual signature.
4. Obtain an authorized disposable Windows fixture with no preinstalled runtime;
   GitHub SDK-hosted CI alone does not establish absence. Follow the isolated
   before/after negative-control and positive SCD protocol above; separately
   prove normal UAC and protected extraction. Do not remove installed runtime on
   a user PC or rely on unsafe extraction fallback.
5. Retain the actual bounded evidence and exact artifacts privately only with
   separate authorization, validate the receipt contract, and independently
   authenticate the genuine execution. A successful native run does not grant
   public redistribution. Review exact package rights, release notes, and
   publication separately. Do not change the existing v2.4.0 tag or assets.

Until these hold, distribute the existing tested FDD archive with the official
runtime prerequisite; do not call it self-contained or promise no runtime prompt.
