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
system observation. No arbitrary machine names, model/description strings,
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
- Action receipts describe already returned outcomes only. No raw target,
  value, session, or rollback instruction is included. Unknown IDs are omitted
  (findings) or null (action rows). Rollback errors are count-only.
- Bounds apply before iteration: inventory, timings, findings, fix references
  (including a global budget), measurements/intervals, actions, observations
  and final UTF-8 bytes (256 KiB). Over-limit collections or fields are omitted
  rather than silently reporting prefix statistics, and unknown values do not
  fall back to raw input.

Tests construct synthetic object graphs and deliberately untrusted free text.
They do not run a real analysis, measure, lab, Windows application, or native
capture.
