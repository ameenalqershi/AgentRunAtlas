
### Coverage requalification

Bounded enumeration now enforces actual collection length even if caller-owned Count is stale; oversized or empty coverage cannot advance a cursor. An optional owner-supplied per-event admission byte limit (1 through 16384, default unchanged) rejects new or replayed batches that exceed the current admission policy; existing committed data remains readable under the schema's original bounds. No event shape, position, or receipt format change. Unknown event kinds with an associated run must not create work observations. Local 48/48 Linux tests, Storage-only 100% executable line and branch coverage; exact-head platform CI and independent acceptance still required.
