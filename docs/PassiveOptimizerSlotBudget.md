# Opti predictive slot budget — source-only experiment

**Goal:** keep useful work running while Opti waits for observed spare capacity
before spending its own CPU, memory or storage bandwidth. No new process
priority rules, forced working-set trimming, SSD paging trick, global timer
adjustment, driver or kernel code. No guaranteed FPS improvement.

## Mechanism and limits

- Existing QuietOwnWorkBudget already decides foreground eligibility, cancellation
  and drain ownership. The new predictor only decides whether a *short* optional
  Opti chunk can use the next interval. Mandatory sampling and explicit user
  work are not subject to this gate. No new polling, persistence, modes or queue.
- Use three same-owner accepted 5-second observations, with precise sequence/clock
  checks (4–6 s adjacent; newest age at most 5 s). CPU, commit, available RAM,
  disk queue and active read/write latency must be known, valid and finite.
  A genuinely zero-operation slot contributes no active latency risk internally;
  that is not an exported zero latency. Active I/O with unknown latency defers.
- Predict adverse direction using the last measured value plus bounded EWMA
  of inter-slot deltas. There are separate conservative compute vs disk
  envelopes and three-slot hysteresis. Unknown/gaps/drift reset eligibility.
  Thresholds are experimental, not claims about individual hardware saturation.
- The standalone runner invokes at most one voluntary bounded own callback
  (250 ms), cancels on accepted pressure or expiry, discards late results, and
  keeps its lease until the callback really returns. One attempt per accepted
  sequence, including setup failure; no catch-up grants. Clock frequency is pinned,
  and provider failure/regression retires this evidence domain. No forced process stop.
  The callback must not hide active work after returning. No indefinite backlog,
  forced overdue work, or automatic retries. Full seconds-long WMI/security/
  hardware collectors **must not** be wrapped in this 250 ms path.
- The historical three-slot overload returns only a pure admission snapshot.
  It cannot grant a callback lease or authenticate the provided samples.
  The production integration must project actual accepted exact local
  MonitoringTimingLedger entries (same ReadDomain, Completed state, actual
  read bracket, correct timing/coverage), not trust arbitrary input/means.
  Existing QuietOwnWorkBudget still owns real admission, foreground guard and
  actual drain. The newest sample may already be stale when the 5-minute
  window finishes: defer honestly. This source is **not wired** to production.

A possible first use is to defer optional periodic report serialization or
expensive analytics while RustDesk/OBS/Chrome/game pressure rises, then perform
bounded cooperative portions during observed slack. It reduces Opti's own
contention only if the task actually costs resources; it does not allocate
GPU/CPU capacity to another process. Qualification needs actual same-owner
process-time deltas (CPU-ms/s), actual completion/defer/cancel counts, I/O
transfer deltas (not physical disk activity), protected workload quality,
same comparable scene/power and verified frame evidence if available.
Moving work cannot be credited as a reduction unless the entire comparable
work interval, including deferred completion, is considered.

## Existing external action trial — no new setter authority

A second source-only contract models one existing reviewed Game Mode setting
or one exact previously unassigned single-game GPU preference. These settings
can change actual Windows resource selection behavior (Game Mode globally,
GPU preference for that executable), but exact game use/effect is not assured.
It admits review only when current existing catalog route, explicit local
consent, preserved intent, fresh canonical original state, one exact target,
no conflict and known protected workload all hold. For GPU the prior choice
must be absent. It never writes; current Opti consent/readback/journal remain
the actual action route. Existing options selected from a compatible batch
must be evaluated independently, not blindly added together.

The sealed, single-claim comparison scope binds one action and owner by local
reference identity. Before and after windows must have exact 5-second cadence,
matching clock frequency, plausible lengths and bounded 10-second recency at
review/resolution respectively. The before window ends before the distinct after
window starts; application occurs after review and before the after window.
Review→apply and apply→after-start gaps are each bounded to 300 seconds.
Foreign-scope copies, stale, overlapping or replayed receipts cannot support a keep
recommendation. Same-scope record copies are not native custody: this contract
does not independently authenticate real observations.
The one-owner terminal decision requires exact owned journal/readback and
restorability without drift, then comparable same-scene/power time slots and
protected-quality coverage. A measured protected degradation proposes rollback
of Opti's own change even if frame capture is unavailable; an observed frame
benefit additionally requires qualified before/after target frames. Missing
coverage is SettingsOnly, not improvement. The numerical noise floors are
experimental and do not establish causal/statistical proof. No forced game
restart, automatic external mutation or actual rollback is provided. Production
would require the existing ownership and rollback guard again at dispatch.
The operator does not have to run a mandatory manual A/B test: these comparisons
can be observational when the same qualified scene occurs, otherwise remain unknown.

## Primary sources and comparison

- [Microsoft Windows Quality of Service](https://learn.microsoft.com/en-us/windows/win32/procthread/quality-of-service):
  scheduling hint and power behavior, not a guaranteed foreground gain.
- [Windows GetProcessTimes](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocesstimes):
  user/kernel CPU accounting; multiple parallel threads can accumulate more CPU time than wall time.
- [Windows GetProcessIoCounters](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-getprocessiocounters):
  process I/O accounting, not an SSD-specific physical-latency measurement.
- [Microsoft managed cooperative cancellation](https://learn.microsoft.com/en-us/dotnet/standard/threading/cancellation-in-managed-threads):
  cancellation must be honored by the actual owned operation.
- [Process Governor](https://github.com/lowleveldesign/process-governor):
  enforcement via job limits/services differs from voluntary own-work admission.
- [SystemXFiles Process Governor](https://github.com/SystemXFiles/process-governor):
  GPLv3 priority/affinity rules; no implementation copied or redistributed.

These are API/design references, not evidence that an action increases FPS
on a particular computer. New code is original. Synthetic source tests are
not native Windows, production activation or actual workload effect proof.
