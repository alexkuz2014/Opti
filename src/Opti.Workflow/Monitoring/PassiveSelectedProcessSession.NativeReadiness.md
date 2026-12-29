# Explicit running-process lifetime-only observation (source-only fixture)

The current UI's installed-game inventory is lexical and the process list exposes
PID, display name and local creation time. Neither establishes mapped executable
identity. This separate fixture requires an explicit current running-row click,
owner/epoch, exact current source and clock domain, a one-use consent and exact
selected row/lifetime. It never uses the display name to select a game and never
mints the stronger `SelectedExecutableIdentity`/`HeldGameSelection` capability.
No native implementation or product caller is enabled.

A future separately reviewed Windows adapter may open the one selected PID once
with **PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE** (no write/VM/action rights),
verify `GetProcessId` and `GetProcessTimes` creation FILETIME against the current
selected instance (normalize to exact UTC ticks), require same interactive session
and a non-signaled held handle, then retain that exact handle. `WaitForSingleObject`
with zero timeout on the held handle is the positive lifetime/exit check; no PID
reopen after initial acquisition. Foreground can be a point only: compare
`GetForegroundWindow`/`GetWindowThreadProcessId` to the same live held process
with before/after lifetime checks, otherwise unknown. A missing window is not exit.
No path/name, command line, contents, arbitrary process enumeration, provider
activation, or privilege escalation is needed. Read timeout/clock/identity/owner
failure must fail closed; an owner close/cancel retires the held scope. Real blocking
native ports need bounded asynchronous custody, not the synchronous fake gate.

A process image *name* (`QueryFullProcessImageNameW`) cannot independently prove
that the currently reopened path is the originally mapped executable file object;
`FILE_ID_INFO` matches two open file objects, not a mapped image from a name. Thus
this passive route explicitly does **not** verify executable or game identity,
fitness for optimization, per-process metrics, frames or action authority. System
windows remain system-wide and are accepted only from the exact per-ticket timing
claim with live lifetime observations at both boundaries. This does not imply
continuous foreground coverage. Detached completed history is consumed once after
exact confirmed exit, never on loss/close/limit or from a different owner. No native
launch, actual game observation or FPS proof is provided by this fixture.

Primary references:
- https://learn.microsoft.com/windows/win32/procthread/process-security-and-access-rights
- https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocesstimes
- https://learn.microsoft.com/windows/win32/api/synchapi/nf-synchapi-waitforsingleobject
- https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getwindowthreadprocessid
- https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-queryfullprocessimagenamew
- https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-file_id_info

## Dormant provider source

`SelectedProcessLifetimeProvider` and `WindowsSelectedProcessProviderFactory`
now implement the read-only API shape behind a literal false approval property.
The factory remains unavailable on every platform and there is no product caller.
A separate hosted own-process proof must review and explicitly activate its exact
source, compile Windows x64, verify the import list and requested access mask,
then demonstrate a known own child instance's exact selected PID/creation receipt,
same interactive session, held live/exit wait, unknown/mismatched window handling,
no reopening after refusal/exit, and actual `CloseHandle` confirmation. No foreign
process selection, real game, settings, driver, ETW, frame capture or FPS claims.
The pure injected fake tests exercise the same provider core; they cannot establish
Windows behavior or native deadline preemption. The synchronous gate must not be
wired into WPF until bounded asynchronous ownership/cancellation is proven.

Additional primary references:
- https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocessid
- https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-openprocess
- https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-processidtosessionid
- https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getforegroundwindow
