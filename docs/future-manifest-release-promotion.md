# Future release manifest promotion — source design, no activation

## What the actual 2.4.0 release taught us

Opti 2.4.0 is already published at exact tested tag `62f8dcfa…`, release
`502275590`, archive SHA-256 `82e667037822711ed57ed63631e1133230cdc219cd432b8b708678e77cf93923`.
The recovery workflow completed successfully in run `52510846068` with actual
public direct GET byte checks for the original ZIP, receipt and checksum.
Do not rerun or alter this release, tag, manifests, prior workflows or failed runs.

The sequence exposed three concrete failure modes which a reusable workflow
should address directly:

1. Merged PR association arrays can disappear in a historical workflow-run REST
   response. Both actual successful candidate runs returned `pull_requests: []`
   after merge. Keep exact run/head/branch/workflow/repository/attempt, the actual
   PR and commit-to-PR association, exact merge ancestry/tree and immutable
   retained artifact evidence. Reject missing/null/wrong nonempty data; a safely
   handled empty array does not authorize an arbitrary release.
2. Anonymous historical log GET returned HTTP 403 even for the public repo.
   Actual read-only qualification run `52508307102` proved authorized `Actions: read`
   `GITHUB_TOKEN` request can succeed. Use documented authenticated API GET and
   never print token, redirected signed URL, raw logs or credential-bearing error.
   PowerShell strips the Authorization header on redirects by default; do not
   opt into preservation or insecure redirects. Current user release approval
   must be explicit each time; do not reuse the historical 2.4.0 owner-dispatch
   as a permission for another release.
3. Existing draft recovery succeeded after the original upload workflow refused
   an ambiguous asset list. The exact cause at that original instant was not
   determined. The successful recovery validated both the nested release `assets`
   array and the raw REST JSON array parsed with `ConvertFrom-Json -NoEnumerate`;
   used literal exact names/IDs/digests/sizes and public/draft binary reads, not
   metadata alone. PowerShell converts ISO timestamps to typed DateTime in
   current versions; compare normalized `DateTimeOffset`, not string equality.

## One reusable future flow

Propose a new separately reviewed workflow, not an edit to any historical
promoter. Its schema and scripts should be version-independent but its authority
must be bound to exact current immutable evidence. Install the trusted workflow
on the reviewed default branch **before** any manifest trigger is added. A
subsequent deliberate authorized push adds exactly one new
`.github/release-manifests/v<version>.json`; no edits/replays of old manifests.
A normal configured owner approval (e.g. verified authorized owner actor through
an approved repository connection or protected environment) is required for
that release scope. Do not infer identity merely from a commit author string,
free-form issue comment or untrusted manifest text. Reject unknown actors and
new permission denials; do not bypass protections. Do not add a credential,
PAT or admin scope simply to avoid a legitimate owner approval.

### Manifest fields

| Binding | Requirement |
|---|---|
| Schema and intent | Strict JSON exact fields; version/tag/name and explicit candidate disposition (`stable` vs `prerelease`), requested audience, no update-channel change. |
| Source | Repository ID, reviewed owner, exact source commit and tree, original base, actual reviewed PR, merge commit and ancestry; checked-out trusted workflow bytes. |
| Evidence | Exact successful required CI run IDs, attempt, workflow IDs and expected jobs; exact approved immutable retained artifact ID, SHA-256, byte count and expiry. |
| Payload | Original ZIP name, exact SHA-256 and length, ordinary/DEV executable hashes, notice and typed source receipt digests. No rebuild during promotion. |
| Rights | Exact owner-approved audience and package rights disposition, notice manifest hash, independent review digest; no blanket relicensing claim. |
| Action | Create-only absent tag/release; exact target. One approved release, no implicit overwrite/delete/retry or auto-update activation. |

Validate manifest path/name, exact semantics, schema, uniqueness, all numeric/hash
formats and source/CI evidence using the actual GitHub API and local Git objects.
Reject extra/duplicated fields, mutable branch-only identity, ref races, unknown
coverage or absent artifact/review. Require `event=push`, exact default branch,
same repo/sender/current run/actor/attempt, non-forced push, exact parent/current
main and manifest-only addition. The actor/owner check must be verified for the
actual connection; a normal GitHub `GITHUB_TOKEN` event cannot be substituted for
an authorized user push. A new review is required for a different connection,
audience, package or release scope.

