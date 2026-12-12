# MON-01 — committed session monitoring

[Issue #9](https://github.com/ameenalqershi/AgentRunAtlas/issues/9) · [Trello](https://trello.com/c/jAw0fCe1).

This branch builds on Codex/reader revision `29fadc51c35823d5cb436403178ac2b56a5bdf0e`
and integrates the existing Claude dependency `9ac61fe995d0ccf3a0736f27edf0b25c050f2a64`.
Both dependency heads had passing CI. Their original branches remain unchanged;
independent acceptance and authorized merge remain pending.

`Runtime/Monitoring/SessionProjection.cs` is a provider-neutral, bounded reducer.
It keeps session, run, turn, tool and subagent state separate. Its input is committed,
normalized metadata; it has no filesystem, network, SQL or provider-schema dependency.
Effects describe reported activity, never verified completion or agent quality.

| Input | Result |
|---|---|
| Discover/session metadata | Scoped identity and parent/fork relationship; no implied work completion |
| Run/turn/tool starts | That entity is running; IDs never alias across entity kinds or session scopes |
| Turn Stop | Turn ended; unresolved tools become unknown; session and run remain distinct |
| Explicit SessionEnd | Session ended; unresolved work becomes unknown, never completed |
| Session resume | Session may become active again; terminal work IDs remain terminal |
| Timeout | Visible session and unresolved work become unknown; reported history is preserved |
| Late terminal for an older turn | Older work can finish without stopping the current turn |
| Late start for terminal work | Ignored without refreshing inactivity time |
| Detached subagent | Remains separate when the parent turn stops; ending is not proof of success |
| Gap or scope loss | Unknown state and cleared current attribution |
| Historical replay | Reconstruct history without claiming recent activity |

Host observation time controls inactivity; provider time is retained separately and
used only to avoid regressing known reports. A backward host clock is visible as
uncertainty. The reducer retains at most 512 work items per session and stops at
capacity instead of silently evicting evidence. Archival is separate work.

The core checkpoint `350c2d5` passes four focused scenarios for Stop/SessionEnd,
timeouts, history/resume/clock movement, late events and detached subagent/parent scope.

`AgentRunAtlas.Monitoring/SessionMonitorStore.cs` commits the projection, event
fingerprints and feed position in one SQLite transaction. A private 32-byte owner
key authenticates persisted state and positions. Each feed uses monotonically
advancing positions. Identical replay is idempotent and conflicting replay fails.
Copies from other feeds do not refresh inactivity time. Provider, device, project
and session form the full storage scope. Bounded capacity failures roll back the
entire page. The database requires a private, owner-controlled directory.

Three local SQLite scenarios pass on Linux for transaction abort and concurrent
retry, cross-scope identity collision and restart, authentication, cancellation and
capacity rollback. The dedicated CI workflow retains TRX results on Linux, Windows
and macOS. Provider consumption and scheduling are the next increment in PR #76.

Reproduce: `dotnet test tests/AgentRunAtlas.UnitTests/AgentRunAtlas.UnitTests.csproj -c Release --filter FullyQualifiedName~SessionMonitoringScenarios`.
No line/branch percentage target is introduced. Passing these scenarios is not an
independent review or an end-to-end product release.

Run the durable scenarios with
`dotnet test tests/integration/AgentRunAtlas.Monitoring.Tests/AgentRunAtlas.Monitoring.Tests.csproj -c Release`.
