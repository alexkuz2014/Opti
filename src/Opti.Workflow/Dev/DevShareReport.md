# DEV share snapshot (`opti.dev.share.v1`)

`DevShareReport.Build` projects already available in-memory results into immutable,
bounded JSON. It never starts collection, queries Windows, opens files or logs,
runs a recorder, contacts a service, executes a fix, or imports a journal. The
caller owns the stage, UTC timestamp, selection, writing and sharing. No section
can authorize actions or be read back as an Opti profile or measurement.

The build identity comes only from the fixed entry-assembly metadata and a
strict release version/full source revision. Missing, malformed, duplicate or
conflicting values are unknown. Native availability and compilation are
different properties. Disabled legacy raw export does not assert that every
legacy helper has been removed from the binary.

The projection exports only explicit typed values and fixed catalog IDs:
coarse reported hardware families, numeric inventory/capabilities, aggregate
collector outcome/timing, known finding and fix IDs, bounded measurement
summaries, action/rollback counts, and optionally the synthetic demo or legacy
system observation. A completed ordinary Windows counter monitor can add a
separate optional `monitoring` section and independently returned
`reliabilityEvidence`. No arbitrary machine names, model/description strings,
process names, registry keys/values, paths, command text, warning/error text,
driver names, identifiers, session IDs, network endpoints, journal rows,
raw intervals, titles, evidence, raw trace content or other free text. Multiple
hardware attributes and timestamps can still make a system distinctive: this
is a minimized diagnostic report, not a guarantee of anonymity.

Interpretation:
- `null` means unrecorded, excluded or unverifiable; empty rows mean an
  explicitly supplied empty result, not a completed native test. Fixed enum
  names identify categories, not free-text values. No collection timestamp is
  inferred from a default or imported profile.
- Collector `reportedNoException` is only an observed return without exception,
  not proof of complete coverage. Profile errors and timing failures can
  overlap and must not be summed. Duplicated collector receipts are ambiguous.
- Display maximum is reported at the recorded resolution, not confirmation
  that an action succeeded or that its panel is currently running that rate.
  GPU family, display connection, BAR1 and PCIe data describe reported
  capabilities; they do not prove the render adapter or performance benefit.
- Interval statistics summarize the supplied known-source series only, never
  display cadence or FPS; a synthetic benchmark scene is not the fixed offline
  demo. Quantiles require sample minima (3/20/100/1000). The older ambiguous
  display latency field is never mapped; separate explicit PresentMon column
  evidence is required. No verdict of causal improvement or comparability is
  issued.
- Legacy system-counter observations and test-thread pauses are distinct from
  target frames and cannot establish cause. Counter sample count is not elapsed
  wall time. Driver aggregate maxima contain no names. Fixed demo results
  always have `synthetic:true`, `hasNativeEvidence:false`, and
  `isComparable:false`; MonitorAll has no target metrics.
- `monitoring` is additive and absent unless the ordinary monitor completes or
  stops after an attempted sample; startup and previous v1 snapshots keep their
  exact keys. The DEV completion edge consumes an already returned typed result,
  not imported CSV/JSON or the offline demo, and publishes once after sampling
  finishes. It does not collect more or publish during the measurement. Source
  describes that caller contract; it is not native frame/causality or hardware
  attestation. Elapsed time is monotonic, UTC start/end are a separate ordered
  pair (null after invalid wall-clock correction), and the requested 5/20/30/60
  minutes imply 60/240/360/720 planned slots at 5 seconds. Attempted, skipped
  and unscheduled slots are distinct. Per metric, valid/unavailable/unknown/
  failed counts refer to attempted slots, coverage to the full planned window,
  min/average/max to valid samples only (valid measured zero stays zero;
  unavailable statistics are null). Only eighteen fixed system-counter categories
  and known availability states can appear; unrecognized or duplicate rows are
  omitted, inconsistent counts/values become null, no prefix or raw fallback.
  Six appended categories include memory pages read from storage to resolve
  hard faults (not page-fault event counts), disk operation rates, operation-
  qualified mean read/write latency in milliseconds (unknown if no qualifying
  same-interval operations), and CPU utility relative to nominal capacity (can
  exceed 100%, not busy percent or clock frequency). Neither rates nor those
  aggregate means establish a cause. Optional `powerSourceSlots` contains only
  validated fixed counts of AC, battery, unknown (and offline-but-unconfirmed
  battery subset), adjacent known pairs and directional observed changes. Unknown
  pairs produce null changes, not a measured zero. Overall cancellation and
  planned/attempted/skipped/unscheduled slots remain separate in the same section.
  No extra collection, continuous power claim, source durations, exact switching
  time, battery level/lifetime, flags, identity or raw per-slot data is included;
  legacy/malformed receipts omit this field. GPU-counter unavailability, missing target frame evidence, and no established
  cause are visible. A saved monitoring summary remains an immutable individual
  snapshot; later unrelated events do not re-publish it. Same 256 KiB and 16
  immutable portable slots; cap is visible and no old/unowned files are removed.
  The local writer checks the exact executable path on every requested save.
  If the ordinary report directory was removed or moved after a previous save,
  the next completion recreates only that same local directory and reserves a
  new slot without touching the old location. Error receipts distinguish path,
  missing executable/parent, disk kind, link/special object, occupied folder or
  reserved slot, access/I/O and uncertain publication. These are fixed local UI
  categories, never exception strings or profile/report data. A failure during
  publication stays incomplete; no automatic deletion/overwrite/fallback or
  uncertain retry. Only a proved pre-reservation missing report-directory
  receipt may prompt one immediate same-path attempt (same frozen bytes, full
  destination checks again and cancellation respected); no other failure or
  uncertain publication is retried. A folder preview/inspect never creates it.
