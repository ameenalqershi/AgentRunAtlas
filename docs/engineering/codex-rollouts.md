# ADP-02 — authorized Codex CLI rollouts

Issue [#12](https://github.com/ameenalqershi/AgentRunAtlas/issues/12) · [Trello](https://trello.com/c/GUlNySNe).

This implementation reads local Codex CLI JSONL, not Codex Cloud. It is stacked on
the qualified MON-02/EVT-01 recovery branch (`5a3e657`). Independent review and
prerequisite acceptance remain open.

`CodexSourceCatalog` takes an explicit sessions root, approved working root, device,
project and private owner key. Discovery visits only requested `YYYY/MM/DD` paths
(at most 31 days), with entry and source limits. Each content open uses SEC-01's
native pinned-root API. The first complete, bounded `session_meta` determines the
thread; the filename is a rollout hint, not a session identifier. Native identity
and a header digest distinguish replacements. Paths and provider IDs do not appear
in public catalog results. Files under another working root are rejected.

`CodexAdapter` maps metadata, turn context, task/turn start and completion aliases,
interruptions, function/custom tool calls, explicit command results and patch results.
Parent and fork identities are separate, keyed within device/project/provider scope.
All effects are **reported**, never independently verified. Missing structured tool
outcomes remain unknown; a nonzero exit code or failure flag takes precedence over
a success-looking status. Raw output is not interpreted for success. Prompt,
reasoning, argument, output, patch content and cwd fields are never emitted.

The schema reference is OpenAI's `codex-rs/protocol/src/protocol.rs` (blob
`0787a5513f4c7d0a8e4cd5beb1cb328e5819399a`) and `models.rs` (blob
`52413093f3ed25cfdda7c5dfc971d70ec520ee66`), inspected at upstream HEAD
`55a27cd7bb29b03128eb143a9a3c9c59e1555ce7`. No upstream implementation was copied.
Unsupported records yield bounded unknown metadata; duplicate object keys and
malformed input are rejected. Pending calls are bounded; capacity stops ingestion
instead of silently discarding context.

## Checkpoint

The mapper and bounded catalog were pushed at `e6b4cba`. Its Linux and Windows
scenarios passed; macOS rejected the fixture's `/var` symlink as required by SEC-01.
The fixture now explicitly authorizes its physical `/private/var` directory. The
native no-follow rule remains unchanged.

`CodexJournal` now implements MON-02's commit port. A SQLite transaction saves
metadata effects, parser context, source-range receipts and the proposed cursor.
Context is scoped to the stable thread, while each source generation has its own
cursor. A batch fingerprint detects conflicting replay. Keyed row digests avoid
reapplying copied records; stable effect identities avoid duplicate native call
observations. Digests contain no raw transcript bytes. Private context, cursors and
effect payloads are authenticated to their scope and approved working root.

The journal accepts at most 32,768 source records per thread before requiring
archival; reaching the limit stops without advancing the cursor. It does not silently
evict deduplication or pending-call evidence. ReadEffects returns a bounded page of
committed metadata with a watermark, even after original rollouts are removed.
Out-of-order source files must be scheduled by MON-01; the journal does not invent a
global order for unrelated generations. In-place rewriting with the same native
identity and unchanged header is not an append-only source and needs explicit new
generation handling by the host.

Six focused scenarios cover failure/patch/interruption/privacy; parent/fork/scope;
dated discovery and native replacement; cross-day restart after deleting the original
file with duplicate suppression; partial UTF-8/unknown schema/malformed gap/truncation;
and an actual SQLite transaction abort followed by concurrent retry. The last scenario
verifies that effects, context and cursor all roll back and that replay conflicts are
rejected. No power-loss or physical-disk-full claim is made for these scenarios.
The workflow retains exact-revision TRX evidence on Linux, Windows and macOS.
Tests target distinct behaviors; there is no line/branch percentage target.

Run `dotnet test tests/integration/AgentRunAtlas.Codex.Tests/AgentRunAtlas.Codex.Tests.csproj -c Release`.
Discovery is bounded, not a full recursive scan. History-prefix/revert expansion,
archive ingestion and runnable host/EVT publication are separate integration work.

## Composition

Create a catalog with explicitly approved roots and a private 32-byte owner key;
discover the required dates. For each source, create its journal with
`catalog.CreateJournal(source.Generation, privateDatabase)` and open it with
`catalog.OpenRead(source.Generation)`. Pass `journal.ReadCursor(source.Generation)`
to `IncrementalJsonlReader.ReadBatchAsync`, then await `journal.CommitAsync(batch)`.
Only committed metadata from `journal.ReadEffects()` may be published downstream.
Read a fresh durable cursor after restart. A truncation response requires an explicitly
new source generation, not resetting an existing committed cursor.

Relevant evidence: `ProviderScenarios.cs` and `DurableScenarios.cs` exercise real file
handles, the production reader, production mapper and SQLite. This is implementation
evidence; independent review and authorized merge are still pending.

At `50bab7592da3d850b637a17cf8235105815b4a39`, all six validation workflows passed
on Linux, Windows and macOS, including [Codex scenarios](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/49026894439).
The following correction also rejects malformed escaped Unicode as a provider gap,
while keeping resource-capacity exceptions distinct. The existing malformed-input
scenario covers this case; the suite still contains six focused scenarios.
