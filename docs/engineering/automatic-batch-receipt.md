# FIX-23-01: stop automatic work after an uncertain fix receipt

This is a narrow safety contract for the existing automatic batch, not a new
optimizer or a validated native game experiment. The ordinary manually approved
Strategy batch keeps its existing policy.

- An automatic batch persists its exact session with AutoMode disabled and
  AutomaticApplyPending set before the first backend operation. The existing
  atomic session publication must succeed before attempting changes. Only a
  terminal workflow receipt may clear that marker and re-enable automatic
  progression; a failed publication leaves the previous pending, stopped owner.
  Older session JSON still defaults the new marker to false.
- The batch stops at the first returned failed/unverified fix, incomplete
  compensation or unrecorded requested readback evidence. Subsequent approved
  but unattempted fixes have explicit Skipped receipts, with no intent, write,
  retry or compensation of their own. Successful earlier changes retain their
  actual records. This is a boundary between existing fix executions; it does
  not subdivide a multi-operation fix or add automatic rollback.
- A zero-row failed receipt is not a successful no-op. No Maximum extras or
  automatic after-measure are started after the stopped batch. A result with
  no retained records does not offer a purported effect comparison. Known
  changes retain the existing explicitly reviewed History/rollback paths.
- Startup does not resolve an interrupted marker or resume its automatic work.
  New automatic/Strategy Apply and Home analysis for that unresolved owner are refused; unrelated manual tools are not changed. The existing
  explicit Home "Проверить снова" recovery checks the exact saved owner and
  accessible journal; it can close the interrupted session only after zero
  active owned records have been confirmed. This is not a claim that no
  Windows changes ever happened or that an effect was measured. Unknown
  history, ambiguous owner, active rows and unfinished A/B/reboot state
  remain unresolved. Explicit scoped History rollback remains available.
- The usual runtime readback and original-value journal guards remain in
  place. Additional SQLite readback-evidence marking retains its pre-existing
  opt-in boundaries; a requested but unrecorded marker is not a reason to
  repeat the setting. No BCD/security/driver policy, native capture gate or
  measurement-comparability/rollback algorithm is weakened.

These are in-process and saved-session guards, not a cross-process transaction
between the journal and the session file. A newer source/file version, journal
failure or incomplete publication remains a refusal. Offline synthetic tests
do not establish Windows behavior, game performance, release admission or the
future grouped recommendation engine's exact selection custody.
