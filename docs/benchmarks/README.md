# Performance baseline (QA-03)

`tests/performance/AgentRunAtlas.Benchmarks` measures the complete local path with synthetic data: log files, durable journals, projection, SQLite and the HTTP API. Each workload also checks its result, so a fast wrong answer fails. Run it from the repository root:

```sh
dotnet run -c Release --project tests/performance/AgentRunAtlas.Benchmarks            # about one minute
dotnet run -c Release --project tests/performance/AgentRunAtlas.Benchmarks -- --quick  # a few seconds
```

## Measured result

One run on a shared cloud machine. These are observations, not targets or guarantees. Compare only runs from the same machine.

- Date: 2027-01-01
- System: Ubuntu 24.04.5 LTS, X64, 4 logical processors, .NET 10.0.16
- Profile: full

| Workload | Size | Result |
|---|---|---|
| Host start to listening | 3 projects | 240 ms |
| First read of one long session | 50,001 rows, 54 MiB | 12.4 s, 4,045 events/s, 4 MiB/s |
| First read of many sessions, at the same time | 200 sessions | 2.0 s |
| First file scan, at the same time | 20,000 files | 0.5 s |
| Log write to visible state | 60 writes | p50 857.2 ms, p95 1008.4 ms, max 1023.2 ms |
| Snapshot, 200 sessions | 2,000 requests, 8 at a time | p50 2.8 ms, p95 10.6 ms, max 43.8 ms, 1,979/s |
| Activity page, 100 items | 2,000 requests, 8 at a time | p50 8.8 ms, p95 10.2 ms, max 83.4 ms, 956/s |
| File page, 200 entries | 2,000 requests, 8 at a time | p50 1.7 ms, p95 3.7 ms, max 58.9 ms, 3,764/s |
| Idle processor use | 3 projects, 20,000 files, 201 sessions | 1.9% of one core |
| Memory after all workloads | current working set / peak | 497 / 497 MiB |
| Private storage | all projects | 128 MiB |

## How to read it

- The first read of a log happens once. Afterwards Atlas reads only the bytes that were added.
- The host checks logs once a second. That interval is most of the time between a log write and the visible state.
- Project data is not encrypted at rest. Its files are readable only by their owner and hold keyed identities instead of source identifiers. Storage grows with the number of events until retention removes it.
- Backpressure is explicit: a page, batch, connection or store that reaches its bound reports it. No event is dropped silently. The bounds are in [session-monitoring.md](../engineering/session-monitoring.md).

## Defect found by this benchmark

The Claude adapter remembered every row of a session and stopped at 32,768 rows. The source then stayed at that position. The adapter now keeps a window of the most recent 4,096 rows and calls, never forgets an open call, and the store discards an older repeat by its identity. The same change made the first read of a long session faster, because the saved state no longer grows.
