# Owned Job CPU-rate witness (source-only, native gate hard-off)

**Do not run on a user PC.** This is a separate engineering fixture, not product code, not a production or user-app provider, not a Windows native result. Native observation is compile-time disabled in `owned_job_cpu_windows.cpp`; no hosted workflow or executable has been built or run. A separate exact source/image/Windows hosted-workflow approval must enable the gate. The portable check compiles only the supplied-observation contract and fake port. Previous EcoQoS/Guardian source and qualification are unchanged.

## Why a distinct experiment

Instead of hoping CPU priority or EcoQoS improves an arbitrary game, this fixture tests a documented finite CPU-rate intervention on a **newly created, disposable, owned noncritical worker**. It does not assign an existing game, Chrome, OBS, RustDesk, audio process or any other user/foreign PID to a job. Membership is not dynamically reversible; only the rate tuple can be restored. Nothing here establishes a deployable user-app mechanism. A real user-facing owned/cooperative job would need its own opt-in, exact identity, quality constraints, lifecycle and recovery review.

## Bounded actual fixture source

The proposed Windows x64 outer fixture checks the hard-off gate, exact hosted repository/branch/attempt context, expected SHA and fixed local NTFS non-reparse self image; it holds that file against writes/delete and verifies the same file identity and path independently against the returned child. A separately reviewed exact workflow must also pin actual Git head/base/tree, compiler/linker flags, source and binary bytes; hexadecimal environment strings alone are not authorization. The only possible launch is the held self image with the fixed `--owned-worker` role, no arbitrary executable/path/PID input. Worker receives only its own anonymous mapping and stop-event handles; no job, process or setter handle. One fixed anonymous noninherited job, active-process limit one, kill-on-close restricted to the disposable owned child, and exact limits readback. The empty job is initialized and read back with ENABLE|HARD_CAP at 10000 (100%) **before** worker creation; this is fixture infrastructure and not a production setting or a rollback from disabled flags. Creation-time job-list/handle-list assignment, held membership, identity, birth, token account and actual token session, parent excluded and held child alive are checked before the one resume of its own newly created suspended process. This does not claim atomic OS custody or crash guarantee. No external process lookup, arbitrary reassignment, suspend/kill or user setting action. Parent retains only actual returned owned handles and never reopens a PID. Worker performs fixed blocks of deterministic integer work, updates a local atomic progress/digest counter, and self-exits at its finite deadline or on its own stop event.

The native candidate's `Read()` checks the exact held job/worker and protected parent lifetime, same image, account/session, exact job membership and rate. `ChangeRate` accepts only the predetermined two transitions. It checks the current state and uses documented `SetInformationJobObject(JobObjectCpuRateControlInformation)`; independent `QueryInformationJobObject` readback is mandatory between states. Baseline 10000, one fixture-only cap 500 basis points (5%), one restore to original10000. Cap is relative to the parent quota in a nested rate-controlled job; only without that ancestor is it a whole-system percentage. Unsupported DFSS/job constraints, query/creation/identity failure, or mismatching exact state fail closed. No zero-rate/undocumented disable call, no promise of instantaneous hard-cap observation, no CAS, no membership rollback. The fixture restricts the host to one processor group and ≤8 logical processors. No guarantee that the host provides measurable relief.

The native measurement code obtains held-worker `GetProcessTimes` deltas (100 ns CPU-time units, not FPS), actual completed work counts, and 40 independent parent-heartbeat deadline observations over ~2 s using monotonic QPC. The start and end CPU/progress reads must each fit a 20 ms bracket, otherwise unavailable; heartbeat lateness is sampled scheduling response of this fixture's parent only, not game frames, audio, RustDesk, OBS or real user-app quality. Exact rate, membership and identity are checked before/after each window; no claim to observe every instantaneous intermediate state or atomically protect read-to-write. No invented measurements. Output contains categorical status and numeric elapsed/CPU/units/heartbeat deltas only; no file path, PID, SID, hash, raw report, external service, or personal data. Graceful retirement signals only own stop event, verifies expected own child exit and job members zero. The `gracefulOwnedExit` marker does not prove handle-close success. If unknown/unresolved, closing the own job is bounded fixture fail-stop only, not restored proof; no retry or extra setter.

## Portable state/evidence contract

