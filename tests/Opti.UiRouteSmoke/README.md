# Hosted Windows route fixture (separate engineering test)

This project is not a product mode, dependency of the shipped application, release
artifact, native benchmark, or replacement for the existing package --smoke-ui
layout check. It references the real compiled WPF shell/views, actual view models
and the existing Opti.Tests local fake services/synthetic profile.

The fixture uses an explicit STA console entry and its own plain WPF Application.
It never constructs the product App, even a subclass, because Startup could be
dispatched while pumping WPF. It seeds the root styles from the exact embedded
source App.xaml ResourceDictionary, excluding the Application class and startup
properties, and assembly-qualifies only the local converter namespace. The actual
shell/views still load their unchanged compiled BAML. This isolates the route test
from package startup; the existing package smoke separately covers compiled root
resources. It never constructs WindowsAppServices,
initializes/reopens a real GUI session, starts the real game monitor or uses native
measurement/rollback/scheduler backends. Its only session/report writes are in its
uniquely created synthetic subdirectory under the disposable runner temp. WPF
may read system theme/window metrics and the real Home view's read-only disk label;
the fixture does not export those labels or touch the default Opti data directory.

## Exact engineering run (not enabled by a normal product build)

After separately reviewing and pinning the actual source revision/tree in a
same-repository pull request, use an isolated GitHub-hosted Windows x64 runner,
first attempt only. The runner must enforce its own job timeout and never
auto-retry this separate fixture. Restore/build using the normal reviewed
dependency policy:

    dotnet build tests/Opti.UiRouteSmoke/Opti.UiRouteSmoke.csproj -c Release -p:OptiBlockUnsafeLegacyEtw=true -p:OptiIncludeExperimentalCapture=false

Set OPTI_WPF_ROUTE_SMOKE=1 **only** for the approved engineering invocation, then:

    dotnet run --project tests/Opti.UiRouteSmoke/Opti.UiRouteSmoke.csproj -c Release --no-build -- --ci-wpf-routes

Require exit 0 AND the exact single final PASS marker:

    PASS: actual bound WPF shell/control automation invoked synthetic consent, monitor, result, detail, history and recovery routes; no real backend or settings write.

The fixture refuses ordinary local execution, wrong OS/architecture, non-hosted
workers, non-PR context and reruns. The caller must independently verify the
actual approved source revision/tree; setting environment variables is not
authorization to run this on a user's computer. No release workflow is modified.

## What this can demonstrate once run

- Actual compiled MainWindow/PageHost/HomeView and the bound primary button
  receive an in-process WPF ButtonAutomationPeer invocation (not a direct
  view-model command call). Fake consent decline does not start anything; a
  second accept reaches the injected bounded synthetic monitor exactly once.
- Actual committed controls expose Invoke/ExpandCollapse, visibility, enabled
  state, tab eligibility and logical focus. The running Stop control is bound;
  the fake monitor completes without a real capture. No review/apply affordance
  appears without an accepted plan.
- Actual result disclosure and HTML action invoke their existing commands,
  save only synthetic local HTML and hit the fake open-report boundary, not a
  browser. Actual rail History opens the empty history page; unavailable
  Comparison is not an actionable page. Actual global result action returns
  to the loaded Home result.
- An explicitly seeded synthetic pending-reboot owner opens the actual
  recovery Apply page through its visible action; Later returns Home while
  preserving the pending owner, no restart, no setting writes or scheduler call.
- Physical keyboard/mouse, actual rendered native confirmation dialog,
  external UIA clients, screen reader, pixels, DPI/theme acceptance and
  hardware/game performance are NOT established. No mouse or keyboard input is
  injected; in-process result-reader keyboard focus is reported separately if
  the hosted desktop exposes it. The focus eligibility/logical checks remain
  useful without an interactive desktop.

Build success on another OS is only cross-compilation, not this native result.

## First hosted attempt and local resource-parser correction

The first dedicated attempt (#23, job 161522592215) compiled successfully, but
returned exit 1 during synthetic setup/cleanup; no positive route marker was
emitted. The original source-only namespace transform changed the XML prefix
declaration without changing the existing expanded converter element names.
A portable regression against the exact product App.xaml confirms five old
unqualified converter names remained in the original serialized dictionary.
The corrected pure transform rewrites the five expanded names (and any same
namespace attribute names/declarations), preserves other resource names and
values, and still excludes the product Application and its startup properties.

The first failure did not retain an exception category, so this source defect
does not identify its exact native failure cause. The local correction reports
closed setup/route stage and category codes, never raw exception text, paths
or stack traces. The parser tests can run on any supported .NET host; a separately
reviewed first-attempt Windows proof of this revision is still required. Do not
retry the old workflow or claim the original native result passed.

## Second hosted result and local observation-clock correction

The second approved #23 attempt (job 161526723234) passed the exact source
preflight, Windows build, and five XML regressions. Real bound CTA invocation
declined and then accepted the fake consent; the synthetic monitor started once
and the actual running Stop control was bound. The fixture then failed at
[PublishResult] [synthetic-result-published] with no positive full-route marker.

The previous fake returned a five-minute aggregate after the gate released in
seconds, backdating StartedUtc and using the real MonitoringClock. The unchanged
Brain runner rejects pre-request starts or declared elapsed duration differing
from its independently observed monotonic time by more than five seconds. The
portable VM regression proves that an internally consistent but backdated,
one-second fake window is rejected, leaving no result; the same metric rows
with a shared synthetic wall/monotonic clock advanced by exactly five minutes
produce one accepted RadarUnavailable window, visible-result state and an
explicit local HTML request through the fake boundary, with no tuning owner or
settings writes.

The corrected standalone fixture uses that same tested fake clock/provider.
It is not a native performance measurement, does not alter Windows time, and
does not weaken the real observation validation. Neither prior hosted failure
is a pass; a further native attempt would need separate approval and exact
updated workflow pins.
