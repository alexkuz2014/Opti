# Opti Brain: quality/latency guard and hardware route doctor (2.3.5)

**Status:** source-only internal measurement policy. Not a new mode, UI button,
benchmark result, native capture implementation, or supported action executor.
Existing native target capture remains unavailable until its independent Windows
acquisition and provenance requirements pass. Synthetic receipts test the
mathematics and strict rejection rules, not a customer's PC or game. No changes
are applied automatically. In particular there is no promise of +50% FPS.

## One decision, one comparable recheck

`AdaptiveHardwareRouteDoctor.Evaluate` returns one evidence-ranked next review
and at most two alternatives; `AdaptiveFrameAcceptance.Evaluate` checks a
separately collected same-quality trial. They can support the single Opti Brain
workflow; they do not extend monitoring, call native APIs, alter settings, or
mint qualified evidence from analysis/imported reports. The owner performs any
separately consented supported change and recheck. If native acquisition or
protected workload evidence is unknown, the workflow reports the limitation
instead of displaying an apparent improvement.

The recheck inputs are two to four independent windows before, paired with the
same number after (15–120 s each; 3–60 s explicit completed warmup per window;
50,000 intervals per window; no overlap and 30 min maximum aggregate timeline).
Those are finite acceptance limits, not new monitoring duration or consent
settings. All windows require the same session, target process lifetime, exact
stream and timing source, clock/frequency, verified scene/workload and settings,
focus and complete window. The independent capture owner must confirm zero loss
at all recorded stages, completed stop/drain and final target identity. Session,
stream, target, helper, warmup, conditions, reused capture/run and coverage
mismatches are rejected. Imported, synthetic, offline replay, generated/mixed,
Monitor-All or ambiguous timing cannot be qualified by a label. Native receipts
cannot be authenticated by this pure function; no current product adapter can
truthfully provide a positive independent receipt. The synthetic tests exercise
future contract-shaped inputs to check the algorithm, never to qualify the source.

The four results are present-submission interval rate (interval count divided
by their summed duration), slowest one-percent submission rate, p95 and p99 intervals. The
policy uses existing `BaselineEvidence`, `Metrics`, and `Comparer` but additionally
requires exact provenance and matched conditions. A repeated improvement needs
every paired gain to exceed the larger of 3%, baseline range/mean and candidate
range/mean, and separated before/after raw ranges. Over 15% spread is inconclusive
unless a regression is flagged; any unfavorable pair over 3% vetoes positive
retention advice. These are conservative engineering review thresholds, not a
calibrated significance test or safety limits. The +50% marker tests minimum
paired **submission** gain and conservative range envelopes, not rendered,
displayed or generated FPS, latency improvement, causation or net benefit.
Even a conditional review result cannot authenticate capture, claim performance
or net benefit, authorize a change, keep it or roll it back automatically.

## Protect the real workload, not just the game's rate

The example user simultaneously plays a heavy game, actively uses Chrome,
remote-codes over RustDesk, runs Steam, listens to Spotify and records/streams
with OBS. An owner must establish the exact active task group and unchanged
quality/settings across the windows (including when deliberately declared empty).
The guard requires qualified matched group/task measurements, not merely
whole-system utilization or the presence of a process:

| Active task | Required guard |
|---|---|
| Browser interaction | Active-browser response time |
| Remote control/coding | Remote input latency, delivered update rate, route RTT/loss |
| Audio playback | Audio glitches |
| OBS recording | Render and encode lag, unchanged verified workload/quality |
| OBS stream | Render and encode lag, network drops, delivered bitrate and loss |
| Active downloads | Delivered throughput |

Every trial additionally requires known continuous AC, independently checked no
throttle, target PC latency and at least one matched actual package power draw
metric. Available CPU/GPU thermal, audio, disk and network evidence is considered
as well. Unknown is never measured zero. Duplicate, partial and wrongly scoped
auxiliary observations cannot permit review. Any adverse protected pair vetoes
retention advice even with a large submission gain; e.g., slower remote response,
reduced stream delivery, audio glitches or a stalled active download. Safe review
thresholds flag regressions, not certify quality or latency. They include +2°C
thermal, max(5 W, 5%) power, any increase in lag/glitches/drop rates, +0.1 percentage
point loss, and conservative relative/absolute margins for other matched values.

