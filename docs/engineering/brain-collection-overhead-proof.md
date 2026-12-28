# Brain: isolated passive collection overhead engineering proof

One explicit opt-in on a disposable Windows x64 hosted runner, independent of preview retention.
No game, browser client, OBS, remote desktop, audio or stress workload is launched; no scheduler
task, ETW session, process priority or system setting is created/changed. The ordinary unit test
run cannot start this fixture. There is also no claim that the hosted machine represents a user's
gaming workload.

## What is actually measured

The fixture instruments the existing production `WindowsMonitoringService.RunBrainCoreAsync`,
`MonitoringWorker` and real `WindowsMonitoringProbe` using a timing-only probe wrapper. It is not
the public admission path; the separate full five-minute Windows Brain smoke proves the public
lease gate. No global admission or production monitoring code is changed, and the fixture starts
one test-owned worker only.

- 10 seconds quiet baseline, 60 seconds real core polling, then explicit cancellation and owned
  worker drain, then 10 seconds quiet tail. The active aggregate includes the observation test
  host, collector, runtime/GC and measurement overhead. These are unequal descriptive intervals,
  not a controlled system A/B experiment.
- Own process CPU milliseconds and CPU milliseconds per elapsed second (one fully used core =
  1000 CPU ms/s), private-memory endpoints and maximum of explicit active checkpoints. This does
  not provide isolated CPU cost, a lifetime memory peak, a memory leak finding, or total-PC cost.
- Actual probe wall read durations, min/median/max and totals; count longer than the 4-second
  planned sample budget; measured spacing between read starts against the 5-second nominal cadence.
  A late native result is not promoted to a valid observation.
- Attempted/skipped partial slot ledger and actual valid CPU/RAM/commit counts; no raw counter
  readings or process identities exported. Cancellation returns zero completed five-minute
  windows; the partial window cannot authorize configuration review, actions or frame claims.

## Separate explicit cohort overlap

At approximately 20 seconds, the engineering fixture dispatches one actual passive
`WindowsWorkloadResourceObservationService.ReadAsync` against a fixed-class initial cohort,
with conservative unknown OS revision and its existing bounded read/cancel path. It records
actual dispatch offset, elapsed time, intersecting native poll count and positive coverage.
A zero intersection does not prove simultaneous observation; an empty/unavailable cohort is
N/A, not proof applications are absent, inactive or fast. No production pressure trigger is
requested, no high-load system state is induced, and the separate read is never attached to
Brain as pressure or causal evidence. Only fixed aggregate candidate/pair/coverage counts and
state are reported, not class identities, raw process values or paths.

A separate synthetic regression uses the real production core with fake time and injected
numerical samples, with a workload source that **blocks before returning its Task**. The monitor
must finish its independent 60-slot synthetic window without waiting on that callback, discard the
late optional receipt, then release the test worker. This is a dispatch/nonblocking invariant,
not actual hardware pressure, timing or workload measurement.

## Acceptance and report boundary

The real job requires actual bounded reads with positive core counter coverage, no concurrent
probe reads, successful cancellation/owned probe disposal and the exact positive receipt. The
optional native cohort read is attempted once; its actual returned typed coverage is reported
even when no known class is present. If an owned read does not finish within the bounded cleanup
guard the job fails, never claims cleanup, retries or kills someone else's process.

There is no arbitrary CPU/RAM overhead threshold derived from one shared CI machine. Repeatable
same-scene testing on suitable physical hardware with the user's representative protected workload
is a separate gate for Chrome/remote desktop/audio/OBS latency, quality, FPS or noninterference
claims. This fixture reports only the engineering measurement and bounded-lifecycle invariants.
