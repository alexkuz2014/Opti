# Game Mode inline consent: qualification protocol (not enabled)

Current exact Brain flow has one consent for observation and one for the entire reviewed
settings batch. The proposed next route removes only the duplicate modal after a future
inline consent on a sole Game Mode row. Existing `ApplyCommand` still requires its
modal. `PrepareGameModeInlineConsent` explicitly reads the fresh current selection;
its immutable presentation result has no executor, no durable authority and no caller
can use it to bypass the existing confirmation. No background binding invokes it.

## Native prerequisite (not run)

A separate expressly authorized disposable Windows fixture, not a user PC, must first
verify exact original `HKCU\Software\Microsoft\GameBar\AutoGameModeEnabled` existing
parent and *explicit REG_DWORD 0*. Read unavailable, parent absent, value absent,
opaque type, nonzero value or ambiguity means typed UNAVAILABLE, zero writes. Never
create missing parent, prime 0, reset/normalize existing values, or repeat to get a
positive result. Inspect the fixture's exact own user context and absence of conflicting
work; do not act on another user/account/process. This is a global per-user Windows
setting, not a game-specific action or FPS proof.

Only after separately authorized fixture gating, exercise the existing real production
backend/sole canonical GameModeOnFix route (not a synthetic setter). Bind exact original
read, reviewed owner, profile, selection, time/provider and journal. Apply 0→1 with
existing guarded write and independent exact REG_DWORD 1 readback; retain journal
session and change receipt. Restore 1→0 only when same exact journal custody and
live after-value still match, then independent exact REG_DWORD 0 readback. Unexpected
external drift, failed/unknown read or incomplete custody requires typed review and
no blind overwrite/retry. Do not delete the parent or any sibling value. Keep isolated
hosted evidence bounded to fixed result codes; no raw registry inventory, host/user
identifiers, or screenshots. This is best-effort value compare/readback, not atomic CAS
or crash-durability proof. Actual isolated cleanup/restore uncertainty is a failure.

## Future product acceptance, separate from this source-only preview

- A single final consent on the immutable displayed exact scope, transition, global
  setting meaning, rollback and performance-unknown text. No prior generic approval.
- Revalidate exact owner, current page, selection, provider/clock, current profile,
  receipt age, exclusions, recovery, pending restart/stability and live value. Observed
  round trips retire consent. New/different rows do not inherit consent. Never persist
  reusable permission or set AutoMode for this route.
- Only then enter the existing guarded Apply core; one-use exact adaptive approval,
  durable pending journal, independent readback/recheck, same failure and rollback
  behavior. Failed/unverified or interrupted outcome leads to History, never retry.
- GPU, combined Windowed/VRR, display refresh, power/thermal and third-party settings
  retain ordinary explicit review; do not shrink a mixed batch automatically. Intentional
  existing settings and exclusions remain preserved, no changes during plain observation.
- Route tests through actual Home→Strategy: exact sole eligible state vs both/mixed,
  deselection, expiry, provider/owner/page/selection drift, declined consent, no readback,
  stale journal, rollback and persistence. Managed fixtures are not native Windows proof.

Microsoft references: [Registry Value Types](https://learn.microsoft.com/en-us/windows/win32/sysinfo/registry-value-types),
[RegOpenKeyExW](https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-regopenkeyexw),
[RegQueryValueExW](https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-regqueryvalueexw).

## Isolated test-only witness implementation

`WindowsBrainGameModeWitnessTests.OptInExactExistingGameModeApplyReadbackRestore`
implements only the native prerequisite above (not full Brain UI/automatic application).
The ordinary and DEV suites have no gate enabled; they must never produce its native
marker. A future separately authorized single hosted Windows x64 job at the exact test
head must run only this selected fact, with `OPTI_HOSTED_GAMEMODE_WITNESS=1`, repository
identity fixed, all other `OPTI_*=1` opt-ins absent, and a disposable runner's own
isolated current-user profile/snapshot with no concurrent test or workload changing it.
No user PC, persistent/self-hosted profile, parent creation, seeding or repeat to turn
absence into success. The fixture brackets each production backend observation by the
same independently held existing key. It calls real `GameModeOnFix` via `ApplyService`
and `RollbackService.RollbackRecords`, with a one-target adapter and exactly one
journal record, no system restore point. The journal is in memory; no durability or
crash-recovery claim. It records exact intent before write. A completed positive
witness has independently confirmed 0 -> 1 -> 0 and the same exact retired journal row.
On any failure, finally attempts one safe restore only while unchanged live 1 and exact
active journal custody from a successfully confirmed write still hold; no retry after
an attempted restore, ambiguity or drift. A failed cleanup remains failure even if
other assertions passed. Dispose the isolated runner at the end; never repair or
normalize a different state. External concurrent same-value writes cannot be
excluded atomically, so this is not CAS or permission for arbitrary targets.

Future CI must verify the exact owning passing TRX row and **one** exact fixed marker:
`OPTI_HOSTED_GAMEMODE_V1=PASS;original:0;applyWrites:1;readback:1;restoreWrites:1;restored:0;journalRows:1;retired:1;cleanup:1;productionWriter:1;heldReadback:1;cas:0;fps:0;durability:0`.
The only accepted typed absence markers have `writes:0` and one of `reason:parent-unreadable`,
`reason:parent-unavailable`, `reason:original-not-confirmed-off`. Unavailable is not
native positive proof. Any FAIL marker, zero/multiple markers, unexpected test result,
failed cleanup or unrecognized output is failure; no rerun. Keep only the bounded
summary in the job (no raw TRX/log/registry/user data artifacts). This setting-value
proof, even positive, does not establish a performance effect or exercise the future
inline consent route; that still needs separate product review and route tests.
