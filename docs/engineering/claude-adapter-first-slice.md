# ADP-01 — Claude transcript metadata adapter

Provisional base: SEC-01 a97d5f7. No edits to MON-02, shared domain, security, storage or prior branches. This is a first slice and not the complete adapter pipeline.

Reference studied: AgentTrail MIT v0.4.1, 3785d4ea62ca58b9ded853b2e4c3b99f12c02c97, bin/lib/claude.mjs and bin/lib/tasks.mjs. The reference correlates tool use/result via a bounded cursor, filters session and cwd, distinguishes detached subagents, and applies task effects after recognized successful responses. Its tool detail can include truncated command, prompt or path, and task display retains titles. Our independent C# implementation intentionally omits such text from all emitted effects. It accepts an owner-scoped session/source with a keyed opaque identity; only kind, optional provider timestamp and opaque call/task identifiers with reported status are emitted. No verified evidence or independent attribution is implied. All fixtures are synthetic, derived from the studied field shapes, not private transcripts. The authentication failure field cases are synthetic schema assumptions requiring provider/version qualification; no claim of reproducing or incorporating an unmerged reference PR.

The parser accepts one complete JSON record, bounded to 256 KiB and depth 24, rejects duplicate JSON properties and invalid scope/record identity, supports multiple tool blocks, rejects malformed rows without partially advancing state, correlates starts/results, ignores unmatched results, and distinguishes explicit structured async launch statuses. A turn boundary, interruption or explicit authentication_failed marker abandons pending calls instead of marking them complete. Provider timestamps remain unknown when invalid. Pending calls (256), row identities (8192), call identities (8192) and blocks (128) are bounded, with explicit capacity status rather than silent eviction. Same row UUID and repeated call starts are suppressed within the adapter instance; this is not hook/log deduplication or durable replay state. Cwd matching is lexical classification only, not proof of filesystem containment. No filesystem reads are performed by the adapter. Source authorization and pinned read are required at composition.

Task handling is intentionally restricted to a successful correlated structured result with task ID and recognized status. No proposal alone establishes completion. TaskList/TodoWrite replacement, structured update field acknowledgements and documented text acknowledgements are not yet fully mapped. Subagent follow-up notifications and separate transcript discovery are not implemented. Unknown/out-of-scope activity must be addressed by the lifecycle layer, not treated as continued active or as ended. A record can have multiple effects; these are typed provider candidates, not persisted AgentEvent instances. A record-level durable correlation/checkpoint contract must be agreed with the reader/storage owners before integrating; do not fabricate byte positions or edit the other agent's branch.

Linux Release: 11/11 synthetic fixture cases pass, measured Coverlet adapter-only 96.69% executable lines and 84.78% branches. Build zero errors/warnings, locked restore and cross-platform CI with module-specific floors of 95% lines and 80% branches. Remaining: discovery of authorized project logs, safe pinned source/cursor integration, actual provider fixture qualification, restart/durable dedupe, hook correlation, remaining task/subagent schemas, coverage improvement and independent review. No merge or acceptance claim.

## Second slice: authorized catalog and structured task/subagent effects

ClaudeSourceCatalog requires an explicit owner allowlist of project-directory names beneath the approved Claude projects root. The entry budget counts all directory entries, not just JSONL files; at most 128 approved directories and 10000 inspected entries. Only UUID-named JSONL candidates are admitted through SEC-01 native single-link regular-file opening. Public discovery results expose scoped opaque source/session identities, not raw paths or provider session IDs. Opening rechecks native file identity; replacement requires rediscovery and an explicit source generation. A partial or rejected scan is flagged incomplete and stale catalog entries are not kept. Directory metadata enumeration is lexical owner-controlled topology, not a proof against adversarial directory substitution; all actual file reads are pinned. Filename identity is a candidate convention, and the adapter separately validates each row's session. Truncation within the same inode still requires reader generation handling.

Expanded structured TaskList and TodoWrite snapshot reports (maximum 100 unique task IDs, no partial-merge replacement), numeric IDs, successful TaskUpdate statusChange acknowledgements, matching proposed task ID, and a bounded single-block JSON response. Unknown or malformed task results never replace the snapshot. Explicit failure inside wrapped JSON affects the tool outcome too. Only opaque task IDs/statuses are emitted; titles, input and output are not published. A detached subagent remains detached until a bounded, structurally parsed, correlated terminal notification; unknown results are not terminal evidence. Duplicate or nested notification fields and invalid UTF-8/duplicate JSON properties are rejected or ignored rather than interpreted as completion. Notifications are provider-reported, not independent evidence. Free-text task acknowledgements and ID-less/partial todo lists remain unsupported; no full schema parity claim.

Reference: AgentTrail pinned SHA 3785d4e, claude.mjs startCall/finishCall/discover and tasks.mjs readResponse/claudeTaskEffect. Atlas opts for explicit directory authorization, native identity checking, bounded entry receipts, no raw tool detail and conservative structured task evidence. The reference handles additional textual acknowledgements and partial list effects that remain outside this slice. Local Linux Release: 22/22 synthetic and actual filesystem fixture cases passed, module coverage 97.40% lines and 85.05% branches. Earlier 62c31ae passed 12/12 exact-SHA CI. New SHA requires fresh checks. Still open: actual provider-version fixture qualification, common reader/cursor and atomic multi-effect storage integration, durable deduplication across restarts, hook/log reconciliation and independent verification. No change to MON-02.

## Third slice: durable provider-local journal and coverage requalification

