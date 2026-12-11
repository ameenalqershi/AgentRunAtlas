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

## Next safe action

Publish the event increment with its test evidence, obtain current CI and independent
review of [PR #65](https://github.com/ameenalqershi/AgentRunAtlas/pull/65).
MON-02 can then build the bounded incremental reader on this contract as a stacked
change. Foundation acceptance and all task completion/merge gates remain open.
No local monitor, release or parity is claimed.
