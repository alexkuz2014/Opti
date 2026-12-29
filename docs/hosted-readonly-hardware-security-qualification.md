# Isolated hosted read-only qualification (not a product release)

Source-only test entry `Opti.Tests.WindowsBrainHardwareSecurityReadOnlyTests`, exact
three independent Fact methods. Ordinary runs do not collect anything and produce
no positive marker unless `OPTI_BRAIN_HOSTED_READONLY_QUALIFICATION=1`. The gate
also rejects non-Windows, non-x64, non-GitHub-hosted and old Brain/monitor opt-ins.
Environment strings are guardrails, not proof of trusted infrastructure; exact
source/test/workflow review, isolated hosted job and explicit approval are required.

- `OptInHardwareSnapshotActualMemoryAndTypedOptionalCoverage`: real
  HardwareBehaviorSnapshotService; all four actual K32 memory counters required,
  ordered within the read interval. CPU WMI, physical-disk WMI, power and ACPI
  may be partially observed or absent. GPU temperature, GPU power, fan and CPU
  package temperature are deliberately unavailable.
- `OptInSecurityStatusAndRetainedEventsTypedCoverage`: real WindowsSecurityEvidence;
  bounded Security Center/Defender current/retained-event source states.
  Unavailability is legitimate and never establishes healthy/dirty or clean
  machine. No active scan, service change, driver, updater or remediation.
- `OptInActualOwnedTestHostSameHeldPair`: narrow private test-only filter of real
  native enumeration; only the **already-running test host itself** may be opened
  using the existing read-only provider. Requires actual one same-held-lifetime
  pair, valid CPU capacity rate (measured zero valid) and positive private commit
  endpoints. No launched/mutated target, artificial CPU load, ranked global scan,
  or inference from a basename. It qualifies only this owned read path and not
  the product's arbitrary cohort, protected applications, idle causation, game
  frames, optimization or performance effect.

No raw machine identifiers, timestamps, PID/path/name, driver/security event
payload, exact counter values or raw logs/reports are intended for delivery.
Only closed typed receipt markers (enum availability, count of measured fields,
and own pair fixed counts) from each successful exact test are eligible:
`OPTI_HOSTED_RO_HARDWARE_V1`, `OPTI_HOSTED_RO_SECURITY_V1`,
`OPTI_HOSTED_RO_OWN_PAIR_V1`. The hosted validator must independently verify
exact source/workflow, exact three distinct passed FQNs/counters, one matching
marker per result and no unexpected/duplicate marker; absent gate or marker is
not qualification. No raw artifact/summary, no raw command stream; job-level
timeout and no retry. A security receipt with all unavailable states is a typed
read attempt only, not a positive Defender/Security Center measurement.
