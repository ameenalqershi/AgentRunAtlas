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

## Second slice — strict source coverage and crash qualification

The v2 preview schema replaces the v1 draft. No released migration contract exists; existing v1 files are rejected, not silently reinterpreted. Keep backups and do not use production files with this preview.

Every byte in a proposed cursor advance must be covered by ordered contiguous nonoverlapping ranges. Each Event range must match exactly one normalized event at its start. Empty/invalid/oversize/ignored/rejected ranges contain only positions and an enum; no raw payload. Rejection-only batches are valid. The discard flag is persisted and checked with the offset, and a continuation in discard mode must start with an oversized range. Batch fingerprint includes coverage and both cursor flags. This one-event-per-range contract requires adapter review for multi-effect provider records.

A source-generation-scoped latest explicit session observation is projected atomically; older source timestamps cannot overwrite it, ties use source position, unknown timestamps do not invent observation time. Evidence stays reported/observed/inferred. This is not a consolidated lifecycle state machine or an independent completion claim.

SQLite quota tests set max_page_count to 32 and assert actual SQLITE_FULL (13), then reopen and retry. This is real SQLite allocation failure, not a physically full disk. Separate child process fixtures kill the process immediately before or after the actual commit; marker proves the targeted checkpoint was reached, reopening proves cursor, range and projection all rolled back or persisted. It is not a machine power-loss test. Internal commit probe is used solely by the test assembly. Dedicated storage tests: 13 passed locally.

Pending: integration with stable MON-02 commit port and provider normalization, durable notification consumer/API-01, consolidated run/turn projection and retention policies, production DB directory authorization, cross-platform CI and independent acceptance. Never acknowledge 202 HTTP admission as durable storage. No change to MON-02 branch, files or card.

## Committed pull feed and maintenance reconciliation

ReadCommittedPage returns a consistent source-scoped committed watermark and bounded ordered ranges with validated normalized events. Rejections advance the consumer offset without exposing payloads. Uncommitted data remains invisible; malformed persisted identities, gaps and missing event rows fail closed. VerifySessionCounts checks the persisted count projection against committed rows and reports inconsistency without silently changing evidence. A unique scope/position index supports the feed. API-01 remains responsible for authorized delivery (REST/SignalR), subscription and client checkpoints. This is a pull feed, not a running publisher.

15 Linux integration cases pass, including a reader accessing the previous snapshot inside the pre-commit probe, pagination, project isolation, rejection receipts and deliberate corruption detection. The full independent review and production provider integration gates remain open.

## Scoped run and turn observations

The v3 preview schema adds durable latest explicit run and turn observations, keyed by source scope, session, run and turn. A newer explicit source timestamp wins; equal timestamps are ordered by source position. Unknown timestamps cannot replace an explicit observation. The original normalized event and its evidence remain authoritative; the observation is not a verified work state or an inferred valid lifecycle transition. Restart, project/generation isolation, late arrival and rollback are covered in 17 passing Linux storage cases. Prior v1/v2 preview databases are rejected rather than silently upgraded; a supported production migration and retention policy remain release gates. No existing database is deleted or modified by this schema decision.

## Versioned upgrade evidence

The v2-to-v3 upgrade now rebuilds work observations from validated, bounded normalized metadata, inside a single immediate SQLite transaction. It preserves events, ranges, receipts, cursors, and replay identity; corrupt legacy metadata aborts the migration and leaves the old schema and cursor intact. v1 lacks the required byte-coverage ledger and remains explicitly unsupported, without destructive fallback. The previous v2 rejection described above is superseded by this implementation. Nineteen local integration tests pass, including successful upgrade and atomic rollback on corrupted legacy data. Archive/retention lifecycle is owned by EVT-02; no automatic history deletion is enabled here.

## Structural coverage reconciliation

VerifyCoverage validates a snapshot of each source scope: the durable cursor equals the end of the contiguous ranges and receipts; no gaps, overlaps, invalid range kinds, orphan events or mismatched accepted/rejected range associations are permitted. It does not rewrite evidence or prove file contents or verify cryptographic history. ReadCommittedPage rejects oversized stored blobs before materializing them. Twenty-five Linux storage cases pass, including five corruption fixtures and a stored oversized blob fixture.

## Replay reconciliation hardening

A matching idempotency receipt no longer acknowledges missing or inconsistent committed rows. Replay checks the bounded range and normalized event metadata against the proposed batch, rejects malformed fingerprints and stored blobs beyond the metadata limit, and refuses a receipt ahead of the durable cursor. Structural reconciliation also checks that receipt start/end match coverage boundaries. The first committed ingestion timestamp is still preserved and ignored for retry equality. These are consistency checks, not a cryptographic attestation against a privileged database writer. Thirty-one Linux storage tests pass, including six new corruption cases.
