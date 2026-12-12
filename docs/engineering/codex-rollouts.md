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

First implementation: mapper and bounded catalog, with three scenario tests covering
failure/patch/interruption/privacy, parent/fork/scope and cross-date discovery/native
replacement. Durable context/cursor integration is the next implementation step.
The workflow retains exact-revision TRX evidence on Linux, Windows and macOS.
Tests target distinct behaviors; there is no line/branch percentage target.

Run `dotnet test tests/integration/AgentRunAtlas.Codex.Tests -c Release`.
Discovery is bounded, not a full recursive scan. History-prefix/revert expansion,
archive ingestion and runnable host/EVT publication are separate integration work.
