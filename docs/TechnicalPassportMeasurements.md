# Technical passport: measured hardware coverage

The new projection is independent of inventory and the HTML file-open flow. Call
`TechnicalPassportMeasurementsHtml.Append(html, TechnicalPassportMeasurements.Capture(result, reliability, brain))`
from the existing accepted-result HTML build, not a new scan. Keep the existing
detailed min/mean/max table for system counters.

## Evidence and bounds

* System rows use the actual `DiagnosticDecisionEngine.ValidatedDetails`
  historical validation, with exact end time; invalid ledger or clock excludes
  values. Partial/cancelled windows keep valid/planned coverage, not false zero.
* PDH system counters report CPU busy/utility, RAM available/used, commit usage,
  pages input, aggregate physical disk bytes/s/operations/s/operation latency
  and queue, and received/sent bytes/s across active interfaces. The summary
  is over accepted samples, not a continuous trace or weighted per-operation
  latency. No individual disk, app, network route, speed test, or packet loss
  can be inferred. The released GPU utilization source is unavailable.
* Power source counts are validated in the same sampling ledger. These are
  point observations, not time on AC/battery or watts.
* The separate hardware follow-up must have the exact same final result and
  reliability reference in a completed Brain receipt, and accepted/partial
  hardware snapshot. Reported WMI/SMBIOS CPU clocks are not measured game
  frequencies, boost or throttling. Accepted physical disk snapshot ordinals
  include typed bus/health/operations/temp/wear only, with no identity mapping
  to static inventory or system aggregate throughput. RAM/commit bytes, battery
  charge and ACPI zone are separate observations. ACPI zone is not CPU package.
* Separate DXCore compatible-list GPU memory snapshot has exact result binding.
  Dedicated/shared committed/resident bytes are per snapshot adapter ordinal
  and never summed or attributed to a game, capacity or memory budget. Unknown
  segment remains unknown. Actual GPU activity/clock/temp/power, CPU package
  temperature/power, fan RPM, per-device disk benchmark, network benchmark,
  game time-of-frame, and performance effect remain unconfirmed.
* Fixed static labels, typed numeric/enum/time values, no raw strings, IDs,
  event text, names, model or device paths. Max 24 KiB UTF-8 fragment with
  fail-closed bounded fallback. Existing full-report cap is controlled by its
  renderer; the parent integration must validate combined maximum.
* No external/network calls, stress writes, automatic benchmark, native APIs,
  settings changes or action permissions.

## Portable evidence

8 actual focused xUnit methods compiled and called by a small reflection runner
against existing retained `Opti.Workflow`, `Opti.Core`, and `Opti.Native`
assemblies, with their actual API source files checked at local 9cc3554 and
190ede34. Roslyn .NET10 warning-as-error (only manual xUnit framework
reference warning CS1701 excluded). 8/8 PASS; max accepted fixture with 8 CPU
rows, 16 disk rows, 16 GPU physical rows and 16 system metrics measured
18,093 UTF-8 bytes; no truncation. Tests cover invalid clock/ledger, malformed
numeric GPU and duplicate row, cancelled coverage, exact reference and
reliability mismatch, accepted zeros, missing/rejected snapshots, and bounds.

The six directly used evidence/model source blobs other than
DiagnosticDecisionEngine match immutable source 577019d1 (the #35 source).
DiagnosticDecisionEngine changed elsewhere but its ValidatedDetails,
ValidateWindow/ValidMetric and ValidateReliability/ValidatedReliabilityScope
method regions were directly compared, exact text equality to the retained
local version. Full combined latest product build, native Windows collection,
actual game evidence and final HTML integration have **not** been run here.
This is source-only; no user-PC action or release.