Game Reserve is a distinct trial type, limited to a continuously verified,
explicitly approved background group disjoint from protected active tasks. It
requires matched private resident/commit counts (descriptive, never reclaimable
memory), system Pages Input/sec (not a hard-fault count), disk read/write op rates,
latencies only when operations exist, and foreground response. No suspend,
priority manipulation, working-set trimming, page-out, VRAM eviction or active
app deprioritization is performed. A negative/unknown result only recommends
reviewing restoration of the independently owned change; it is not authorization.

## Hardware Route Doctor: actual next steps, not generic tweaks

At least two independent exact baseline windows and bounded qualified same-clock
hardware inventory must identify the target's **render** adapter by exact DXGI
LUID/node, not the output adapter, ordinal, display cable or installed hardware
alone. Every selected alternative requires verified availability in that actual
software/hardware, repeated supported evidence and explicitly checked competing
signals. Thermal concern takes priority; incomplete or ambiguous evidence means
collect a missing receipt. Missing protected-workload data means collect its
baseline before a route review; any options then are conditional hints only.

| Exact evidence | Supported manual review | Tradeoff / additional proof |
|---|---|---|
| Game verified on integrated render adapter; distinct usable discrete adapter and official per-app control verified | Windows Graphics preference: High performance | More power/heat; restart means a new process lifetime, separate comparable session required |
| Repeated verified power limit, compatible AC/balanced mode and verified Windows control, competing signals cleared | Windows power mode | More power/heat; separately confirm changed conditions and compare, not pretend same setting |
| Discrete target's independently measured aligned local usage exceeds positive target budget and bracketed completed residency operations | In-game texture quality | Texture quality changes, separate qualified quality/display/latency review |
| Repeated verified GPU pipeline limit, other independent causes cleared and game upscaler control verified | Game-supported quality upscaler | Render quality tradeoff; no generated/display/rendered equivalence |
| OBS software encoder demonstrably competes for CPU, compatible hardware encoder/output profile verified, GPU and other confounds cleared | OBS hardware encoder | Output quality and GPU/encoder load may change; protect stream/recording and remote/audio |
| Repeated system memory pressure with eligible inactive Chrome tabs and reviewed active-site exclusions | Chrome Memory Saver inactive-tab settings | Inactive tabs can reload; keep active sites and remote/audio/OBS protected |

No game file modification, injector, shader/driver setting rewrite, global
process tweak, anti-cheat interaction, encoder command or arbitrary install.
When native evidence is not available, no specific bottleneck is asserted by
this module. Changing rendering quality, output quality, generation, adapter
process lifetime or a comparison condition is intentionally not accepted by the
same-quality policy. A separately qualified protocol is required before claiming
an effect for those trials. The VRAM sample adapter remains unqualified; no
self-query, whole-adapter budget or installed capacity can stand in for the
required target-process budget.

The distinct design mechanism is joint route selection and protected-workload
acceptance: one supported action proposal informed by exact source and target,
followed by paired pacing, noise, latency, quality and active-task tradeoff
checks. It complements Windows and vendor-native settings, rather than claiming
that those tools lack optimizations, monitoring, controls or undo.

### Primary references (semantics, not borrowed code or guaranteed gains)

