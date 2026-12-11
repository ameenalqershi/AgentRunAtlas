# MON-02 / EVT-01 — Durable reader recovery qualification

This isolated integration branch combines the existing reader bridge at
`53b9dc55313506d21de516289a04f236c9fd1c19`, the MON-02 reader fix at
`66d0dfe5574efcda3097bec8257146f1e78f2601`, and EVT-01 storage at
`6ba27829c1fd18d9aad7d05ade4680a2d3be920d`. The source task branches are unchanged.
Related: [MON-02 #10](https://github.com/ameenalqershi/AgentRunAtlas/issues/10),
[EVT-01 #19](https://github.com/ameenalqershi/AgentRunAtlas/issues/19).

## Functional scope

The existing `NormalizedLogCommitter` bridges the real reader to SQLite for one
normalized metadata event per source record. Its byte-range ledger includes rejected
records and oversized-record continuation, and its durable cursor is checked before
acknowledging a batch. This does not normalize native Claude/Codex logs or solve the
multi-effect-per-provider-record contract under ADP-01.

Validation prioritizes observable correctness and recovery scenarios, as directed
by the owner. No line/branch percentage target is imposed by this integration work.
The baseline suite checks replay, stale cursors, malformed/partial records, oversized
continuation across database reopen, generation separation, cancellation and a
native pinned file through SQLite without persisting a synthetic secret marker.

The expanded suite passes 14 cases locally on Linux, including these real scenarios:

| Scenario | Checked outcome |
|---|---|
| Child process killed before reader commit | Database retains the old cursor and no uncommitted event; replay and subsequent append persist exactly once. |
| Child process killed after SQLite commit but before reader acknowledgement | Reopen observes committed data; replay from the old cursor does not duplicate events. |
| Child process killed while discarding an oversized record | Persisted discard state survives; restart skips to LF, records the complete rejected range and reads the next event. |
| SQLite `max_page_count` exhaustion | Actual `SQLITE_FULL` rejects a 1,024-record reader batch without advancing its cursor; retry after removing the quota stores each event once. |
| Concurrent commits of the same reader batch | SQLite serializes the writers; both acknowledgements leave one durable copy and one coverage range per record. |
| Same-size replacement at the same path | Native pinned-file identity changes; old/new generations keep separate events and checkpoints. |
| Partial multibyte UTF-8 append across database reopen | Cursor stays at the incomplete record; completing the append persists one event and no raw extension marker. |

The process tests terminate a real child executable. The before/after hooks surround
the reader-to-store commit; EVT-01's own suite separately exercises termination
inside its transaction. These tests do not simulate physical power loss. The quota
test uses SQLite's real full-database error, not a mocked write exception or a claim
that the machine's physical disk was filled.

The identity test uses a new explicit source generation after observing native identity
change. A persistent discovery registry and authorization UI remain MON-01/CLI-01
composition work. The normalized one-event-per-record bridge is not a native provider
adapter and does not yet support multiple effects from one provider record.

## Reproduction

```sh
dotnet restore tests/integration/AgentRunAtlas.Eventing.Tests --locked-mode
dotnet test tests/integration/AgentRunAtlas.Eventing.Tests -c Release --no-restore --logger trx
```

The dedicated workflow runs on Linux, Windows and macOS and retains TRX artifacts
named with the tested head SHA. Parent task CI and independent review remain separate
requirements. No physical power-loss or physical full-disk guarantee is claimed;
SQLite quota tests and process kills establish only their specific tested behavior.
