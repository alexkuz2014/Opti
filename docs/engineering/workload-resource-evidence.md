# Workload resource evidence: separate read-only observation

## Contract and scope

`Opti.Native.WorkloadResourceNative.ReadWindowAsync(osBuild, osRevision, token)` is an
**optional** Windows provider. The follow-up candidate invokes it only from an accepted, consented Brain observation when covered system evidence justifies a current CPU/memory/I/O question. It does not run from ordinary quick/background monitoring, startup or report export.
It is not Game Reserve activation, process management or an FPS benchmark. It returns
only a fixed five-class `WorkloadResourceEvidence`; the names are exact executable
basename matches for Chrome, RustDesk, OBS (32/64), Steam (including Steam web helper) and
Spotify. A match is not application authenticity, foreground state, workload role,
ownership or permission. No game or arbitrary process class is introduced.

One initial Toolhelp enumeration visits at most 4,096 entries and records only matched
class candidates. The provider attempts no more than 128 non-inheritable process handles
with `PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE`. No escalation, process memory
reads, title, command line, executable path, module, account, credential, browser URL,
application configuration or raw identifier appears in the result. A short two-second
separation precedes the second read. Handles are kept only for this interval and disposed
on every normal, failure or cancellation path.

Both readings require the exact held process object's live PID/creation time and the
same fixed basename class before and after the counter read. Creation after the initial
enumeration timestamp is rejected as a changed/new lifetime (not a claim that reuse was
observed). Exit, denied access, changed/new lifetime, duplicate or ambiguous class,
unavailable reading, sampling timing uncertainty and skipped candidate limits remain
distinct counts. The code never follows a reused PID to a replacement for the second
observation. Microsoft documents that the process handle remains valid after termination
but the PID is associated with its lifetime; the original handle's signaled state therefore
matters. See [process handles and identifiers](https://learn.microsoft.com/windows/win32/procthread/process-handles-and-identifiers).

This is only the initial cohort, not a census of every process appearing during the
interval. A complete row is complete only relative to the inspected cohort. A class with
zero matching entries has no measured zero CPU, memory or I/O. A capped or invalid
enumeration does not establish absence. The immutable public result holds only fixed
class rows, coverage/outcome counts, times, and bounded aggregate values; no per-process
record or process identity survives.

## Measurement semantics

| Field | What is actually measured | What it is not |
| --- | --- | --- |
| CPU capacity share | Sum of valid per-process kernel+user CPU-time deltas / each pair's measured monotonic span / system-wide active logical processor count. Values are an approximation from staggered bounded sampling brackets. | Clock frequency, CPU cycles, comparable performance of P/E cores, game CPU, continuous synchronized trace or FPS. |
| Read / write / other I/O | Separate nonnegative transfer-counter deltas over each stable process lifetime pair, summed only for independently covered processes. | Disk bytes, network throughput, physical device, latency, disk health or a cause of paging/stutter. |
| Private resident bytes | First and last sums of the **same covered processes**, using only actual supported EX2 private working set values. | Sum of shared-inclusive working sets, total app RAM, a hidden tab or exact browser per-tab memory. |
| Private commit bytes | First and last sums of the same separately covered processes from EX/EX2 `PrivateUsage`. | Resident RAM, pagefile traffic, an allocation failure, or effect of any optimization. |

The CPU count is sampled before and after using all processor groups; an invalid or
different count withholds CPU evidence, not other independently valid metrics. The
monotonic span must be 1.5–6 seconds, each counter-read bracket <=100 ms; it is not
a global time-aligned attribution. A sum above 100% of logical time capacity is treated
as inconsistent rather than silently clamped. Missing/negative/regressing/overflowing
or sentinel values never become measured zero. Each metric retains its own covered
process count; memory uses paired coverage only. Values are capped for projection
safety, not to assert an upper hardware-performance limit.

Primary contracts checked:

- [GetProcessTimes](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocesstimes):
  thread times accumulate in 100 ns units; multithreaded time may exceed wall time.
- [GetActiveProcessorCount](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-getactiveprocessorcount):
  all processor groups means system-wide logical capacity, not current process affinity.
- [GetProcessIoCounters](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-getprocessiocounters)
  and [IO_COUNTERS](https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-io_counters):
  process-level accounting across I/O operations; device attribution is not provided.
- [GetProcessMemoryInfo](https://learn.microsoft.com/windows/win32/api/psapi/nf-psapi-getprocessmemoryinfo),
  [PROCESS_MEMORY_COUNTERS_EX](https://learn.microsoft.com/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex) and
  [EX2](https://learn.microsoft.com/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex2):
  limited query rights are valid on current Windows. EX2 availability is version-dependent;
  private working set must come from its own member. The existing conservative OS build/
  revision and sentinel check is reused. EX fallback retains independent private commit
  only; it does not guess private resident from shared-inclusive working set.

## Work budget, cancellation, and proof boundaries

There is one in-process provider lease. Each collection phase has a cooperative two-second
budget and the result is rejected if the full monotonic interval exceeds seven seconds or
UTC and monotonic clocks materially disagree. No new candidate is opened/dispatched after observed cancellation or phase expiry.
Cancellation during a Win32 call is cooperative, not a promise to forcibly interrupt that
call; an in-flight candidate may finish its liveness checks, and cleanup happens on return.
No data is published after observed cancellation.
A bound on calls/handles is not a measured runtime-overhead guarantee.

Pure disposable fake-source tests exercise the production collector and aggregate projection:
paired CPU arithmetic, independent I/O and memory metrics, class checks, denied/exited/changed
identities, duplicate/capped inputs, counter regression, CPU-count change, slow reads,
clock/budget/cancellation, handle cleanup, and absence of raw data in serialization. The
platform ABI/unsupported-provider test does not load Windows code on Linux. No fake
observation is offered through real Opti.

The native smoke test `WorkloadResourceEvidenceTests.WindowsOptInReadOnlySmoke` is dormant
unless Windows **and** `OPTI_WORKLOAD_RESOURCE_WINDOWS_SMOKE=1` are both satisfied. If authorized,
use a disposable Windows VM, standard non-elevated user, no real profile/credentials, and no
competing measurements. The first proof opens **only the exact current test process** through
the production read-only handle source (no executable-name spoofing or class assignment).
Both counter reads must preserve that held live creation identity, use bounded monotonic
sampling brackets, and have valid native CPU-time/capacity, read/write/other I/O accounting,
positive private commit and shared-inclusive working-set readings. A real passive delta can
be zero; private resident EX2 is optional and its absence is explicitly reported, never
substituted. The test does not generate CPU load, perform file I/O for the purpose of making
counters increase, change a process or print actual identities/values.

The second, **independent** check invokes the actual `ReadWindowAsync` production known-class
cohort and verifies aggregate/coverage/budget semantics. The five known application classes
may legitimately have no matches on a hosted runner; that alone is not the positive
per-process native API proof. A successful opt-in test must emit both fixed output markers
`OPTI_WORKLOAD_RESOURCE_NATIVE_SELF_READ_POSITIVE` and
`OPTI_WORKLOAD_RESOURCE_NATIVE_COHORT_ACCEPTED`. A separate fixed
`OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_AVAILABLE` or
`OPTI_WORKLOAD_RESOURCE_NATIVE_PRIVATE_RESIDENT_NOT_CONFIRMED` reports EX2 coverage without
actual values. Retain the test output/TRX and successful exit together, not a Linux
pass or a marker alone. The smoke neither installs nor starts/stops other applications,
changes priority nor uploads reports. A later real known-class app observation requires
a separately authorized isolated VM with preinstalled benign applications; it is not
provided by the own-process smoke.

## Brain follow-up and pressure-following capture (isolated candidate, Windows acceptance pending)

An optional `IWorkloadResourceObservationService`, implemented in `WindowsAppServices`,
is captured at the original Brain consent. The same confirmation discloses a separate
single short read if needed, with a nine-second waiting boundary. The actual
`QuickMonitorViewModel.RunAsync` route invokes it only after `PrepareDecision` has accepted
the exact same local monitoring-review owner/profile and verified Windows collector timing,
and a covered current CPU/memory/I/O question is relevant. Quiet, ordinary, rejected,
stability/thermal-stop, stale or invalid contexts do not read. No repeated read, additional
consent or process changes occur.

The follow-up uses the accepted OS build/revision, checks owner, profile reference and input
digest, source instance, UTC/monotonic review age and cancellation before and after the
bounded asynchronous read. A changed owner cancels the linked request, and even an
uncooperative late return cannot publish. If the context disappears, keep independent
system monitoring but drop the stale local analysis/review receipt. Explicit HTML and the
existing one DEV monitoring slot carry only a copied, validated report for the exact final
window, with a **separate** workload timestamp, fixed classes, independent counts and
no extra file or raw input. DEV supports the separate `WorkloadResources` section flag;
excluding it does not omit the prior Brain duration or retained events. Display a small
historically timestamped workload card for relevant measured values, not a second mode.

### During a covered pressure episode

The new optional `IBrainPressureMonitoringService` uses the original system monitoring
worker and the exact accepted-slot boundary in `MonitoringRunner`. Within one 5-minute
window, three consecutive slots must have valid CPU, RAM, commit and page-input readings;
one current and at least two of these three CPU or memory-pressure readings must meet the
existing provisional review thresholds (CPU/RAM 85%, commit 90%). Page input alone does
not trigger a read. Invalid/skipped/late slots and window boundaries reset the small gate.
The latest global values and qualifying counts describe only the triggering system poll
sequence, not a continuous peak or per-process activity.

There is one atomic-in-lifecycle attempt for the entire Brain run. The accepted-slot path
does only a bounded small predicate and schedules a separate asynchronous source once:
no native enumeration, wait or repeated resource query in the polling callback. Scheduling
must begin promptly (within one second of the trigger; native sample start within two
seconds), the separate capture must fit the triggering completed window, and the overall
monotonic/UTC receipt must match. A truncated, invalid, timed-out, cancelled, unconfirmed
or still-running result at the trigger-window boundary is discarded without waiting; the
native lease remains owned until its actual cleanup. If a valid result is obtained in
an earlier completed window of an extended Brain run, its exact window timestamp is retained
separately from the final-window metrics. The prior source window is confirmed by the
actual Brain runner, not reconstructed from the last three summaries.

The attempt belongs to the original consented Brain run, its optional capability and original
session identity. Owner/capability changes or user cancellation discard it. It deliberately
uses the current platform OS build and unknown UBR (0), not the later profile. Any consumed
in-window attempt, even if unavailable/late, prevents a duplicate post-window resource read.
If nothing triggered and the later accepted owner has a qualified question, the existing
single post-window fallback remains unchanged.

The compact/deep/HTML/DEV report explicitly identifies the triggering counts, time and system
observations, followed by the **separate** paired-cohort interval. DEV scope
`followingCoveredPressurePolls` is inside an accepted source window, not necessarily its final
window; trigger slot indices are zero-based in DEV and shown one-based in the report. A late quiet final window
does not overwrite these earlier independent observations, but a sampled cohort does not
identify the source of a peak or prove app activity, a same-poll relationship or a stutter cause.
No timing/noninterference claim on physical hardware is made by the fake-clock tests:
actual Windows acceptance must verify sampling overhead, real coverage and absence of
avoidable measurement disruption before any release.

That later short sample is not simultaneous with the earlier five-minute global monitoring
window. It can say, for example, "these covered Chrome-name processes had paired private
commit/resident observations now" alongside a general memory recommendation, but cannot
identify a tab, extension, the app causing a freeze, GPU/VRAM usage, RustDesk latency,
OBS encoding drops or game FPS. A future system/target correlation requires separately
aligned, independently covered observations and protected workload evidence. Current
GameReserve remains no-action and no automatic process changes; don't persist/import
these observations as authorization or native frame receipts.