- `reliabilityEvidence` describes matching **retained** Windows Event Log
  metadata, not total historical events, unique incidents, a crash cause, or
  frame observations. It is included only with its matched monitoring receipt.
  The historical upper bound equals that monitor's wall-clock end; invalid or
  mismatched time context never gets attached as counts. There are at most
  eleven fixed source categories and a fixed allowed source + event-ID policy,
  at most 128 accepted records/source. Reported counts for seven days, 24 hours,
  and the monitoring interval are nested, latest time must be in-window and
  consistent with the counts. CompleteRetained is explicitly distinct from
  cap/permission/unavailable/failure/cancellation/budget; a failed-to-project
  row cannot preserve a complete status. No arbitrary Event Log providers,
  channels, machine/user/process IDs, messages, payloads, record IDs or XML.
  A true zero is not inferred from incomplete or inaccessible historical data.
- `browserMemory` is optional and appears only if the already accepted analysis
  includes an actual typed local process-counter snapshot. It is not hardware
  capacity, a continuous monitoring interval, a process listing or evidence of
  what caused a stutter. A bounded fixed browser group is a match to a known
  executable basename, not verified product identity, publisher or process
  role. The report never copies process names, paths, PIDs, arguments, URLs,
  tabs, extensions or browser content. Separate private resident, private
  commit and shared-inclusive working-set sums in bytes each have their own
  covered / enumerated process count. They describe only the measured subset;
  unknown is null and a measured zero stays zero. Shared pages in inclusive
  working-set sums may be counted multiple times; commit need not be resident
  physical RAM. No unique totals, inferred resident values or causal attribution.
  Two separately sorted arrays of up to five largest private resident/commit
  byte values from all covered processes remain anonymous; their positions are
  independent and never identify/pair the same process, browser or group.
  Enumeration failure, incomplete enumeration, budget reached, clock uncertainty
  and failed/unattempted counts remain distinct. The explicitly opened local
  monitoring HTML uses the same fixed projection for a fresh accepted static
  snapshot and labels it independently of the monitoring interval. Startup and
  legacy reports omit the new section entirely.
- Action receipts describe already returned outcomes only. No raw target,
  value, session, or rollback instruction is included. Unknown IDs are omitted
  (findings) or null (action rows). Rollback errors are count-only. Failed or
  unverified BCD catalog actions may additionally contain `bcdFailure`: the
  observed phase, fixed reason category, and optional observed bounded process
  exit code (0..65535). Nonzero exit is not interpreted as an access error or
  Win32 cause. An unrecognized snapshot is not missing state, and a successful
  command does not prove a successful readback. A restore-point warning is
  independent of this receipt. Legacy reports without this optional object
  remain unknown; no raw output, command, target, exception or permission
  inference is projected. Existing confirmation, journal/rollback and
  reboot requirements are unchanged.
- Bounds apply before iteration: inventory, timings, findings, fix references
  (including a global budget), measurements/intervals, actions, observations
  and final UTF-8 bytes (256 KiB). Over-limit collections or fields are omitted
  rather than silently reporting prefix statistics, and unknown values do not
  fall back to raw input.

Tests construct synthetic object graphs and deliberately untrusted free text.
They do not run a real analysis, measure, lab, Windows application, or native
capture.


- Optional `brainObservation.securityEvidence` requires both Monitoring and explicit
  SecurityEvidence section selection, MonitoringCompleted, and exact accepted
  completed-window report with observation/acceptance timestamps not later than
  snapshot creation. DEV's local report window starts with this choice disabled;
  selecting it affects future snapshots in the current process only, not collection
  or already-written files. No field exists when excluded. Fixed aggregate status,
  nullable active-type count and retained 24h event counts are not a threat name,
  threat ID, process name, raw log, scan, proof of removal, or idle-load diagnosis.
  `scanStarted`, `remediationEstablished`, and `causeEstablished` are always false.

The separate **idle/hardware evidence** selection (bit 32768) is off by default
and intentionally excluded from the legacy broad `all` selection. The DEV
preview checkbox affects future snapshots in the current process only; selecting
it does not run a probe or rewrite an earlier file. Combined with `Monitoring`,
the optional `brainObservation.idleHardwareEvidence` projects the exact accepted
historical Brain report: at most 60 relative minute buckets, input-indication
counts, idle-covered aggregates and bounded anonymous hardware snapshot facts.
The hardware follow-up is separate from system polling, and its actual accepted
completion must precede export. No input event timestamp, keys, mouse coordinates,
device identity/model/serial, process name, PID, path or signer is included. This
selection does not imply continuous load, user presence, cause, or action
authorization. The report remains a local bounded diagnostic, not anonymization.

The existing `Monitoring` plus `WorkloadResources` selection may also include
`brainObservation.idleProcesses` from a separately accepted, exactly matching
post-window process follow-up. It contains only the bounded initial-cohort
coverage, historical read/acceptance times, anonymous per-follow-up ordinal and
positive metric rank, paired duration, CPU share, last private resident/commit
bytes and read/write transfer bytes. Null and measured zero remain distinct.
There is no executable name, role hint, path category, PID, signer, raw identity,
physical disk/network attribution, human-presence or causal claim. This projection
does not start any collection, and the historical acceptance time must precede
export.