This slice is deliberately isolated from the shared MON-02/EVT-01 contract. The current shared event store has a unique source-position index, whereas one Claude row can emit several effects. Do not create fictitious byte offsets or claim shared-store integration. ClaudeJournal accepts an authorized, complete LF/CRLF-framed record and its contiguous real source-byte range from a caller. It is an optional provider-local candidate journal, not the production common reader or normalized event feed. One immediate SQLite transaction with synchronous FULL persists all effects, an authenticated content-free receipt, the next byte cursor and versioned correlation state. A keyed digest authenticates exact replay without retaining raw row bytes. The state stores only opaque IDs, booleans and enums; HMAC binds scope, project/session/generation, authorized root, provider identity and checkpoint position. Wrong-key/root binding fails closed for an existing scope. Database and owner keys must be privately provisioned. State and receipts are authenticated metadata, not encrypted; the owner database must not be publicly exposed. Privileged rollback/deletion of the whole database and physical power-loss are not guaranteed. Record and payload quotas halt without moving the cursor. Capacity at an actual blocked source offset requires explicit owner intervention; a caller must not skip the record or substitute later bytes to resume. No retention/deletion workflow or database-size quota is claimed. No raw prompt, raw call/task ID, cwd or tool result is stored.

The reference AgentTrail 3785d4e correlates effects using a bounded cursor and reports latest cwd changes, with periodic activity persistence. Atlas now demonstrates atomic per-row effect/state durability rather than a claim of full reference feature parity. A scope loss from a previously tracked session emits abandonment/unknown and ScopeUnavailable, with no foreign timestamp or raw text, and later in-scope activity can resume. No completed work is inferred. The current adapter does not independently verify provider actions.

Exact local qualification: 76/76 Linux Release tests pass, Coverlet measures 100% executable lines and 100% branches for the complete Claude module at this revision (no new exclusions). Includes real process termination before and after commit, replay and cursor atomicity, transaction rollback, state version/shape and quota validation, authenticated invalid receipt, scope/key isolation, actual filesystem alias tests, source scope departure and resumption. A synthetic process-kill test is not a physical power-loss claim. The earlier 3bfb112 candidate achieved 55/55 tests and 100% line/branch coverage on each OS; this expanded revision requires fresh CI. The owner completion gate remains separate from regression floors. The production MON-02 batch/gap/discard integration, shared EVT-01 multi-effect contract and hook/log deduplication, provider-version qualification and independent acceptance remain open. No merge or closure claimed.

### Previous task coverage audit
The owner's new completion condition applies to all tasks: full measurable line/branch coverage across applicable platforms, all functional/security acceptance, independent review and authorized merge. Local Linux audit ran the existing suites on isolated git-archive copies, adding only Coverlet collector 6.0.4 to temporary test projects. No prior source or branch edits. Results are module-specific, not a claim that platform-specific Windows/macOS native paths can be executed on Linux.
- SEC-01 a97d5f7: 47/47, 64.43% lines, 62.60% branches.
- EVT-01 40c76e4: 31/31, 97.97% lines, 83.71% branches.
- API-01 aca92d5: 7/7, 95.67% lines, 80.95% branches.
- FS-01 aeb4203: 18/18, 77.94% lines, 60.14% branches.
- GIT-01 91b69bd, previously measured: 54/54 Linux, 100% lines, 97.35% branches.
- PLN-01 baff35f, previously measured: 70/70 Linux, 99.33% lines, 93.72% branches.
Prior tasks remain review candidates, not complete. Coverage must be requalified against each relevant exact SHA. Native platform coverage must be assessed with appropriate per-platform fixtures and combined evidence, without artificial exclusions.

## Reader gap and discard recovery

Provider-local journal now accepts trusted content-free reader gap receipts for
empty, invalid JSON, invalid encoding and oversized records. Each range is
committed atomically with the correlation state and cursor, including the
authenticated discard flag. A new gap conservatively invalidates pending calls
and detached subagents as unknown, emits SourceGap, and never infers completion.
Known identities remain for deduplication. Exact gap replay is authenticated;
changed kind or discard flag conflicts. A row cannot advance while oversized
discard is active. Gap receipts count toward the existing journal quota.
Schema migration adds the discard column transactionally; legacy non-discard
state/receipt authentication remains compatible. The trusted caller must obtain
the range from the authorized reader, not from arbitrary external requests.
A journal receipt is per range, not an atomic multi-range batch; production
publication requires a durable delivery/receipt contract. No common EVT-01
multi-effect or hook/log deduplication claim. The owner criterion is risk-based
functional acceptance, not an unconditional 100% coverage target.

Linux Release 81/81 including real process termination immediately before/after
gap commit, legacy schema migration, wrong kind/replay, authenticated discard
flag mutation, rollback and quota. Fresh platform CI required.

## Durable metadata receipt retrieval

ReadCommitted(offset, limit, through) reads complete authenticated receipts in a
SQLite read transaction, with a pinned high watermark, at most 64 records and
a 4 MiB serialized payload budget. An effect group remains intact. It does not
require access to the source transcript, and rejects missing, noncontiguous or
altered receipts within the requested page, invalid boundaries and wrong scope
keys. It is a trusted in-process read API, not a public endpoint or a claim of
full-history integrity against rollback of the database and key together.
Consumers must atomically apply a whole receipt with their own durable offset;
repeated delivery is permitted. Common normalized EVT-01 projection and
production consumer acknowledgement are not implemented by this method.
Local 85/85 cases include post-crash retrieval without source replay, pinned
pages with another writer, scope/key isolation and tampered/deleted receipts.
