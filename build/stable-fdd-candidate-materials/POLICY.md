# Stable candidate isolation (source only)

The standalone Python module is deliberately not called from any existing
workflow or promotion path. It creates no tag, upload, publish command, rights
approval, workflow or real version bump. It accepts a bounded exact candidate
byte set and independently supplied hashes. A caller must establish these pins
from an authenticated immutable CI run, attempt and artifact observation,
not simply trust a candidate-controlled manifest. Its result is never approval,
even when the check passes. Tests are synthetic.

Before any actual candidate assembly:
1. Review exact new source, set literal 2.4.0 and make legacy ETW hard-off
   independent of version. Disable all experimental link/native capture/raw
   export/public updates; test overrides and dependency graph.
2. Run actual ordinary+DEV full tests and Windows hidden WPF/DEV report
   boundaries. Run distinct opt-in read-only passive/own workload and actual
   hardware/security/owned process proof. Capture positive test counts and
   the exact known markers; timeout/skip is not success.
3. Produce the new evidence schema with independently inspected exact
   source/CI/artifact identity, not self-reported booleans. Existing preview
   receipt is intentionally incompatible. This module is a thin consumer;
   the trusted hosted proof adapter is not implemented here. It cannot
   independently prove test execution, signer identity or a legal conclusion.
4. Verify actual FDD bundle inventory and exact notice provenance separately;
   package model here checks only identity, presence and consistency of retained
   evidence and notices, not completeness of legal obligations. The historical
   SQLite provenance point needs review. Include complete applicable licenses
   and notices, project redistribution rights, approved privacy materials,
   exact archive and SHA-256. No SCD/SDK runtime packs. User-facing instructions
   disclose official external .NET runtime and unsigned executable.
5. Independent candidate review and separate rights review for agreed audience.
   Only a separately authorized promotion design could use authenticated
   immutable source/run/attempt/artifact/digest pin with no rebuild/relabel.
   Do not broaden old preview gates or treat this module's return as approval.

## Candidate producer source (separate reviewed hosted template only)
`stage-24-stable-fdd.ps1` accepts exact checked-out head/tree and the three
positive dependency heads (product, passive, hardware), plus the bounded typed
hardware receipt produced by the isolated read-only job. It requires a newly
opened same-repository draft on first hosted Windows x64 attempt. The caller
must separately pin exact reviewed predecessor, base ref/commit, sole workflow
addition and head. It publishes only locally into an absent RUNNER_TEMP stage,
builds the exact two FDD variants with experimental capture off, uses separate
stable-only metadata and inventory checks, executes the existing isolated
hidden WPF and synthetic DEV report boundary, and requires actual own read-only
workload evidence. The stage must not be invoked without independent approval
of that exact hosted candidate workflow.

The output directory is `test-artifacts/`. Top-level exact set:
- Opti-2.4.0-candidate-win-x64-fdd.zip
- stable-candidate-receipt.json
- STABLE-CANDIDATE-SHA256SUMS.txt
- evidence/
- notice-materials/

`stable-fdd-producer.py verify-retained` repeats the retained-byte consistency
check, including full inventory and selected notices. No raw TRX, process data,
profiles or generated DEV report is retained. The candidate receipt is not a
promotion receipt. Hardware/passive/full test execution is established by the
separate reviewed workflow gates, not by accepting untrusted JSON locally.
The hosted producer cannot know its future artifact ID: it writes null and
requires independent artifact identity after retention. The separate
`verify_candidate` entry consumes externally authenticated immutable artifact
ID and byte pins; this is still not authority to publish. The independent
review must bind full receipt/evidence/notice hashes to that artifact, not
just the minimal gate's six inputs.

The producer, metadata inspector and inventory have only source/static tests
here. They have not yet built a Windows stable candidate.

Stable-only timeout handling never reacquires a PID or calls Stop-Process.
On a hidden UI or DEV-report timeout the stage fails closed and leaves process
cleanup to isolated hosted runner teardown. The old preview helper is unchanged.
The own-workload proof uses a bounded UTF-8 TRX with DTD/entities refused, exactly
one passing test definition/result/counters and three unique positive per-result
stdout markers. There is no console fallback. This parser does not prove passive
Brain execution: the passive positive field depends on the separately reviewed
actual passive job, and the stage's matching-head strings are not independently
authenticated evidence. Exact package composition is two tested binaries, the
three mandatory candidate documents, notices/licenses and checksums; no optional
or uninspected CLI executable.
