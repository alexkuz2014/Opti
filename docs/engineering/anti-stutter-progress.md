# Opti Anti-Stutter: private candidate checkpoint

## Exact baseline

The supplied extracted source tree named `Opti-44d3c39e4f2d` matched all 735 blobs of the published 2.1.0 source (`6a133551`, tree `9e4accb1`) byte-for-byte, with no extras or missing files. The original `44d3c39` Git object and distribution binary ZIP are not established by that comparison. PR #10 at source tree `fa38035a` is an earlier Windows CI checkpoint, not a native Windows 11 acceptance test for the changes here. This isolated branch starts at `fd8d3366` (`e30faebb`) and retains the SAFE-03, DATA-02, EVID-01 and DATA-01 checkpoints. The separate WPF redesign `70bac469`, SET experiment `80bf654a`, and voice/design `r011` are unmodified and not merged here.

## P1: preview a saved report (read only)

- Desktop: **Фризы → Отчёт Stuttometer → Открыть отчёт JSON**. Import does not run the live diagnostic or create actions. It opens only the selected ordinary local JSON and shows a separate preview.
- CLI: `opti-cli stutter-import <report.json>` emits a small JSON summary on stdout and exits 0 for a structurally recognized preview, even if details are incomplete/unknown. Invalid, inaccessible or unsupported input returns 2, without echoing paths or source text. It runs before CLI profile/migration initialization.
- The first-party [format description](https://github.com/xdr0p/stuttometer#readme) identifies the GUI session JSON schema 1.1 separately from per-trigger, benchmark or JSONL exports. This independent parser recognizes an exact `session_schema` marker (string or JSON number) and a `reports` array of objects, within byte, token, depth and entry limits. Synthetic shapes cover both marker spellings. An authorized private GUI 0.16.2 export independently confirmed the actual string marker, the export timestamp and the `benchmark_summary` 1.5 envelope. Read the verified total separately from detail objects; do not infer missing events or interpret nested report hypotheses as Opti diagnoses.
- The number shown is the number of detail objects in the selected file, not a full trigger count or proof of distinct events. If coverage, frame timing or summary totals are not independently established, they remain unknown. Unknown is not zero; imported/Monitor-All reports cannot become a game FPS baseline, diagnose the machine or enter Apply/rollback.
- No raw input, path, title, process identity, recommendation text or command is returned, persisted or sent. No external executable, dependency or code from Stuttometer is bundled. JSONL and real-format replay require a verified source sample; private source data must not be checked into Git.

## Next acceptance gates (not passed by local tests)

| Phase | Gate |
|---|---|
| P0 Windows baseline | An authorized disposable Windows 11 VM: exact delivered artifact, first launch, UAC, declined deletion, read-only diagnostic, reversible owned change and rollback. Neither Windows Server CI nor cross-build substitutes for this. |
| P1 compatibility | One provided session 1.1 / tool 0.16.2 export is available for private offline replay. Other producer versions, JSONL, per-trigger exports, detailed timing/correlation and Windows file-picker acceptance are not covered. Keep synthetic regression fixtures in Git, not user data. |
| P2 capture | Bounded coordinator can be developed on fake/replay sources; real ETW ownership, denied/lost data and drain require an authorized Windows test. Do not wire the existing legacy kernel logger into the new path: its restart behavior is not a guarantee of tracing isolation. |
| P3 evidence | Measure the correct render adapter/target/segment with reliable time alignment and coverage. Self-process DXGI budget is not the target's budget, and UMA Local is not dedicated VRAM. Native fixtures are required for corroboration. |
| P4 actions | Disabled for imported/Monitor-All data. A future real trial requires separately authorized, freshly captured targeted evidence, scope, safe permissions, ownership, journal/readback and native rollback gates. |
| P5 release | Match exact artifact and Windows results, then physical A/B under controlled conditions. No FPS or runtime certification follows from this checkpoint. |
