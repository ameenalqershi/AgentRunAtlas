# MON-01 — committed session monitoring

> The first part describes the running host. The increments below it keep the original record of the reducer, the store and the scheduler.

## In the host

`ProjectRuntime` owns the sources of one project. Each loop works alone, so a damaged log does not stop file, plan or Git observation.

| Work | Interval | Limit |
|---|---|---|
| Read approved logs | 1 s | Bounded batches for each source and turn |
| Find new logs | 5 s | |
| Reconcile files | 1 s with native notices, 5 s without; full check every 30 s | The explorer says when it is incomplete |
| Read Git | 15 s | Limited history |
| Apply retention | 1 h | 30 days by default |

- Turn boundaries come only from a log. Hooks add session end and attention, and share the identity of a tool call with the log.
- A session without a report for 15 minutes becomes *stale*, and its unresolved work *unknown*. It never becomes completed.
- A finished history is marked as historical at first read, so an old session does not look active.
- A session keeps 512 work items. Older finished work is compacted and counted. Open work is never removed.
- A write to a file that belongs to the project is stored under a keyed identity. Its name is resolved from the project's own file list, so a path outside the project is counted and not named.
- One sequence for each project orders all committed activity. A reader that asks for a removed position is told to read the snapshot again.
- Two sessions that touched one component within four hours are a handoff *candidate*. Writes to one file within 30 minutes are a conflict *candidate*.

Measured times and sizes are in the [benchmarks](../benchmarks/README.md).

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

Each work item has its own last live observation time. Fresh activity in a different
turn cannot make historical or stale work appear running again. A regression scenario
first reproduced the incorrect revival and now verifies both historical and stale
work alongside fresh activity. Inferred tool results retain their original turn even
after another turn starts, and a feed cannot close another feed's inferred turn.

The core checkpoint `350c2d5` passes four focused scenarios for Stop/SessionEnd,
timeouts, history/resume/clock movement, late events and detached subagent/parent scope.

`AgentRunAtlas.Monitoring/SessionMonitorStore.cs` commits the projection, event
fingerprints and feed position in one SQLite transaction. A private 32-byte owner
key authenticates persisted state and positions. Each feed uses monotonically
advancing positions. Identical replay is idempotent and conflicting replay fails.
Copies from other feeds do not refresh inactivity time. Provider, device, project
and session form the full storage scope. Bounded capacity failures roll back the
entire page. The database requires a private, owner-controlled directory.

The storage increment `0be785e` passed all eight CI workflows on Linux, Windows
and macOS, including [monitoring scenarios](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/49029228855).
Local scenarios cover transaction abort and concurrent retry, cross-scope identity
collision and restart, authentication, cancellation and capacity rollback.

`CommittedProviderFeed` maps authenticated journal receipts into monitoring events.
Codex preserves native turn IDs. Claude turn boundaries use the start effect ID as
an explicitly inferred turn ID, and attribution is confined to the same feed.
Claude Stop and interruption never imply SessionEnd. Task-list metadata does not
assert session completion. The whole Claude receipt is consumed atomically.

`MonitorScheduler` accepts up to 128 explicitly supplied feeds and consumes them
round-robin with a page budget. Initial catch-up defaults to historical observations.
The host explicitly selects live observation after catch-up and controls polling
cadence. Cancellation leaves the last committed position available for restart.
Feed IDs bind to the private provider journal scope and approved root.
Deduplication compares normalized event IDs within the full session scope. Claude
currently scopes those IDs to source generation, so copied history in a replacement
source remains separate evidence. Hook/log correlation needs the ADP-03 contract.

`AuthorizedSourcePump` reads one bounded batch from an existing authorized catalog.
It rechecks native identity on every content open. Codex commits the entire reader
batch. Claude commits individual complete receipts and resumes at the last durable
receipt if a later receipt fails. Malformed input produces explicit gaps. Partial
records retain the last safe cursor, and truncation requires a new generation.

Two provider scenarios use actual synthetic files, native catalogs, production reader,
provider journals, scheduler and monitor storage. They cover historical catch-up,
fairness, cross-provider isolation, inferred Claude turns, failed Codex tools, Stop,
recovery after deleting source files, private-field omission, malformed gaps, partial
append and truncation. Two process-termination cases kill a child immediately before
or after SQLite commit and verify that state and consumer position recover together.
These scenarios do not establish physical power-loss durability.

The host must provision private database paths and owner keys, preserve explicit
source authorization, and choose source order before ingestion. The scheduler orders
committed feeds and does not invent a total order across unrelated source files.
Persistence of the host's discovery registry, continuous polling, shared EVT/API
publication, UI composition and archive/retention remain integration tasks. Provider
versions that omit run IDs keep run identity unknown. No run is inferred from a turn.

Reproduce: `dotnet test tests/AgentRunAtlas.UnitTests/AgentRunAtlas.UnitTests.csproj -c Release --filter FullyQualifiedName~SessionMonitoringScenarios`.
No line/branch percentage target is introduced. Passing these scenarios is not an
independent review or an end-to-end product release.

Run the durable scenarios with
`dotnet test tests/integration/AgentRunAtlas.Monitoring.Tests/AgentRunAtlas.Monitoring.Tests.csproj -c Release`.

The final local verification passes 75 unit cases, including six monitoring cases,
and seven integration cases. CI for each exact revision is linked in PR #76 and #9.

## Host composition

The following fragment assumes a catalog that was constructed with explicit owner
authorization, a discovered source and provisioned private paths and key. Repeat
bounded reads while processing backlog, then let the host control polling cadence.

```csharp
await AuthorizedSourcePump.CodexAsync(catalog, source.Generation, privateJournal, cancellationToken);
using var journal = catalog.CreateJournal(source.Generation, privateJournal);
using var store = new SessionMonitorStore(privateMonitorDatabase, ownerKey);
var feed = CommittedProviderFeed.Codex(journal);
var scheduler = new MonitorScheduler(store, [feed]);
var result = scheduler.Drain(clock.GetUtcNow(), pageBudget: 32, historical: true,
    cancellationToken: cancellationToken);
var view = store.Read(feed.Session, clock.GetUtcNow(), TimeSpan.FromMinutes(1));
```

Create Claude journals through `ClaudeSourceCatalog.CreateJournal` and wrap them with
`CommittedProviderFeed.Claude`. Retain the same private key and authorized scope across
restarts. Recreate the scheduler freely, since its durable positions belong to the
store. A host may request live observation after completing historical catch-up.
`BudgetReached` means the caller should allow another bounded pass, and does not
prove that more data exists.
