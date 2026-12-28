# Browser memory observations

A grouped sum of process working sets is not a measurement of unique physical
RAM or memory that can be freed. Shared mapped pages may be present in several
process working sets. Large working-set or private-commit totals alone do not
prove RAM pressure, stutters, a memory leak, or a browser-specific root cause.

The local Analysis memory collector captures the existing system available-RAM
and commit pair and separately a bounded sequential process observation.
It does not launch a browser, inspect browser storage, install extensions,
change any process, or sample continuously. It counts up to 4,096 Toolhelp
process entries (excluding PID zero), stops starting new reads after a two
second budget, and records the observed enumeration/attempt/coverage/failure
counts. OS calls are synchronous; this is a bounded work budget, not a promise
of a hard wall-clock timeout. Only ordinary read-only limited-query plus
synchronize handles are opened. The process creation FILETIME must precede
the enumeration, and the same live PID/lifetime and, for browsers, the fixed
basename group must still agree after the local sample. Detectable clock jumps,
access failures and exits do not synthesize counters. The result is sequential,
not a simultaneously complete process inventory. No executable paths,
command lines, raw process names, PIDs, windows, browser tabs, URLs, profiles
or extension identities are exported/stored by this new memory observation.

- Microsoft [PROCESS_MEMORY_COUNTERS_EX2](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex2):
  PrivateWorkingSetSize is private resident memory, WorkingSetSize includes
  shared pages, and PrivateUsage is private committed memory. They are distinct
  counters. EX2 requires a sufficiently updated Windows 10/11 22H2. For the
  22H2 builds the adapter conservatively requires the verified late-September
  2023 updates [KB5030300](https://support.microsoft.com/en-us/servicing/os/windows-10/2023/09/september-26-2023-kb5030300-os-build-19045-3516-preview)
  or [KB5030310](https://support.microsoft.com/en-us/servicing/os/windows-11/2023/09/september-26-2023-kb5030310-os-build-22621-2361-preview)
  or later from the existing OS snapshot. The API result has a written-value
  sentinel and range/subset checks. EX fallback retains commit and inclusive
  working-set counters only; private resident remains unknown.
- [GetProcessMemoryInfo](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-getprocessmemoryinfo),
  [GetProcessTimes](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocesstimes),
  and [Toolhelp process entries](https://learn.microsoft.com/en-us/windows/win32/api/tlhelp32/ns-tlhelp32-processentry32w)
  document the read-only API shape. The browser groups use a fixed list of
  executable **basenames**, not signatures, role attribution or authorization.
- Each metric sums only processes with that specific valid counter and shows
  its own numerator/denominator. Anonymous top-five private-resident and
  private-commit rankings are independent all-process lists, not paired
  records, identities, or before/after series. Missing values are null.
  Group shared-inclusive working sets are not sums of unique pages, and
  private commit is not RAM. No amount is marked reclaimable.
- For Chrome, [Chrome Task Manager (Shift+Esc)](https://support.google.com/chrome/answer/157179)
  and [sort tasks by memory](https://support.google.com/chrome/answer/1385029)
  allow the owner to inspect individual tabs and extensions themselves.
  [Memory Saver](https://support.google.com/chrome/answer/12929150) can be
  changed voluntarily; review extensions individually without closing unsaved
  work. Compare the same workload, tabs, duration and background activity with
  the new private-resident/commit and system-available/commit observations.
  Do not assume a browser alternative improves memory or FPS without a
  like-for-like test.

New analysis stores typed optional evidence rather than arbitrary grouped
process names. Older reports retain their existing shared-inclusive working
set fields and can be read with explicit legacy wording. The actual Windows
API path/permissions and physical workload measurements need a separate
native validation; Linux synthetic tests cover layout, lifecycle seams,
fallback semantics, invalid/partial data, privacy and read-only presentation.
