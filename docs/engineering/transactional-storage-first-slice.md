# EVT-01 — SQLite transaction first slice

Related: #19. Stacked on SEC-01 PR #67; the base is provisional, not an accepted security boundary. MON-02 is deliberately not modified or integrated.

## Contract

A trusted, authorized caller supplies a source scope (device, project, provider, generation), expected and next cursor, and 1–1,024 immutable normalized events. Events must be in ascending source position within the range and belong to that scope. The store does not read files or accept raw provider strings. The caller must account for all bytes; rejected-range receipts and reader integration remain pending.

An immediate SQLite transaction inserts events with stable deduplication keys, increments a minimal per-source session event-count projection, stores a batch fingerprint, and advances the cursor. Full synchronous mode is requested on each connection. The result is returned only after commit. A repeated identical batch is acknowledged without another insertion; the first ingestion timestamp wins. Conflicting metadata in a replay is rejected. Stale cursor writers are rejected. The persisted cursor returned for an old replay can be ahead of that replay range; consumers must not regress their checkpoint.

```mermaid
flowchart TD
 A[Authorized normalized batch] --> B[Validate scope, order, range, size]
 B --> C[Begin immediate transaction]
 C --> D{Prior batch?}
 D -->|Same fingerprint| E[Replay; no mutation]
 D -->|Different fingerprint| F[Conflict; no mutation]
 D -->|No| G{Expected cursor matches?}
 G -->|No| H[Stale; no mutation]
 G -->|Yes| I[Insert events and count projection]
 I --> J[Batch receipt and cursor]
 J --> K[Commit]
 K --> L[Return committed cursor]
 I -->|Failure| M[Rollback]
 J -->|Failure| M
 K -->|Failure| M
```

The reference AgentTrail at 3785d4ea62ca58b9ded853b2e4c3b99f12c02c97 writes a JSON state file periodically. This slice tests transactional rollback and reopening; it does not establish production durability, performance superiority, power-loss tolerance or zero loss.

## Qualification

Run the dedicated storage tests with the pinned SDK and locked dependencies:
```sh
dotnet restore tests/integration/AgentRunAtlas.Storage.Tests/AgentRunAtlas.Storage.Tests.csproj --locked-mode
dotnet test tests/integration/AgentRunAtlas.Storage.Tests/AgentRunAtlas.Storage.Tests.csproj -c Release --no-restore
```

Pending: source authorization and secure DB provisioning, explicit rejection receipts and byte coverage, connection to the stable MON-02 commit port, lifecycle projections and late-event semantics, committed notification, retention and migration policy, disk-full and process-crash fixtures, cross-platform results and independent review. The count is source-generation scoped, not a consolidated lifecycle. Test-trigger rollback is not a real disk-full or crash test. No issue closure or merge is authorized.
