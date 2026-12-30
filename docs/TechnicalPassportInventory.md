# Technical passport inventory (share-safe projection)

**Status:** source-only; ordinary/DEV integration and real Windows collection not yet
qualified by this slice. No independent hardware probe, process inspection, network
request, vendor executable or change to the user's system.

## Entry and provenance

The existing accepted local analysis owner calls
`TechnicalPassportInventory.Capture(AnalysisResult?)` once, while the accepted
snapshot is stable, and retains only its detached typed result. Do not pass an imported
profile / FromProfile result or reread a later mutable analysis during export.
The caller must bind the exact local result to the existing owner/lifetime acceptance.
`AnalysisResult.Profile`, `Timings` and their contents are public mutable DTOs:
a successful collector timing is not a cryptographic provenance receipt. Capture
only checks exact fixed successful unique collector names (max 128 timings, null
error, elapsed 0–10 min); it cannot establish native origin itself.

Each category is qualified independently; an unavailable/failed/ambiguous category
or invalid/default datum remains unknown, not zero. Some collector methods catch
sub-errors; board/driver categories check their fixed error prefixes without exporting
the error. Successful timing says the collector returned, not that every sensor is
available. No arbitrary collector errors, process names, event text, raw profile labels,
path, serial, hardware identifier, user/account, volume letter, display identifier,
PnP ID, MAC/IP or machine name are stored in the projection.

## Fields and limits

- CPU: Win32_Processor model family, first CPU current/max reported MHz; topology
  is the collector's sum, not a particular device. Zero/missing/inconsistent topology
  and clock zero are unknown. WMI reported max is not measured turbo or thermal state.
- Board/BIOS: Win32_BaseBoard producer + recognized board model grammar;
  Win32_BIOS dotted version when safely recognized. No opaque board/BIOS part
  numbers, serials or arbitrary OEM strings.
- OS: reported Windows product consistent with build, fixed known edition,
  recognized release version; build/UBR individually bounded (zero UBR unavailable).
  Do not include registration owner, custom build clues or install date.
- GPU: DXGI dedicated MiB (positive only, not free memory or capacity available
  to a game), typed vendor, recognized model family. The existing WMI GPU driver
  join is by name; duplicate names omit the per-row driver version. Shared GPU memory
  is explicitly unknown; current profile has no qualified shared-memory field.
- RAM: physical total / available MiB (explicit available zero valid), module
  capacity MiB and WMI configured/rated MT/s. No slot label or part number.
- Storage: Windows Storage disk type, recognized model, size, health,
  reliability-counter wear/temperature / normal temperature limit when present.
  DiskCollector overwrites **system row size with the system volume size**;
  only a unique explicit local volume read supplies that size. The public
  VolumeSpace.SystemReading checks ambiguity and exact available bytes are
  required to report free space. Non-system free bytes remain unknown rather than
  summing unqualified partition-to-physical-disk associations. A known zero
  available value differs from an absent read. Wear is provider value 0–255,
  not remaining lifetime; temperature limit is not a historical peak.
- Displays: explicit bounded resolution/refresh; compatible maximum shown only
  with the in-process exact local observation receipt, not just imported numbers.
- Drivers: unique typed category/version pairs, no device name, manufacturer
  free text, hardware ID, date or path. Version must be bounded dotted numeric;
  all-zero, oversized/opaque or IPv4-shaped strings are rejected.

All model labels are generated from strictly bounded, anchored known family
patterns and fixed vocabulary; unrecognized products are omitted instead of
redacting and echoing arbitrary WMI/import strings. This is intentionally incomplete,
not a hardware catalog or validation of a genuine manufacturer/model/publisher.
A value crafted to resemble a permitted product family or numeric version could
still pass its syntax; owner-bound local source and no arbitrary free-form output
are required. The report is designed to minimize identifiers, not claim anonymity:
hardware combinations can remain distinguishing.

Limits: GPU 8, RAM modules 16, disks 16, displays 8, driver unique pairs 32 (raw
driver rows at most 512), per-source timing 128, collector error count 256.
Oversized groups omitted, not truncated and represented as complete.

## Rendering

`TechnicalPassportInventoryHtml.Append(StringBuilder, TechnicalPassportInventory?)`
appends a static section with encoded cells, no links/scripts/includes or external
content. Max fragment UTF8 size 24 KiB; if unexpectedly exceeded render a fixed
unavailable note instead of truncating markup. This fragment is separate from the
existing measured time-window report; do not imply simultaneous observation or
performance improvement. Parent report retains its own full-file size gate.

## Verified source basis

Read-only exact local source hashes match immutable product source
577019d1ac58cc8e74ef0d75795a130641356767 for SystemProfile, SystemAnalyzer,
HardwareCollectors, SystemCollectors, DriversCollector and ICollector. Latest
source-only swarm checkpoint a2bddee/dfeaaf did not change these paths.

Portable .NET 10 Roslyn build/execution used actual full Core source, exact
AnalysisResult DTO declaration extracted from the verified SystemAnalyzer source,
actual ICollector/CollectorTiming and cached xUnit assertions. Six direct test
methods passed; the manual cross-framework references produce CS1701 warnings
only. This is not a full normal/DEV build, native WMI run or combined report test.
