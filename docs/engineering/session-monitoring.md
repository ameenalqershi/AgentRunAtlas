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

First checkpoint: four focused core scenarios exercise Stop/SessionEnd, timeouts,
history/resume/clock movement, late events and detached subagent/parent scope.
Next: durable projection plus consumer checkpoint, authorized discovery and committed
Claude/Codex journal integration, with actual SQLite and restart scenarios.

Reproduce: `dotnet test tests/AgentRunAtlas.UnitTests/AgentRunAtlas.UnitTests.csproj -c Release --filter FullyQualifiedName~SessionMonitoringScenarios`.
No line/branch percentage target is introduced. Passing these scenarios is not an
independent review or an end-to-end product release.
