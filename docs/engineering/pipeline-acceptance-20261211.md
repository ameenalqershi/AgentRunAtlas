# Risk-based integration qualification — 2026-12-11

Isolated integration branch, not a release or a merge to main. Inputs: MON-02
66d0dfe5574efcda3097bec8257146f1e78f2601; API-01 1493006ee6a272229d824061affa90ff8f6bbbda
(including latest SEC-01 7107c81 and EVT-01 9ae7378); ADP-01 ad1d192d650e7b651abbcc142a4b829b5de81227;
existing bridge 53b9dc5. No edits to MON-02 or its branch.

## Acceptance evidence

- Physical JSONL fixture to native pinned open, actual incremental reader, normalized
  committer, SQLite transaction, Kestrel snapshot and real SignalR long polling.
  2,051 physical rows, including malformed JSON, foreign scope metadata, wrong
  positions, an oversized 150,000-byte row spanning three receipts and a partial
  final row completed after reopening from the durable checkpoint. Exact ordered
  coverage verified from source to consumer, no fabricated rejected event,
  no cross-project event, no raw synthetic secret in database files.
- Actual SQLite page quota exhaustion returns SQLITE_FULL (13) through the reader
  commit boundary; no durable cursor or feed publication; after reopening without
  quota, all 256 source events are committed exactly once.
- Physical synthetic Claude transcript via native pinned reader to provider-local
  journal: actual correlation and two effects from one row survive reopening;
  replay and duplicate UUID do not duplicate effects. Reader-rejected byte gap
  cannot be admitted to the current journal API; later row fails closed and the
  cursor remains before the gap. This is evidence of an unresolved interface
  limitation, NOT successful full production integration. No offset fabrication.
- All seven previous normalized-reader tests retained. Linux 10/10.
  Test-only orchestration and synthetic provider records do not constitute a
  production host or actual Claude version qualification.

## Load observations

The fixture limits each reader batch to 65,536 scanned bytes, 128 records and
4,096-byte individual records. SignalR pages are bounded and acknowledged.
Three independent test-host runs of the mixed fixture (1,084,718 bytes,
2,051 physical rows, 2,053 committed ranges):
- PIPELINE_METRIC bytes=1084718 inputRows=2051 committedRanges=2053 elapsedMs=1796 peakProcessBytes=153059328
- PIPELINE_METRIC bytes=1084718 inputRows=2051 committedRanges=2053 elapsedMs=2534 peakProcessBytes=152559616
- PIPELINE_METRIC bytes=1084718 inputRows=2051 committedRanges=2053 elapsedMs=1641 peakProcessBytes=150642688

Elapsed includes storage and live delivery, not just parsing. Peak working set
is for the entire .NET test host, including framework, SQLite and both ends of
SignalR; it is not a standalone production-process RSS or a measured upper
bound. No competitive throughput claim against AgentTrail is made; its
reference SSE and different persistence/acknowledgement semantics require a
matched workload and equivalent guarantees.

## Open acceptance risks

Actual provider-version fixtures, common atomic multi-effect + gap/discard
contract, hook/log deduplication (hook adapter not implemented in this composed
snapshot), browser JS/XSS qualification, production composition, sustained
load and resource budgets, real kernel watcher overflow, and independent
security/acceptance review remain open. Code coverage is diagnostic rather
than a blanket 100% completion target. Do not close tasks based on this
qualification alone. Cross-platform CI must be checked at the exact branch SHA.

## Follow-up: Claude gap recovery

ADP-01 d766aa1616eee69ec9c03c3b0d11cbcb65b586e5 adds authenticated
content-free gap receipts and durable discard state, retaining legacy receipt
compatibility. The isolated ClaudeLogPump reads the actual reader contract,
validates contiguous coverage before writing, rejects generation mismatch,
and reloads the durable checkpoint on every invocation. It commits one range
at a time, deliberately does not implement the atomic ILogBatchCommitter
contract, and does not publish effects. Owner-provisioned authorization and
exclusive source lease remain caller preconditions.

The former gap-blocking fixture now resumes through malformed JSON to the end
of the actual file. A new physical 25,000-byte oversized partial row spans
multiple 8 KiB reader batches, followed by actual append and repeated native
file/journal reopen. Pending work becomes unknown; a late result cannot invent
completion, and a new tool start is admitted. Local integration suite 11/11;
Claude 81/81 including actual process termination before/after a gap commit,
migration, quota and tampered discard metadata. This closes the previous
provider-local reader-gap limitation, not the common EVT-01 multi-effect
publication contract. Hook/log deduplication, actual provider-version fixtures,
production composition, browser and independent review remain open.

## Follow-up: committed receipt delivery

ADP-01 1c010ff exposes a bounded authenticated committed receipt page.
After the existing physical Claude transcript fixture is fully persisted, the
integration test closes the native file and root handles, deletes the actual
transcript, reopens the journal and retrieves all five receipts through two-record
pages. Four distinct effects remain available, in order, including the atomic
two-effect result and explicit source gap; duplicate rows have no new effects.
Local integration 11/11, Claude 85/85. Previous synchronized dependency
revision 69d986c passed four-runner CI and Claude revision 63aa90f passed 13/13.
The newest revisions require fresh CI. Common normalized EVT-01 atomic projection
and durable consumer checkpointing are still open.

## Follow-up: transactional receipt consumer

ClaudeReceiptProjection consumes only authenticated pages from an owner-bound
ClaudeJournal. A bounded page, complete effect groups, a scoped unique effect-ID
index and the consumer offset are applied in a single FULL-synchronous SQLite
transaction. A competing consumer rechecks the checkpoint under the write lock
and cannot reapply a committed page. Duplicate IDs in different receipts fail
rather than silently inventing successful work. Empty-effect receipts advance
the offset without inventing an event. Scope and opaque source binding must
match; binding is not an authorization token.

This is a typed local projection, not a change to the common EVT-01 v1 event
contract. It may coexist in the same private SQLite file with the existing
normalized store; the latter's schema, cursor and coverage remain unchanged.
No synthetic generic run/turn/tool IDs, public API, external side effects, or
exactly-once network delivery are claimed. Projection storage is trusted
owner-provisioned SQLite, not independently authenticated against malicious
database mutation or rollback; retention and full-history audit remain open.

Linux integration 16/16 (five additional cases): actual consumer child-process
termination before/after commit, transactional checkpoint failure via SQLite
trigger, competing consumers plus project/key isolation, and coexistence with
real normalized EVT storage while preserving the complete two-effect result.
Locked restore and diff checks passed. ADP-01 9ac61fe provides the trusted local
source identity. The previous ADP 1c010ff passed 13/13 CI and integration
e553d5d passed 4/4; fresh exact-head CI required for this revision.
