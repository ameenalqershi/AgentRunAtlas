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

Next scenarios under implementation: actual process termination before/after a
reader batch commit, real SQLite quota exhaustion without cursor advancement,
restart/replay after recovery, and same-size path replacement using native file
identity. Evidence and remaining limits will be recorded at each pushed revision.

## Reproduction

```sh
dotnet restore tests/integration/AgentRunAtlas.Eventing.Tests --locked-mode
dotnet test tests/integration/AgentRunAtlas.Eventing.Tests -c Release --no-restore --logger trx
```

The dedicated workflow runs on Linux, Windows and macOS and retains TRX artifacts
named with the tested head SHA. Parent task CI and independent review remain separate
requirements. No physical power-loss or physical full-disk guarantee is claimed;
SQLite quota tests and process kills establish only their specific tested behavior.
