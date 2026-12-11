# Implementation checkpoint

## Scope and baseline

DOM-01 (#8), FND-02 (#64), and the executable dependency boundary in ARC-02 (#3).
The implementation branch is stacked on foundation PR #1 at
`4b84df29bd36a85ea83e663aee30cbae89fba4de`; foundation acceptance and merge remain pending.
Commits are pushed as coherent increments, with evidence added to the issues and Trello cards.

## Increment 1

Implemented normalized UUID identities scoped by device, project, provider, session,
run, turn and tool call. Session and work lifecycles reject invalid transitions,
terminal restarts and backwards observation time. Unknown agent identity stays absent.
The Domain project has no package, transport, storage or other project dependencies.

Added a solution containing only working projects, locked xUnit dependencies and a
product CI matrix for Linux, Windows and macOS. The workflow tests the PR head SHA.
The unit suite exercises scope collisions, malformed IDs, lifecycle rejection and
UTC semantics; architecture tests inspect both the project and compiled assembly.

Local verification: .NET SDK 10.0.405 (official SHA-512 verified), Release build
with zero warnings/errors, 16 passing xUnit cases, and the foundation validator
with seven rejection/recovery fixtures. CI and independent review are still pending
for this increment; exact commit receipts belong in the PR and tracking issues.

## Increment 2

Implemented immutable event envelopes, source-generation/position deduplication keys,
versioned transport DTOs and Application normalization. The input boundary rejects
oversized/deep/duplicate JSON, invalid metadata, cross-session links and unsupported
major versions. Unknown fields are discarded; no raw payload is retained. Source
events cannot claim independent verification. See [contract](event-contract.md).

The Linux unit suite now has 45 cases and the Release build has zero
warnings/errors. First-increment CI passed on all three platforms at
`f2606ce1c91c44d9fa6e43dc83c1d0663c9ffb01`:
[product](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48694662271),
[foundation](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48694662192).
Those runs do not qualify subsequent changes; each pushed revision needs fresh CI.

Malformed-text checks exposed deferred `JsonDocument` decoding exceptions for
invalid UTF-8 and lone surrogate keys. The parser now validates every key/string,
including ignored extensions, and converts decoding failures to a sanitized JSON
rejection. The regression suite includes 256 deterministic byte corruptions.

## MON-02 initial increment

DOM-01 is ready for independent review at `062097e6086c2daf953855ada4536b30d7cf332e`:
[product CI](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48695712062),
[foundation CI](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48695711987).
Both workflows passed on Linux, Windows and macOS. GitHub #8 and its Trello card are
in review/verification; independent review and merge remain open.

The next stacked branch implements a bounded JSONL stream reader, generation-aware
cursors, gap receipts and a commit port. Local locked build/tests pass: 69 total
cases, including a sparse 1 GiB source and managed-memory bound. See
[reader contract and integration limits](incremental-jsonl-reader.md).

## Next safe action

The initial reader CI exposed excessive temporary buffer allocations on Ubuntu.
The recovery patch pools and clears buffers, preserves the 64 MiB test bound and
adds source-race, in-flight cancellation, actual file replacement and dense-record
tests. Local peak managed growth for the sparse 1 GiB fixture is 1,725,384 bytes.
Current CI receipts belong to [PR #66](https://github.com/ameenalqershi/AgentRunAtlas/pull/66).

After pushing this patch and verifying CI, implement EVT-01 transactional SQLite
event/cursor storage and connect it to the reader commit port. Keep MON-02 active
until real source identity and persistence integration satisfy its acceptance gates.
Foundation and DOM-01 review/merge gates remain open. No local monitor, release or
parity is claimed.