`Witness::RunOnce` is noncopyable and accepts one supplied port. Its fake results cannot establish actual native custody or authorize production. It requires exact identity and original readback before intervention; a changed/missing custody/policy retires authority permanently, even if a later read could appear to match. One attempted apply and one attempted restoration only after exact known live applied state. An ordinary unavailable measurement may still permit the single exact-held restoration; a measurement indicating custody loss, unexpected exception, uncertain apply or observed drift does not. No repeated restore or reacquisition. Worker retirement is separate; failure is not a successful effect receipt.

Comparisons require nonoverlapping monotonic CPU/progress counters, comparable wall duration between windows, positive actual completed work and CPU time, restored CPU rate within 20% of baseline, plausible comparable completed work per measured CPU time, and protected heartbeat without added misses or materially worse p95/max. `RestoredMeasuredRelief` means the fixture's actual worker CPU rate fell at least 30% under its fixed cap, work remained nonzero, protected *test heartbeat* passed its guard, rate readback restored and own retirement confirmed. These are engineering presentation thresholds, not statistical significance, game FPS, general PC gain, or proof that slowing useful background work is acceptable to a user. Lower CPU because the work stopped, insufficient comparison, restored baseline drift, or heartbeat worsening cannot qualify. Any reduced worker throughput is a tradeoff. All claims of production authority, native proof by the portable contract, atomic CAS, namespace crash durability, membership reversibility, real FPS and foreign-app quality are explicitly false.

## Verify / next gates

`python3 verify-portable.py` runs strict C++17 warnings-as-errors and UBSan on the portable contract, and checks hard-disabled native source guards. It never compiles/executes the Windows source. The initial local portable suite verified 298 checks including actual comparison logic with supplied samples, refusal, missing/drifted policy, apply/restore failure, unavailable-vs-custody-lost measurement, counter reset, protected guard, no effect, cleanup refusal and one-shot replay. The actual native adapter has **not** been compiled or run; it needs independent source and Windows SDK compile review before any approved hosted witness. Any unavailable/typed inconclusive native result must stop, not rerun or enable production. Existing Guardian controller-exit and physical custody/durable recovery remain separate unresolved qualification, and are not solved by this in-session job witness.

Primary references: [Microsoft JOBOBJECT_CPU_RATE_CONTROL_INFORMATION](https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-jobobject_cpu_rate_control_information), [QueryInformationJobObject](https://learn.microsoft.com/windows/win32/api/jobapi2/nf-jobapi2-queryinformationjobobject), [GetProcessTimes](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocesstimes), [creation attribute list](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute), [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects), [IsProcessInJob](https://learn.microsoft.com/en-us/windows/desktop/api/jobapi/nf-jobapi-isprocessinjob). No external code copied.

### SDK compile-only readiness (no native run)

`python3 verify-windows-compile.py` checks the exact pinned Windows adapter,
portable implementation and header bytes. It returns explicit false for
compile, run, production, game FPS and foreign quality. The portable tests
`python3 test-windows-compile.py` cover tampering, missing sources, wrong
platform/host, attempt to combine the runtime gate, hidden compiler flags,
diagnostic-code privacy and bounded x64 console PE header sanity.

A later **separately approved exact** hosted Windows SDK workflow can use
`--compile-only --compiler <absolute cl.exe> --compiler-sha256 <64 hex>
--linker <absolute link.exe> --linker-sha256 <64 hex>` after pinning the actual
head/base/tree, Windows SDK and trusted MSVC includes/libraries/environment.
The preflight explicitly refuses non-Windows, incorrect host scope, an enabled
runtime witness or conflicting witness markers. It copies pinned sources to
an isolated temporary directory, invokes only two fixed compile commands
and one x64 console link command, strips hidden CL/LINK flag variables,
rechecks source/tool bytes and checks the PE header without executing the
result. It emits only a typed build result, optional binary byte count/hash,
or bounded MSVC diagnostic codes. It does **not** authenticate the host,
establish atomic toolchain custody, qualify all PE contents, or prove that
Windows runtime APIs behave correctly. The exact linked executable is never
run and is removed with the isolated temporary directory. If compile or
link fails, report the step and diagnostics; do not activate or run the
fixture. The real hosted compile has not been performed. No runtime gate,
production provider, or workflow change is part of this source-only gate.
