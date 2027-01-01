# DOM-01 — Normalized event contract

Related issues: [DOM-01 #8](https://github.com/ameenalqershi/AgentRunAtlas/issues/8),
[FND-02 #64](https://github.com/ameenalqershi/AgentRunAtlas/issues/64),
[ARC-02 #3](https://github.com/ameenalqershi/AgentRunAtlas/issues/3).

## Implemented boundaries

`Domain` contains immutable identities, session/run/turn lifecycles and event metadata.
It has no project or package dependencies. `Contracts` contains transport DTOs and
bounded JSON parsing, independently of Domain. `Application` maps between those
two assemblies. There is no provider adapter, storage, network ingress or host yet.
These types do not authenticate a source or authorize a project; the future adapter
and ingress layers must perform those checks before accepting observations.

```mermaid
flowchart LR
  B[At most 16 KiB UTF-8] --> J[JSON depth and duplicate-property checks]
  J --> V[Schema and allowlisted metadata validation]
  V --> S[Session / run / turn / tool scope validation]
  S --> E[Immutable normalized event]
  J -->|invalid| R[Bounded rejection code]
  V -->|invalid| R
  S -->|invalid| R
```

## Identity and deduplication

All entity IDs are non-empty normalized UUIDs, accepted only in `D` string format.
Adapters will map provider-native IDs to stable normalized UUIDs; arbitrary native
strings, filesystem paths and payloads are not IDs in this transport schema.
Provider codes are `claude-code`, `codex-cli`, `generic`, and `pi`. Unknown providers
are rejected rather than silently grouped into a generic identity.

A session key contains device, project, provider and session IDs. Runs belong to a
session; turns belong to a run; tool identities and invocation IDs are separate.
Nullable context means unknown, never a guessed association. A tool event requires
all of its parent context. Correlation and causation reference complete event keys
within the same session. Self-causation is rejected; correlation is only a link,
not proof of a causal relationship.

An event key adds a source-generation UUID and non-negative record position.
Its stable deduplication key is SHA-256 of the invariant UTF-8 encoding:
`v1|device UUID|project UUID|numeric provider|session UUID|source UUID|position`.
The explicit provider values are fixed at 0/1/2/3 in the order above. Content and
ingestion time do not affect identity. Rotation/truncation must obtain a new source
generation before reusing positions. Deduplication persistence and handling two
different payloads for the same key belong to EVT-01; no in-memory global cache is
introduced here.

## Version, privacy and time

The current schema is 1.0. Major 1 with non-negative minor versions is readable;
other majors are rejected. Unknown event kind tokens become `Unknown`, without
retaining the original token. New optional fields are ignored and discarded at
every level. Required fields, duplicate properties, malformed JSON and excessive
nesting (depth over 8) are rejected. `EventNormalizer.Read` returns a rejection code,
never raw input or parser exception text. UTF-8 input is capped at 16 KiB.

Only `metadata-only` privacy is accepted. There is no prompt, command, tool argument,
file-content, output, arbitrary dictionary or raw-payload field on the domain event.
Synthetic tests verify unknown secret-bearing properties disappear on serialization.
This allowlist is not a general secret scanner; it does not replace source
authorization, ID mapping, log redaction or the broader SEC-03 work.

Evidence is `unknown`, `reported`, `observed`, or `inferred`. Optional confidence
must be finite and within 0..1; unknown evidence cannot claim confidence. A source
cannot declare `verified`. Independent verification requires a future VER-01
receipt, outside this source-event contract. Reported completion remains a report.

Source occurrence and host ingestion times are distinct, normalized to UTC. Wire
timestamps require an explicit offset. Missing occurrence time remains null with
`sourceTime: unknown`; it is never replaced with ingestion time. Provider clock
skew is preserved, while a host observation cannot be later than ingestion.

## Lifecycle rules

Sessions start Discovered, become Active, may alternate Active/Idle, then become
Stopped and Archived. Stopped/Archived cannot resume; absence of new events must
not be interpreted as a stop. Runs and turns start Pending, become Running, may
alternate Running/Waiting and end Completed/Failed/Cancelled. Pending work may be
cancelled. Terminal work cannot restart. Explicit observed timestamps cannot move
backwards. Transitions return a new instance and leave the previous value intact.
Event creation does not automatically mutate a lifecycle or verify completion.

## Reproduce checks

Install the SDK pinned in `global.json`, then run from the repository root:

```sh
dotnet restore AgentRunAtlas.slnx --locked-mode
dotnet build AgentRunAtlas.slnx -c Release --no-restore
dotnet test AgentRunAtlas.slnx -c Release --no-build --no-restore --logger trx
dotnet run --project tooling/AgentRunAtlas.FoundationValidator -c Release --no-build -- --self-test .
```

The product workflow executes these product tests on Linux, Windows and macOS at
the PR head commit. Tests cover identity collisions, transitions, schema versions,
round trips, privacy, source deduplication, timestamps, context isolation, malformed
records, size/depth limits and compiled dependency boundaries. Foundation validation
runs separately. Passing CI is distinct from independent engineering review.
