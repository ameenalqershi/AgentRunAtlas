# EVT-01 reader contract checkpoint

Integration-only branch, based on EVT-01 19cb2b4 and unchanged MON-02 snapshot 02268d74caa6736de018428037e8a9e62c847c31. Never merge into the MON-02 branch. The bridge accepts normalized metadata JSONL, not raw Claude/Codex logs. Provider mapping and multi-effect records belong to provider adapters and require an explicit event identity contract review. Scope and generation are supplied by the authorized caller.

The bridge persists rejected ranges, complete discard state and accepted events, and refuses stale/conflicting commits that would regress the caller's cursor. Six local integration cases exercise actual IncrementalJsonlReader and SQLite: accepted and rejected records, partial records and duplicate replay, oversized continuation after reopen, unauthorized generation, stale replay, rotation, cancellation before admission. No modification to reader sources or tests.

Reproduce with the pinned SDK:
```sh
dotnet restore tests/integration/AgentRunAtlas.Eventing.Tests/AgentRunAtlas.Eventing.Tests.csproj --locked-mode
dotnet test tests/integration/AgentRunAtlas.Eventing.Tests/AgentRunAtlas.Eventing.Tests.csproj -c Release --no-restore
```

No merge until MON-02 and EVT-01 prerequisite acceptance and independent review. This branch is not a claim of production provider compatibility, power-loss tolerance, or complete lifecycle projection.

## Native end-to-end fixture
The seventh local integration case opens a real normalized JSONL file using the native pinned source opener, reads it through the unchanged MON-02 reader, atomically commits it to SQLite and verifies the coverage ledger. A synthetic private marker in an unknown raw field is absent from the committed normalized feed and all matching database files. Native file fixtures run on all three OS families in the isolated integration workflow; qualification is limited to the tested OS versions, filesystems and normalized records. This is not a raw-provider compatibility or arbitrary secret scanner claim.
