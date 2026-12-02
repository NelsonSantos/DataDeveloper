# Release Notes — Unreleased

## Summary
- **#99 test: fix the hang in the SSH host key verification tests** (https://github.com/NelsonSantos/DataDeveloper/pull/99)
  - The fake SSH server and prompt in `SshHostKeyVerificationTests` counted attempts/questions with non-atomic increments, while two tunnels open concurrently on the thread pool. A lost update could leave `server.Attempts` at 1, so the unbounded `while (server.Attempts < 2)` loop in `TunnelsToTheSameServer_AskOnlyOnce` never ended (it hung the Windows CI test host).
  - Counters now use `Interlocked`/`Volatile.Read`, and the attempt index passed to `KeyPerAttempt` comes from the atomic increment.
  - The wait loops use a `WaitUntilAsync` helper with a 10 s timeout, so a regression fails instead of hanging the run.
  - `SshTunnelService` is unchanged; the problem was in the test fakes.

## Included Commits
- 6868178 Merge pull request #99 from NelsonSantos/feature/ssh-host-key-test-hang
