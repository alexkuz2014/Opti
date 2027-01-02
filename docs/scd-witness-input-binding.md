# Folder SCD witness-input binding (private source-only)

The existing [static staging tool](scd-private-folder-staging.md) proves only the
shape and bytes of separate folder outputs. The historical [clean-host contract](scd-clean-host-qualification.md)
was designed for **bundled executable** candidates and accepts four distinct
FDD/SCD EXE hashes. Those are not adequate identities for a self-contained
**folder**: ordinary `Opti.exe` and renamed `Opti.Dev.exe` can contain the same
apphost image and both refer to `Opti.dll`, while their managed entry DLLs differ.
Do not change the apphost bytes simply to make the old hash rule pass.

`build/scd-witness-inputs.py` is the next, offline, **read-only input binder**.
It bridges the real static stage and independently reviewed exact FDD, SCD and
runtime-pack inputs to `opti.scd.clean-host-folder-pins.v2` (a new input schema,
not a supported native receipt). It leaves the original v1 bundle contract,
FDD release workflows, version, runtime bootstrapper and product safety gates
unchanged. It does not publish or build archives, retain artifacts, execute any
PE, extract ZIP files, install a runtime, access network resources or decide rights.

## Exact local inputs for a future approved qualification

Provide caller-owned, quiescent files, in distinct private directories. Do not
use a user computer, live logs, raw reports or downloaded unreviewed executables.

- The completed folder stage with exactly `ordinary/`, `dev/`, `cli/` and
  `STATIC-REVIEW.json` from the existing static staging step. The stage must not
  contain a pending receipt or extra material.
- An independently prepared SCD ZIP whose **only** leaves are the exact three
  staged folder trees (`ordinary/Opti.exe`, `dev/Opti.Dev.exe`, and
  `cli/opti-cli.exe` plus every respective dependency). There is no implicit
  flattening, filename rewrite or generated ZIP by the binder. The ZIP is a
  private witness input, not a distributable package. If a separate release tool
  later adds reviewed notices, build its own separately reviewed and pinned
  package contract; this exact witness binder intentionally rejects extra files.
- The exact **same-source** reviewed FDD negative-control ZIP with the existing
  stable producer's root documents, `licenses/` materials, notice manifest,
  checksums, and `Opti.exe`/`Opti.Dev.exe`. Two arbitrary files called Opti are
  not sufficient; the structural binder still cannot authenticate same-source
  provenance, and a real fixture must independently verify it.
- A dedicated directory with exactly three local NuGet archives from the selected
  common runtime patch; names are the lower-case package IDs and exact version:
  `microsoft.netcore.app.runtime.win-x64.<patch>.nupkg`,
  `microsoft.windowsdesktop.app.runtime.win-x64.<patch>.nupkg`, and
  `microsoft.netcore.app.host.win-x64.<patch>.nupkg`. Actual patch is derived
  from the pinned stage; no latest-version lookup or automatic fallback.
- A directory with seven opaque, already independently reviewed evidence records:
  `fdd.source-review.json`, and `core.signature-review.json`,
  `core.rights-review.json`, `desktop.signature-review.json`,
  `desktop.rights-review.json`, `apphost.signature-review.json`,
  `apphost.rights-review.json`. The binder sees bytes only. Reviewers must
  authenticate records themselves; even fabricated but hash-matched record
  bytes cannot establish trust. Keep originals local and omit PII/raw logs.
- One separately reviewed JSON file with **actual exact digest values**, no
  placeholders in a real run. Its structural shape:

```text
schema: "opti.scd.witness-review-inputs.v1"
source: {commit, tree, version, sdk, rid="win-x64"}
stageReceiptSha256: exact stage STATIC-REVIEW.json hash
scdPackageSha256: exact SCD ZIP hash
fddPackageSha256: exact same-source FDD ZIP hash
fddMembers: {"relative/name": {bytes: positive integer, sha256: lowercase SHA-256}, ...}
fddSourceReviewSha256: exact digest of fdd.source-review.json
runtimePacks:
  core: {sha256, signatureReviewSha256, rightsReviewSha256}
  desktop: {sha256, signatureReviewSha256, rightsReviewSha256}
  apphost: {sha256, signatureReviewSha256, rightsReviewSha256}
```

This is not a new output builder. The future operator independently collects the
source/package/evidence pins and reviews them before running the following local
read-only check. Example invocation (not a command already executed on a real
Windows build):

```powershell
python -B build/scd-witness-inputs.py --review $ReviewPins `
    --stage $StaticStage --scd-zip $ScdZip --fdd-zip $FddZip `
    --packs-dir $PinnedRuntimeArchives --evidence-dir $ReviewedRecords
```

