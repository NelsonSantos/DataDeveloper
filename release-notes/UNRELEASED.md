# Release Notes — Unreleased

## Summary
- **#99 test: fix the hang in the SSH host key verification tests** (https://github.com/NelsonSantos/DataDeveloper/pull/99)
  - The fake SSH server and prompt in `SshHostKeyVerificationTests` counted attempts/questions with non-atomic increments, while two tunnels open concurrently on the thread pool. A lost update could leave `server.Attempts` at 1, so the unbounded `while (server.Attempts < 2)` loop in `TunnelsToTheSameServer_AskOnlyOnce` never ended (it hung the Windows CI test host).
  - Counters now use `Interlocked`/`Volatile.Read`, and the attempt index passed to `KeyPerAttempt` comes from the atomic increment.
  - The wait loops use a `WaitUntilAsync` helper with a 10 s timeout, so a regression fails instead of hanging the run.
  - `SshTunnelService` is unchanged; the problem was in the test fakes.
- **#96 feat: make the Schema Explorer toolbar collapse to icons when narrow** (https://github.com/NelsonSantos/DataDeveloper/pull/96)
  - Add a reusable `CompactToolbar` control that hides button labels (icon-only) when the icon + label layout does not fit the available width, fixing the overlapping buttons in a narrow Schema Explorer.
  - Move the repeated toolbar button visuals into shared styles (`toolbar-button`, `toolbar-label`) in `App.axaml`.
  - Add name tooltips to all Schema Explorer toolbar buttons.
  - New query now follows the other buttons instead of being right-aligned.

## Included Commits
- 5f09755 Merge pull request #96 from NelsonSantos/feature/schema-explorer-toolbar
- 41b4c92 Merge remote-tracking branch 'origin/main' into feature/schema-explorer-toolbar
- 6868178 Merge pull request #99 from NelsonSantos/feature/ssh-host-key-test-hang