- [Windows per-app graphics preferences and restart](https://support.microsoft.com/en-us/windows/hardware/display-graphics/optimizations-for-windowed-games-in-windows-11)
- [Windows power mode](https://support.microsoft.com/en-gb/windows/experience/change-the-power-mode-for-your-windows-pc) and [Microsoft performance/power guidance](https://support.microsoft.com/en-gb/windows/experience/performance-optimization/tips-to-improve-pc-performance-in-windows)
- [DXGI current-process video memory information](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_4/nf-dxgi1_4-idxgiadapter3-queryvideomemoryinfo): not an unrelated process's occupancy/budget.
- [DXGI Present](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgiswapchain-present) and [PresentMon metric definitions](https://github.com/GameTechDev/PresentMon/blob/main/README-ConsoleApplication.md): presentation API-call cadence is not proof of actual display or rendered-frame cadence; display and latency metrics are separate.
- [NVIDIA DLSS](https://www.nvidia.com/en-eu/geforce/technologies/dlss/) and [DLSS 3 technical explanation](https://www.nvidia.com/en-us/geforce/news/gfecnt/20229/dlss3-ai-powered-neural-graphics-innovations/); [AMD FSR](https://www.amd.com/en/products/graphics/technologies/fidelityfx/super-resolution.html) and [AMD Adrenalin settings](https://www.amd.com/en/resources/support-articles/faqs/dh3-012.html): official controls are dependent on specific hardware/game/software, quality and latency tradeoffs.
- [OBS hardware encoding](https://obsproject.com/kb/hardware-encoding) and [advanced recording settings](https://obsproject.com/kb/advanced-recording-settings-guide): hardware encoder may relieve CPU load but output quality and compatibility differ.
- [Chrome performance settings and Memory Saver exclusions](https://support.google.com/chrome/answer/12929150?hl=en-EN): inactive tabs may be deactivated/reloaded; active/excluded sites must be protected.

### Verification and privacy

Input identity, paths, scene and equivalent local identifiers are not emitted in
aggregate results. No exporter, process, network or file operations are added.
The focused xUnit classes `AdaptiveFrameAcceptanceTests` and
`AdaptiveHardwareRouteDoctorTests` use invented synthetic receipts only. They
cover large conditional mathematical submission gains without positive native
claims; heavy multitasking regression and unknown protected data; noncomparable
sources/targets/coverage; variance, pacing regression, privacy; Game Reserve
scope and zero-op distinction; exact render route, target vs self memory budget,
verified controls, OBS/browser and other official paths. Real Windows/game/driver
measurements and the acquisition producer are still outstanding. They must be
validated independently before Opti can claim any performance effect.

## Current hardware context before native target capture exists

`Opti.Workflow.Monitoring.BrainHardwareReview.Evaluate` accepts the same actual
local `DiagnosticDecisionInput` and DEC result used in Brain's current review.
It requires an exact reference to the freshly collected analysis profile after
a fresh completed validated monitor window, with ≥80% covered CPU, RAM and
commit slots. The profile/review is at most two minutes old; the completed
window at most five. Individual collector timings must match once, without an
error; unrelated collector failure doesn't turn observed individual fields into
zero or authorize any change. An imported, stale, replaced, cancelled or
invalid profile/window yields only a new local review request.

This addendum deliberately does not feed the strict native or paired gate. It
provides the accepted current hardware facts plus a single precise review:
observed NVIDIA thermal restriction or an unverified high snapshot temperature
(ACPI zone is not a CPU temperature); known battery/AC source and explicitly
read power scheme/overlay/maximum; distinct reported graphics adapter inventory
and positive exact installed-game executable preferences, never selected/current
game identity; actual local system snapshot physical/commit headroom and the
covered window's CPU/commit average, kept separate. Empty preference or adapter
collection is not proof of no setting/device. Static dedicated capacity is not
usage, budget or residency. Target render, FPS, target VRAM occupancy/budget
and OBS activity stay unavailable. Retained hardware/storage event clues and
incomplete stability source coverage block speed-setting review; thermal concern
comes before power/graphics. An explicit AC economy mode/processor cap suggests
checking the current choice, not changing it or claiming an effect. Reported
multiple hardware adapters permit only inspecting the exact game's configuration
and independent route clues, not assuming which adapter renders the game.

For supported fresh Windows 11 hardware inventory, `SettingsPage.DisplayOverview`
can resolve to existing `Sources.DisplaySettings` (`ms-settings:display`) with
conditional instructions to locate Graphics. The advanced Graphics URI itself
is device-dependent; the current collector does not verify its availability.
For a read AC power-mode value under a known Balanced scheme the power overview
may resolve to `ms-settings:powersleep`. These are fixed closed-enum literal
navigation descriptors; only an explicit current user action via the existing
local `IViewModelServices.OpenPath` may launch the page. Other/unknown Windows
versions and incompatible or unknown scheme/setting provide no link. Exact OEM
control/UI availability and live target performance are not verified. Do not
open settings automatically or include the descriptor as a competing primary
mode. See [Microsoft supported Settings URI reference](https://learn.microsoft.com/en-us/windows/apps/develop/launch/launch-settings-app),
[per-app graphics choices](https://support.microsoft.com/en-us/windows/hardware/display-graphics/optimizations-for-windowed-games-in-windows-11)
and [power mode availability](https://support.microsoft.com/en-gb/windows/experience/change-the-power-mode-for-your-windows-pc).

The `BrainHardwareReviewTests` use synthetic input with genuine typed validation
and non-active game preference sentinel data; no real collector, setting page,
process, telemetry or Windows API is exercised. This is a read-only current
review with no fix/authorization/positive measured-effect field. The independent
strict paired acceptance module remains unchanged.