The checker streams all ZIP members and archives, refuses changed input hashes,
missing/extra output members, encrypted or unsupported ZIP entries, traversal,
links/reparse points, hardlinks, file-prefix and case collisions and malformed
metadata. It checks the FDD stable root/checksum/license-material inventory and
bundled apphost marker, rehashes each SCD staged file and its ZIP counterpart,
checks runtime pack `.nuspec` identity and common patch, and locates each
runtime-owned leaf byte-for-byte in the exact pinned runtime pack under its
native or .NET 10 asset path. The apphost pack's raw x64 image is pinned; it is
**not** proof that the transformed apphost came from that image. Non-runtime
third-party dependency bytes remain in the full stage/ZIP inventory and require
independent package provenance, signature and rights review. Actual future SDK
layout differences must be investigated, not resolved by relaxing checks or
silently dropping members. This is snapshot-style identity for owned quiescent
inputs; it is neither ACL custody nor an atomic proof against hostile replacement.

The exact returned `folderCleanHostInputPins` includes source, stage/ZIP hashes,
FDD negative EXE pins (ordinary/DEV), SCD EXE pins, SCD managed entry DLL hashes
and complete per-variant folder manifest digests (ordinary/DEV/CLI). The latter
are SHA-256 of compact, ASCII, key-sorted JSON mapping **all** relative folder
leaves to `{bytes,sha256}`. The GUI entry DLL hashes and three folder manifest
hashes must differ; identical ordinary/DEV apphost bytes are allowed. The old
bundle contract must reject this schema. A real separate folder-native witness
and CLI witness is still required. Output includes exact member inventory and
legal/signature-member digests, not legal text, review-record content, local
absolute paths, device identifiers, or raw logs. `signatureVerified`,
`rightsApproved`, `nativeProofAuthenticated`, `sourceIdentityAuthenticated`,
`retentionAllowed` and `releaseApproved` are always false.

## Actual signature/rights review still needed

Presence and SHA-256 of `.signature.p7s` establish only exact archive member
identity. For future separately authorized verification, Microsoft documents
[`dotnet nuget verify`](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-verify)
with a reviewed trust configuration; [.NET signed package verification](https://learn.microsoft.com/en-us/dotnet/core/tools/nuget-signed-package-verification)
requires valid code-signing and timestamp trust roots. Do not disable trust
checks, use an untrusted root exception or treat repository signature alone as
vendor provenance. Independently validate the exact signer/owner, revocation and
timestamp policy according to the accepted environment. No `dotnet nuget verify`
was executed here because exact authorized runtime archives are unavailable.
The [NuGet signed package reference](https://learn.microsoft.com/nuget/reference/signed-packages-reference)
explains the distinct integrity/authenticity purposes of author and repository
signatures. The exact license declarations and runtime member notices need an
actual per-member redistribution review, including external dependencies and
transformed apphost. Matching review-record digests grants no rights.

## Next native qualification, not run or authorized here

Follow the existing isolated native AMD64 Windows 11 no-runtime protocol
(complete pre/post absence, same-source FDD missing host/control before/after,
no install/network/system changes and actual held positive launch). For a
folder witness, also bind every staged/ZIP leaf and the selected canonical
folder/ancestry/owner/ACL before launching, hold the exact app process, verify
its loaded apphost and managed entry/runtime dependency locations and exact file
bytes within that same folder, separately qualify normal UAC and no extraction
fallback, and inspect startup-only ordinary/DEV metadata and receipt behavior.
Use separate fresh snapshots, not a host with SDK removed ad hoc. The CLI needs
its own exact folder run (`version --offline` and controlled synthetic demo), no
GUI-only evidence substitution. Review runtime resolution environment and exact
source revision/assembly gates independently. Preserve only bounded sanitized
witness receipts, and do not claim no-runtime startup until genuine executed
qualification succeeds. Neither folder v2 pin shape nor the bundle v1 receipt
validator authenticates a real run. Any native fixture, package build, artifact
retention or public release requires separate scope and review.

Microsoft references: [.NET publishing and deployment modes](https://learn.microsoft.com/en-us/dotnet/core/deploying/),
[deploy with CLI](https://learn.microsoft.com/en-us/dotnet/core/deploying/deploy-with-cli),
[apphost and DLL execution](https://learn.microsoft.com/en-us/dotnet/core/packages).
The ordinary/DEV apphost embedded managed name remains the product's exact
actual SDK behavior; this binder intentionally authenticates no transformation.

Portable tests execute the actual CLI with synthetic shapes only. The previous
stage and v1 contract tests remain unchanged. No real runtime packs, Windows
host, signature verification, package creation or public release were exercised.
