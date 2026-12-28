# Isolated Windows owned-ETW fixture

This standalone SDK test is deliberately **not an Opti product capture implementation**. It is not referenced by a solution, project, installer, release package, or application route. No production native gate changes. Source review and Linux static checks do not prove a Windows SDK build or ETW behavior.

## Invocation and interpretation

On a disposable hosted Windows x64 Actions runner, from a clean exact source checkout, set the explicitly authorized test-step environment `OPTI_NATIVE_ETW_SMOKE_AUTHORIZED=1` and invoke:

```powershell
./tests/windows-owned-etw-smoke.ps1 -ExpectedCommit <exact Git HEAD, 40 lowercase hex digits>
```

The wrapper validates the invocation and checkout, uses only preinstalled Visual Studio C++/Windows SDK, builds into a fresh isolated runner-temp directory, and hashes that same test executable before and after the tests. Do not copy/run it on an ordinary user's machine or a persistent/self-hosted runner. The environment guard is an accident-prevention check, not a sandbox or proof about a host. Do not download SDKs or elevate/alter permissions to make a run pass.

* Exit 0: exact custom fixture marker, retired target, independent test-owned sentinel lifecycle succeeded. This does **not** approve live game capture, event-normalization completeness, real FPS, general logger custody, or deployment.
* Exit 77: native fixture unavailable/denied; do not convert it to native PASS. A later read-only DXGI metadata N/A is reported separately after a successful owned fixture and does not invalidate that narrow fixture result.
* Other error or bounded timeout: lifecycle unconfirmed/failed; discard the disposable runner, do not inspect/stop other loggers, retry by name, or reinterpret as cleanup success. The initial owned session and native API calls are synchronous; bounded waits and the CI job deadline are not proof that any blocked Windows API is interruptible.

### Positive fixture only

1. A separate child owns its own uniquely named ephemeral user-mode realtime logger. It enables no provider. It later positively queries and stops only the handle it acquired; this sentinel must survive both primary tests.
2. In each primary phase the parent successfully creates a new, distinct user-mode session. No kernel/system/global logger, registry changes, file trace, collision adoption or name-based control fallback. ETW is system infrastructure: here "private" means uniquely acquired for the isolated fixture, not the incompatible `EVENT_TRACE_PRIVATE_LOGGER_MODE` flag. Query receipts must match the acquired identity, returned name, real-time mode and no kernel flags. Buffer settings and all reported loss counters are bounded/checked. Stop is attempted only once after exact matching query, and successful stop receipt is checked again.
3. The only provider enabled is a new GUID registered by the fixture's own child process. The parent holds that child's original process handle and creation time, checks liveness at readiness and marker acceptance, and enables using the acquired session control handle and a single-PID filter. There is no arbitrary external target selector. The child writes one ephemeral nonce, or is explicitly released before writing in the cancellation phase. No payload from other providers is inspected, logged or stored. A dead target cannot be treated as alive based on a reused numeric PID.
4. Processing has a distinct trace handle acquired by opening the fixture's known name between exact control queries. Positive fixture evidence requires expected provider/PID/descriptor/nonce, zero invalid/late matching callbacks, exact control stop, normal ProcessTrace exit and successful processing-handle CloseTrace, and child exit. No arbitrary foreign process or logger is stopped; no thread/process termination, name-based stop, or generic cleanup retry. Failed bounded drain leaves context alive until process exit, is reported as incomplete, and does not approve any native path.

The fixture nonce establishes only that its own expected marker arrived. It does not authenticate every callback, show native stream/lifetime coverage for other event schemas, prove generic realtime custody against name reuse, prove global resource ownership, or demonstrate that lost/unobserved/late buffered input was complete. Even ETW zero-loss counters and a successful close are not coverage or chronology.

### Read-only installed DXGI metadata

After the owned fixture, a separate invocation of the same executable queries only the fixed Microsoft-Windows-DXGI GUID and PresentStart descriptor ID 42 from installed manifest metadata, using TDH enumeration and event-information APIs. Buffers, recognized fields and names are bounded; custom schema or unavailable metadata is not inferred. It reports descriptor/version/channel/level/opcode/task/keyword and structural field names/type/flags (not payload or values). No DXGI provider is enabled, no event stream is opened, and no game/process data or local file contents are captured. A successful descriptor report is useful for future schema work but establishes no swapchain identity, target lifetime, clock, sequence, activity or frame evidence.

## Primary references

* [StartTraceW](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-starttracew), [logging modes](https://learn.microsoft.com/en-us/windows/win32/etw/logging-mode-constants), [EVENT_TRACE_PROPERTIES](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/ns-evntrace-event_trace_properties), [ControlTraceW](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-controltracew).
* [EnableTraceEx2](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-enabletraceex2), [EventRegister](https://learn.microsoft.com/en-us/windows/win32/api/evntprov/nf-evntprov-eventregister), [EventWrite](https://learn.microsoft.com/en-us/windows/win32/api/evntprov/nf-evntprov-eventwrite).
* [OpenTraceW](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-opentracew), [EVENT_TRACE_LOGFILEW](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/ns-evntrace-event_trace_logfilew), [ProcessTrace](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-processtrace), [CloseTrace](https://learn.microsoft.com/en-us/windows/win32/api/evntrace/nf-evntrace-closetrace) (an accepted pending close is not complete normal drain).
* [TdhEnumerateManifestProviderEvents](https://learn.microsoft.com/en-us/windows/win32/api/tdh/nf-tdh-tdhenumeratemanifestproviderevents), [TdhGetManifestEventInformation](https://learn.microsoft.com/en-us/windows/win32/api/tdh/nf-tdh-tdhgetmanifesteventinformation), [TRACE_EVENT_INFO](https://learn.microsoft.com/en-us/windows/win32/api/tdh/ns-tdh-trace_event_info), [EVENT_PROPERTY_INFO](https://learn.microsoft.com/en-us/windows/win32/api/tdh/ns-tdh-event_property_info).

The next independent acceptance gates are the real SDK/runner lifecycle receipts, validated native descriptor and provider/lifetime semantics, independently established source/activity/clock/loss/coverage and normalized-event limits, a physical Windows test in representative supported conditions, and explicit separate product activation review. No such activation is authorized or implied here.
