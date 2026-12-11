# MON-02 — Bounded incremental JSONL reader

Related: [MON-02 #10](https://github.com/ameenalqershi/AgentRunAtlas/issues/10).
This increment depends on DOM-01 PR #65 and implements the stream reader and commit
port. It is not yet a provider monitor or a durable SQLite implementation.

## Input and ownership

The caller supplies an authorized readable/seekable stream, its stable generation
UUID and the last durable `LogCursor`. The caller owns and disposes the stream and
leases it exclusively during reads. The reader never opens a path, writes a file,
discovers user directories or persists raw provider content.

The generation must represent file/provider identity and an append-only generation,
not just path, size or last-write time. Same-size replacement is handled when this
identity changes. A cursor beyond the current file length, or a length decrease
during reading, requires the caller to obtain a new generation. The reader refuses
to reuse old deduplication positions after truncation. Same-size in-place rewrites
and truncate-and-regrow between observations require detection in MON-01/provider
discovery; they cannot be inferred reliably from a supplied stream and its size.

## Bounded read and recovery

Defaults: maximum record 64 KiB (including optional CR, excluding LF), maximum
scanned bytes per batch 1 MiB, at most 256 complete/rejected lines, 16 KiB I/O buffer.
Configuration caps are enforced, including a batch budget larger than one record.
There is no background queue or full-file load. Read and line buffers are pooled
and cleared on return, including cancellation and rejection paths. Logical limits
use the configured sizes, not the pool's potentially larger rental capacity.
A batch holds at most its scanned
bytes as transient adapter input, plus bounded buffers and content-free receipts.

UTF-8 is parsed only after LF. Partial lines, including split UTF-8 characters, leave
the proposed cursor at the unfinished line start. The next poll rereads that bounded
tail. CRLF is accepted. Complete provider records must be JSON objects; malformed,
duplicate-property, invalid-encoding and empty lines produce explicit offset-range
receipts. JSON nesting is capped at 32. No diagnostic includes record content.

An oversized line is discarded in bounded ranges. Its durable cursor includes a
discard flag so restart cannot mistake the middle of the rejected record for a new
record. Every consumed range has a gap receipt, and normal parsing resumes after LF.
Cancellation throws without returning an advanced cursor. Backpressure is caller
driven: another batch is read only when requested. Buffered read-ahead is never used
as a durable position.

## Transaction contract

`ReadBatchAsync` returns only a **proposed** cursor. `ReadAndCommitAsync` waits for
`ILogBatchCommitter.CommitAsync` before returning that cursor. The committer must
normalize records through a provider adapter, then atomically persist normalized
events, rejected-range receipts and the proposed cursor. It must use the previous
cursor for concurrency control. Do not persist or log `LogRecord.Utf8`.

If a commit fails, retry from the last durable cursor. If the process crashes after
commit but before receiving its acknowledgement, load the stored cursor; if it
replays from an older cursor, EVT-01 must deduplicate by source generation/position.
The test committer demonstrates this protocol; a test double does not establish
SQLite atomicity, process-crash durability or source discovery correctness.

```mermaid
flowchart LR
  C[Durable cursor + authorized stream generation] --> R[Bounded read]
  R --> L{Complete LF-terminated line?}
  L -->|partial| W[Retain safe cursor; reread on append]
  L -->|yes| V[Validate encoding and JSON]
  V -->|valid| A[Transient provider-adapter input]
  V -->|invalid or oversized| G[Content-free gap receipt]
  A --> T[Normalize and atomically persist with proposed cursor]
  G --> T
  T -->|success| N[Return committed cursor]
  T -->|failure| C
```

## Evidence and remaining integration

Reproduce with the solution restore/build/test commands in [event contract](event-contract.md).
The reader increment passes 69 total xUnit cases. Reader tests cover UTF-8/CRLF byte
offsets, partial append, missing LF, invalid records, duplicate JSON keys, bounded
rejections, read-ahead, byte limits, oversized-record recovery, supplied same-size
generation changes, actual same-size path replacement, truncation during reading,
early EOF, cancellation during reading/commit, failed commit replay and pending
commit. A dense 10,000-record fixture verifies contiguous offsets without loss or
duplication under small byte/record budgets. Appends are deferred to the next snapshot.

The large-file test creates a **sparse synthetic 1 GiB file**, reads all byte ranges,
retains two valid records, accounts for the oversized middle range and records the
managed-memory high-water delta in the TRX output. The test enforces a 64 MiB delta
bound; this is not process RSS, dense-log throughput or a production benchmark.
CI uploads per-platform TRX files with the tested head SHA in each artifact name.
An initial Ubuntu run exceeded the bound because each batch allocated fresh arrays;
pooled buffers fix that allocation pressure without relaxing the threshold. After
the change, a local run measured 1,725,384 bytes of peak managed-memory growth.
No fixture includes real prompts, credentials or private paths.

Remaining: platform-specific stable source identity/authorization and race handling
in MON-01/SEC-01, real provider adapters, SQLite transaction/concurrency/durability
in EVT-01, dense corpus/load qualification, independent review and authorized merge.
