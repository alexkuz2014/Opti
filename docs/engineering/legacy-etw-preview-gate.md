# Legacy ETW safety gate for engineering previews

This is a separate, protective candidate based on `f88b73f67b15eedc68d1c7fc2b37fe320c856913`. It neither certifies the standard release nor enables the experimental native Anti-Stutter path. No Windows/native/existing live-session test or system change is part of this checkpoint.

## Why a gate is necessary

The existing DPC/ISR implementation uses TraceEvent 3.1.16 and the legacy shared kernel logger. The existing game measurement uses a named Present trace. Their create/stop lifetimes do not establish independently verified exclusive ownership before control operations. TraceEvent's [pinned session implementation](https://github.com/microsoft/perfview/blob/v3.1.16/src/TraceEvent/TraceEventSession.cs) and package API documentation establish that ordinary create/stop/disposal can affect named sessions, and kernel profiling handling can affect shared state. Changing just the create option is not a sufficient ownership proof for later cleanup. This conclusion is from source review, not a collision or termination experiment.

There is also a separate evidence limitation: the old Present path observes Present call intervals, not a verified stream of displayed frames. Drain checks alone do not establish complete coverage, independently verified target lifetimes, or trustworthy frame-loss evidence. The new offline demonstrations must not turn these facts into a real diagnosis or a claim that native recording is safe.

## Build and behavior matrix

`Directory.Build.props` defines `OPTI_BLOCK_UNSAFE_LEGACY_ETW` when `OptiBlockUnsafeLegacyEtw=true` **or** `OptiIncludeExperimentalCapture=true`. The initial isolated gate branch defaulted to false in an ordinary build. In the 2.2.0-preview release candidate, the preview version itself also requires blocking; both ordinary and DEV preview artifacts explicitly pass the guard and experimental-linkage flags. Experimental linkage or the preview gate sets the effective block even if an explicit false was supplied for the first property. The existing released 2.1.0 artifacts remain untouched. It is a build-time policy, not a setting, CLI switch, or elevation prompt. `LegacyEtwPolicy` is the single source of availability and refusal text. Calls cannot use ordinary acquisition wrappers to bypass it. The effective `_OptiLegacyEtwBlocked` property also drives the entry metadata, preprocessor symbol and conditional `Microsoft.Diagnostics.Tracing.TraceEvent` package reference. Guarded artifacts compile out both legacy acquisition implementations and the CLI ETW native readiness check; the public wrappers still refuse with the same reason. Pure Present/DPC evidence aggregation, counters, offline imports and the separate disabled experimental controller are unchanged. Historical unguarded builds retained the original dependency and behavior. In the 2.4.0 candidate tree the legacy acquisition block is permanent, independent of version and command-line properties, and TraceEvent is removed from project references. This does not change previously released bytes or enable a new capture provider. Generated dependency graphs and built artifacts must be checked independently for absence of TraceEvent's managed/native payloads; excluding this package does not establish redistribution rights for the remaining bundle.

| Surface | Ordinary build (unchanged) | Guarded preview |
|---|---|---|
| `EtwDpcCapture.Run`, `EtwPresentCapture.Start`, `EtwGameRunner.RunAsync` | Existing native implementations, not newly validated | Refuse before any TraceEvent / native capture work; fixed localized reason |
| WPF Anti-Stutter ordinary checks | Existing counters, stall probe, optional DPC/ISR | Counters and stall probe remain; DPC delegate omitted, no implied administrator remedy, visible keyboard-focusable reason |
| WPF ordinary game measurement | Existing game mode | Mode unavailable with explanation; no fallback to another mode or fabricated evidence; existing review/rollback routes stay available |
| CLI `latency`, explicit game `measure` / `run` / `ab`, standalone default game `measure` | Existing behavior | Early refusal and exit 2, before ordinary state migration or host initialization |
| CLI saved or interactively selected game modes | Existing behavior | Refuse at selected-mode and measurement boundaries before capture; unfinished prior sessions and rollback records remain recoverable |
| CLI `analyze --dpc` | Existing optional collection | Continue ordinary analysis, mark requested new DPC observation absent (not historical-as-current), report why; recompute findings |
| CLI `doctor` and help | Existing information | ETW is unavailable by policy; no native ETW readiness probe for the blocked check |
| Ordinary synthetic measurement, explicit external PresentMon routes, CSV and existing history / rollback | Existing behavior | Unchanged by this gate; this is not a separate safety audit of an external PresentMon executable |
| Offline PresentMon files, Stuttometer summaries, versioned events, new fixed demos / mock trial | Read-only or synthetic; no action authority | Unchanged, separate dispatch before host initialization; no newly granted native authority |
| Experimental controller linkage | Excluded unless explicitly requested | Managed-only compile experiment; `NativeIsolationValidated` remains false and capture unavailable |

A guarded preview is intentionally a **different artifact** from the standard release. Its game/DPC measurements are unavailable, not replaced by a supposedly equivalent source; explicit non-ETW modes and historical evidence keep their own existing limitations. No property here authorizes changing a user's Windows configuration or disabling permissions.

## Requirements for a future supported native replacement

Before a new capture path may be enabled, a separate reviewed implementation and isolated Windows acceptance must establish all of the following:

- A uniquely owned finite-lived session and validated control/consumer lifetimes; denied, occupied, stale, lost-owner, or unknown states fail closed. No attach/restart of an existing named session, external-session termination, global profiling changes, unsafe fallback, or blind cleanup/retry.
- Strictly scoped provider controls, explicit session identity and verified ownership at every control/stop transition, useful user cancellation and reliable bounded shutdown/drain under failure. Distinct resource handles and clear failure reporting.
- Reliable target process lifetime and source/stream identity, clock and sample scope, coverage, loss, gaps, ambiguous/multiple streams, and conservative interpretation. Present calls are not displayed-frame proof; DPC observations are not interchangeable with CPU percentage counters. Protected or inaccessible environments remain unavailable without altering their controls.
- A dedicated immutable artifact tested on disposable Windows, standard/admin and cancellation/restart cases, accessibility and privacy review, and eventual physical frame-scene measurement with independently verified A/A then A/B repeatability. Synthetic tests and cross-builds cannot affirm those results.

The automated verification for this branch is offline only: compile both ordinary and blocked policy variants, compile the experimental-linkage variant with explicit gate false and verify that the effective policy is still blocked, run managed refusal tests only in guarded code, test CLI refusal + synthetic profile continuation, retain passive/CSV fixture tests and cross-build WPF. Do not start a real ETW capture to test this policy. No runtime test of an unguarded native entry point is part of the test suite.