### Separate evidence and mutation stages

1. **Read-only qualification:** current trusted workflow and all source/evidence,
   exact rights, genuine actor/run, artifact still retained, exact no-conflict tag
   and release state. Download original bytes with `Actions: read`; rehash outer
   and inner, verify receipts, notices and variant metadata against reviewed
   candidate source. Entire artifact graph fixed; no new build. No `contents: write`
   permission in this job. Produce only sanitized typed proof with exact digests;
   never preserve raw historical logs just to authorize a later action.
2. **Publication:** new independent job with least `contents: write` and
   `actions: read` only, authorized exact evidence from the successful preceding
   job, re-check current main/actor/audience and conflict state immediately before
   mutation. Shared per-tag concurrency; do not allow simultaneous manual and
   automated promotions of that tag. Create tag at tested commit and one draft,
   upload exact original files (ZIP, sanitized release receipt, checksums), verify
   actual draft bytes from authorized REST asset GET and strict raw array identity.
   Publish once after all checks, stable/latest only if specifically approved.
3. **Public verification:** download each direct public URL without bearer when
   public audience is approved, verify actual size/hash, receipt semantics and
   checksum lines. Confirm latest/by-tag/draft/prerelease actual API state. No
   rebuild, replacement, delete, tag move or repeat mutation on failure.
4. **Partial state:** if failure occurs before mutation, remain unmodified. If tag
   or draft exists, stop and inspect actual release ID, tag target and every asset
   identity. Never retry a create workflow against a partial draft. A separate
   explicitly authorized recovery may only read exact existing assets and publish
   that precise draft after matching all original pins and actual binary hashes.
   If publication occurred but post-verification failed, inspect public state and
   report honestly; never re-publish solely because a job reported failure.

### Acceptance before enabling future automation

- Offline parser/AST tests: malformed and duplicate manifest fields, wrong actor,
  cross-repository CI, expired runs/artifacts, false/missing permissions,
  wrong/empty/mismatched PR associations, raw JSON array shape, timestamp typing,
  duplicate/missing/wrong asset identity, receipt/checksum and hash mismatches.
- One actual isolated hosted **read-only** qualification with documented token
  permissions and exact artifact bytes. No writes in qualification; no live
  user data in logs. Source and tests independently reviewed before any run.
- Actual approved candidate proof and one release only. Verify genuine trigger
  and exact public binary readbacks. Do not start another version's workflow
  solely to test it; real public mutation requires owner authorization.
- Existing historical per-release workflows/refs untouched. Consolidation is a
  future source change, not cleanup of 2.4.0 history. Current public release is
  already verified and needs no additional execution.

Official API references: https://docs.github.com/en/rest/actions/workflow-jobs?apiVersion=2022-11-28,
https://docs.github.com/en/rest/releases/assets?apiVersion=2022-11-28 and
https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.utility/invoke-webrequest.

## Offline preflight implementation (no workflow activation)

`build/release-manifest-preflight.py MANIFEST OBSERVATION EXPECTED_MANIFEST_SHA256`
is a bounded, strict JSON shape and identity comparison. The expected hash must
be independently supplied from the reviewed manifest; it is not retrieved from
the observation. It validates public stable/numbered preview version-tag
identity, source/merge and independent PR-association pins, retained successful
job identities and chronological artifact metadata, exact package rights, and
three uniquely named archive/receipt/checksum assets. Historical empty CI PR
arrays require a separate exact association with a commit-to-PR receipt and
merge ancestry check. ISO dates with explicit offsets compare as UTC instants.

The normalized observation is deliberately **not** a raw GitHub response or a
signature. It is an offline comparison format for a future authenticated
qualification stage, which must collect and verify actual API/Git objects.
For create-only, any existing tag or release fails; for existing-draft recovery
and published verification, independent manifest pins identify the existing
release and all three assets, and the nested, raw-array and byte-readback
observations must match precisely. The latter readbacks are asserted data,
not computed file hashes. The tool does not open asset paths, read a token,
use networking, invoke Git, or publish anything. It cannot authenticate the
source of an observation, establish actual artifact bytes, verify actor
authority, or approve publication. Its only success is
`OFFLINE_CONSISTENCY_ONLY` with all four authority flags false. The manifest
must never be treated as authorization merely because this check succeeds.
