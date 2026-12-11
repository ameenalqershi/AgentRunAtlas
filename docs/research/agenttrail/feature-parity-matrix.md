# Preliminary feature parity matrix — AgentTrail
Reference SHA: 3785d4ea62ca58b9ded853b2e4c3b99f12c02c97
Status: partial draft based on inspection of the repository tree, functions and selected code. No implementation or verification exists in AgentRunAtlas. The task IDs below correspond to actual work cards. The matrix remains incomplete; passing the reference project's test suite does not establish our parity.

| ID | Operation | Source reference | Input → output | Proposed AgentRunAtlas implementation | Acceptance test | Task | Status |
|---|---|---|---|---|---|---|---|
| PAR-001 | Claude session discovery | bin/lib/claude.mjs:119,174 | projects JSONL → metadata/effects | Claude adapter + bounded discovery | synthetic discovery/restart | ADP-01 | Not implemented |
| PAR-002 | Codex discovery | bin/lib/codex.mjs:140,174 | sessions JSONL → metadata/effects | Codex adapter | resumed session across days | ADP-02 | Not implemented |
| PAR-003 | Bounded log tailing | bin/lib/logtail.mjs:6,34 | file + offset → complete records | bounded streaming reader with persistent cursor | partial/truncate/oversize/duplicate | MON-02 | Not implemented |
| PAR-004 | Claude task results | bin/lib/tasks.mjs:88,114 | confirmed tool result → todo list | confirmed task projection | failed response leaves list intact | ADP-01 | Not implemented |
| PAR-005 | hook ingress | bin/agenttrail.mjs:298,1020 | local hook JSON → run activity | authenticated generic ingestion + opt-in legacy bridge | schema, replay, reject | ADP-03 | Not implemented |
| PAR-006 | pi relay | integrations/pi/index.js | lifecycle/tool events → hook | provider extension + opt-in | relay fixture, timeout | ADP-04 | Not implemented |
| PAR-007 | PLAN.md parsing | bin/agenttrail.mjs:140 | Markdown → IDs/tasks/deps/decisions | versioned parser + validation | statuses, links, malformed plans | PLN-01 | Not implemented |
| PAR-008 | filesystem activity | bin/agenttrail.mjs:735 | fs event → heat/activity | filtered watch registration + reconciliation | excluded dirs, overflow, rename | FS-01 | Not implemented |
| PAR-009 | git inference | bin/lib/git-scan.mjs:29; bin/lib/workstreams.mjs:182; bin/lib/areas.mjs:63 | Git history/refs → inferred areas and streams | read-only git service | branches/worktrees, no writes | GIT-01 | Not implemented |
| PAR-010 | observed-state recovery | bin/agenttrail.mjs:440,456 | persisted cursors/runs → restored state | SQLite transaction + checkpoint | crash/restart/idempotency | EVT-01 | Not implemented |
| PAR-011 | session status & evidence | bin/agenttrail.mjs:411,424 | run metadata → status/evidence | state machine + provenance | missing events ≠ completed | DOM-01, MON-01 | Not implemented |
| PAR-012 | live model feed | bin/agenttrail.mjs:706,1015; public/index.html:184 | model updates → browser | REST snapshot + SignalR sequence | disconnect/reconnect consistency | API-01 | Not implemented |
| PAR-013 | multi-project overview | bin/agenttrail.mjs:785,831,846 | boards → world/fleet | project registry + aggregate views | two projects and isolation | WEB-02 | Not implemented |
| PAR-014 | graph layout & interaction | public/index.html:283,327,492,502 | plan/derived model → graph | React Flow adapter | pan/zoom/collapse/live overlays | WEB-03 | Not implemented |
| PAR-015 | local request boundary | bin/agenttrail.mjs:869,881 | Host/Origin/action token → allow/deny | loopback, origin validation, scoped tokens | malicious origin and unauthorized write | SEC-01 | Not implemented |
| PAR-016 | terminal panel feed | bin/lib/panel.mjs:64; herdr/agenttrail/mods/agenttrail/ | model → panel feed | documented schema/compatible terminal integration | panel contract / UI behavior | INTG-01 | Not implemented |
| PAR-017 | CLI init and hook setup | bin/agenttrail.mjs:1108,1143 | authorized repo → PLAN.md, convention files, optional hooks | explicit dry-run/approval; idempotent changes | existing settings and malformed JSON; no write on watch | CLI-02, ADP-03 | Not implemented |
| PAR-018 | CLI port fallback and duplicate board detection | bin/agenttrail.mjs:1050,1090 | repo + local ports → one running board | project registry and loopback bind | port collision and duplicate watch | CLI-01 | Not implemented |
| PAR-019 | CLI restore known boards / autostart | bin/agenttrail.mjs:1171,1192 | stored repo metadata → board lifecycle | opt-in platform service and registry; dedicated CLI task linked | restart, stale/missing project; no auto writes | CLI-02 | Not implemented |
| PAR-020 | Provider event deduplication | bin/agenttrail.mjs:262,266,384,389 | hook + log effects → correlated run | stable event identity, source provenance | same call across sources, late events | MON-01 | Not implemented |
| PAR-021 | Subagent lifecycle and parent relationships | bin/agenttrail.mjs:286,349,371 | tool and log effects → child status | typed child graph; detached not ended | parallel/detached subagents, parent IDs | ADP-01 | Not implemented |
| PAR-022 | Plan setup and backfill suggestions | bin/agenttrail.mjs:1058,1108 | repo → suggested plan convention | explicit opt-in initializer; dedicated CLI task linked | watch never writes, preserve files | CLI-02, PLN-01 | Not implemented |
| PAR-023 | Herdr focus and local feed discovery | herdr/agenttrail/mods/agenttrail/feed.js:19,27,80,100 | focused terminal and validated panel → selected project | versioned panel contract and focus matching | no matches, stale replies, different repo | INTG-01 | Not implemented |
| PAR-024 | Git lineage and inferred areas | bin/lib/workstreams.mjs:182; bin/lib/areas.mjs:63 | git commits and worktrees → inferred map | read-only git graph with provenance | branch history, worktree, empty repository | GIT-01 | Not implemented |
| PAR-025 | Local run cards and observed activity | public/index.html:510,594 | model → run cards and observed status | live dashboard with uncertainty | synthetic lifecycle and tool failures | WEB-01 | Not implemented |
| PAR-026 | File tree and heat overlays | bin/agenttrail.mjs:930; public/index.html:419 | tree and file activity → file explorer | bounded explorer, provenance and truncation | file rename and excluded subtree | WEB-04 | Not implemented |
| PAR-027 | Archived run history | bin/agenttrail.mjs:398,424,440,456 | historical state → archive and restored state | bounded retention and export | clock-driven retention, restart | EVT-02 | Not implemented |
| PAR-028 | Component activity and handoff candidates | bin/agenttrail.mjs:272–284 | file writes → component trail | ownership and evidence distinction | overlap and missing attribution | PLN-02 | Not implemented |
| PAR-029 | Project discovery and registered-board tree | bin/agenttrail.mjs:919–940,1002–1009 | authorized project → discovery and tree | explicit registry, scoped project API | reject unregistered project, no path leakage | WEB-02 | Not implemented |
| PAR-030 | Plan staleness nudge | bin/agenttrail.mjs:995–1001 | cwd and plan age → reminder | read-only stale-plan indicator | outside scope and stale/updated plan | PLN-01 | Not implemented |

Open: remaining source branches, full UI semantics, Herdr internals, issue/PR/license inventory, all CLI commands, detailed mappings, runtime scenarios, per-feature evidence, independent review. No denominator accepted for total parity.
