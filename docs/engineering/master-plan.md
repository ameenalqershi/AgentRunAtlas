# AgentRunAtlas — Master plan and traceability matrix

Checkpoint 2026-12-11 — planning baseline, not implementation acceptance.

[Issues](https://github.com/ameenalqershi/AgentRunAtlas/issues) · [Trello](https://trello.com/b/GMgYpd2r) · [PR #1](https://github.com/ameenalqershi/AgentRunAtlas/pull/1)

63 distinct issue/card IDs, verified bidirectional URLs and 63 source/SVG/PNG triplets in PR #1. All tasks remain open. See [architecture](../../ARCHITECTURE.md), [roadmap](../../ROADMAP.md), [vision](../product-vision.md), [quality gates](quality-gates.md).

## Target architecture — not shipped

```mermaid
flowchart LR
 subgraph L[Authorized local node]
  S[Claude / Codex / hooks / pi] --> R[Bounded discovery and log readers]
  F[FileSystem / Git / PLAN] --> N[Scope / normalize / redact]
  R --> N
  N --> E[SQLite transaction: event + projection + cursor]
  E --> A[REST snapshot + SignalR]
  A --> W[CLI / Web Studio / graph]
 end
 E --> O[Durable outbox] --> H[Authenticated Hub / fleet health]
 H --> I[Engineering intelligence]
 E --> V[Evidence ledger / CI verification]
 I --> V
 H --> M[Desktop / mobile / MCP / integrations]
 V --> M
 V --> C[Leases / handoffs / approvals]
 C --> P{Explicit authorization?}
 P -->|No| D[Deny and audit]
 P -->|Yes| Q[Limited action + receipt] --> V
```

## Release sequence

```mermaid
flowchart LR
 R1[v0.1 local preview] --> R2[v0.2 parity] --> R3[v0.3 distributed] --> R4[v0.4 intelligence] --> R5[v0.5 integrations] --> R6[v0.6 coordination] --> R10[v1.0 stable]
 R10 -.-> F[FUT-01 research]
```

## Full dependency graph — 63 nodes

Solid arrows: explicit prerequisites extracted from Trello; slash shorthand expanded. Dotted arrows: proposed release-gate fixes, not approved scope changes. INTG-03 conditional COO-01 prerequisite applies only to future writes, not v0.5 read-only integration. All 63 nodes topologically sorted without cycles.

```mermaid
flowchart TB
 subgraph R0["v0.1.0"]
  ARC_01["ARC-01 #2"]
  ARC_02["ARC-02 #3"]
  ARC_03["ARC-03 #4"]
  RES_01["RES-01 #60"]
  RES_02["RES-02 #61"]
  RES_03["RES-03 #63"]
  RES_04["RES-04 #62"]
  FND_01["FND-01 #5"]
  FND_02["FND-02 #64"]
  DOM_01["DOM-01 #8"]
  MON_01["MON-01 #9"]
  MON_02["MON-02 #10"]
  ADP_01["ADP-01 #11"]
  ADP_02["ADP-02 #12"]
  FS_01["FS-01 #15"]
  EVT_01["EVT-01 #19"]
  API_01["API-01 #21"]
  CLI_01["CLI-01 #6"]
  WEB_01["WEB-01 #24"]
  SEC_01["SEC-01 #39"]
  SEC_03["SEC-03 #41"]
  QA_02["QA-02 #48"]
  DOC_01["DOC-01 #57"]
  REL_01["REL-01 #50"]
 end
 subgraph R1["v0.2.0"]
  CLI_02["CLI-02 #7"]
  ADP_03["ADP-03 #13"]
  ADP_04["ADP-04 #14"]
  GIT_01["GIT-01 #16"]
  PLN_01["PLN-01 #17"]
  PLN_02["PLN-02 #18"]
  EVT_02["EVT-02 #20"]
  WEB_02["WEB-02 #22"]
  WEB_03["WEB-03 #23"]
  WEB_04["WEB-04 #25"]
  PAR_01["PAR-01 #27"]
  INTG_01["INTG-01 #44"]
  QA_01["QA-01 #47"]
  QA_03["QA-03 #49"]
  REL_02["REL-02 #51"]
 end
 subgraph R2["v0.3.0"]
  SEC_02["SEC-02 #40"]
  DST_01["DST-01 #28"]
  DST_02["DST-02 #29"]
  DST_03["DST-03 #30"]
  REL_03["REL-03 #52"]
 end
 subgraph R3["v0.4.0"]
  INT_01["INT-01 #31"]
  INT_02["INT-02 #32"]
  INT_03["INT-03 #33"]
  VER_01["VER-01 #37"]
  VER_02["VER-02 #38"]
  REL_04["REL-04 #53"]
 end
 subgraph R4["v0.5.0"]
  DSK_01["DSK-01 #26"]
  MOB_01["MOB-01 #42"]
  MOB_02["MOB-02 #43"]
  INTG_02["INTG-02 #45"]
  INTG_03["INTG-03 #46"]
  REL_05["REL-05 #54"]
 end
 subgraph R5["v0.6.0"]
  COO_01["COO-01 #34"]
  COO_02["COO-02 #35"]
  COO_03["COO-03 #36"]
  REL_06["REL-06 #55"]
 end
 subgraph R6["v1.0.0"]
  DOC_02["DOC-02 #58"]
  REL_10["REL-10 #56"]
 end
 subgraph R7["Post-v1"]
  FUT_01["FUT-01 #59"]
 end
 ARC_01 --> ARC_02
 RES_01 --> ARC_02
 SEC_01 --> ARC_02
 ARC_01 --> ARC_03
 RES_03 --> FND_01
 ARC_03 --> FND_01
 FND_02 --> CLI_01
 API_01 --> CLI_01
 MON_01 --> CLI_01
 CLI_01 --> CLI_02
 PLN_01 --> CLI_02
 ADP_03 --> CLI_02
 ARC_02 --> DOM_01
 FND_02 --> DOM_01
 SEC_01 --> DOM_01
 DOM_01 --> MON_01
 MON_02 --> MON_01
 ADP_01 --> MON_01
 ADP_02 --> MON_01
 DOM_01 --> MON_02
 SEC_01 --> MON_02
 DOM_01 --> ADP_01
 MON_02 --> ADP_01
 SEC_01 --> ADP_01
 DOM_01 --> ADP_02
 MON_02 --> ADP_02
 SEC_01 --> ADP_02
 DOM_01 --> ADP_03
 SEC_01 --> ADP_03
 EVT_01 --> ADP_03
 ADP_03 --> ADP_04
 DOM_01 --> ADP_04
 SEC_01 --> FS_01
 DOM_01 --> FS_01
 EVT_01 --> FS_01
 DOM_01 --> GIT_01
 SEC_01 --> GIT_01
 DOM_01 --> PLN_01
 GIT_01 --> PLN_01
 PLN_01 --> PLN_02
 GIT_01 --> PLN_02
 FS_01 --> PLN_02
 MON_01 --> PLN_02
 DOM_01 --> EVT_01
 SEC_01 --> EVT_01
 EVT_01 --> EVT_02
 SEC_01 --> EVT_02
 EVT_01 --> API_01
 SEC_01 --> API_01
 API_01 --> WEB_02
 MON_01 --> WEB_02
 PLN_01 --> WEB_03
 API_01 --> WEB_03
 WEB_02 --> WEB_03
 API_01 --> WEB_01
 MON_01 --> WEB_01
 FS_01 --> WEB_01
 WEB_01 --> WEB_04
 WEB_03 --> WEB_04
 FS_01 --> WEB_04
 GIT_01 --> WEB_04
 CLI_01 --> DSK_01
 WEB_01 --> DSK_01
 SEC_01 --> DSK_01
 RES_04 --> PAR_01
 QA_01 --> PAR_01
 CLI_02 --> PAR_01
 WEB_04 --> PAR_01
 INTG_01 --> PAR_01
 REL_02 --> DST_01
 SEC_02 --> DST_01
 DOM_01 --> DST_01
 DST_01 --> DST_02
 EVT_01 --> DST_02
 SEC_02 --> DST_02
 DST_01 --> DST_03
 DST_02 --> DST_03
 API_01 --> DST_03
 WEB_02 --> DST_03
 GIT_01 --> INT_01
 PLN_02 --> INT_01
 EVT_01 --> INT_01
 INT_01 --> INT_02
 MON_01 --> INT_02
 DST_02 --> INT_02
 MON_01 --> INT_03
 EVT_02 --> INT_03
 VER_01 --> INT_03
 DOM_01 --> COO_01
 PLN_01 --> COO_01
 SEC_02 --> COO_01
 COO_01 --> COO_02
 VER_01 --> COO_02
 EVT_02 --> COO_02
 COO_01 --> COO_03
 SEC_02 --> COO_03
 VER_02 --> COO_03
 EVT_01 --> VER_01
 DOM_01 --> VER_01
 GIT_01 --> VER_01
 VER_01 --> VER_02
 INT_01 --> VER_02
 SEC_02 --> VER_02
 ARC_01 --> SEC_01
 SEC_01 --> SEC_02
 DOM_01 --> SEC_02
 SEC_01 --> SEC_03
 DOM_01 --> SEC_03
 EVT_01 --> SEC_03
 DST_03 --> MOB_01
 SEC_02 --> MOB_01
 API_01 --> MOB_01
 MOB_01 --> MOB_02
 DST_03 --> MOB_02
 VER_02 --> MOB_02
 API_01 --> INTG_01
 WEB_03 --> INTG_01
 SEC_01 --> INTG_01
 API_01 --> INTG_02
 VER_01 --> INTG_02
 VER_02 --> INTG_02
 SEC_02 --> INTG_02
 VER_02 --> INTG_03
 SEC_02 --> INTG_03
 FND_02 --> QA_01
 ADP_01 --> QA_01
 ADP_02 --> QA_01
 FS_01 --> QA_01
 GIT_01 --> QA_01
 CLI_01 --> QA_02
 WEB_01 --> QA_02
 ADP_01 --> QA_02
 ADP_02 --> QA_02
 EVT_01 --> QA_02
 FS_01 --> QA_02
 RES_02 --> QA_03
 MON_02 --> QA_03
 FS_01 --> QA_03
 EVT_01 --> QA_03
 API_01 --> QA_03
 FND_01 --> REL_01
 FND_02 --> REL_01
 CLI_01 --> REL_01
 QA_02 --> REL_01
 SEC_01 --> REL_01
 DOC_01 --> REL_01
 REL_01 --> REL_02
 PAR_01 --> REL_02
 QA_03 --> REL_02
 QA_01 --> REL_02
 REL_02 --> REL_03
 DST_01 --> REL_03
 DST_02 --> REL_03
 DST_03 --> REL_03
 SEC_02 --> REL_03
 REL_03 --> REL_04
 INT_01 --> REL_04
 INT_02 --> REL_04
 INT_03 --> REL_04
 VER_01 --> REL_04
 VER_02 --> REL_04
 REL_04 --> REL_05
 INTG_02 --> REL_05
 INTG_03 --> REL_05
 MOB_01 --> REL_05
 MOB_02 --> REL_05
 REL_05 --> REL_06
 COO_01 --> REL_06
 COO_02 --> REL_06
 COO_03 --> REL_06
 REL_06 --> REL_10
 DSK_01 --> REL_10
 QA_03 --> REL_10
 DOC_02 --> REL_10
 CLI_01 --> DOC_01
 SEC_01 --> DOC_01
 WEB_01 --> DOC_01
 ARC_02 --> DOC_02
 SEC_02 --> DOC_02
 REL_03 --> DOC_02
 REL_04 --> DOC_02
 REL_05 --> DOC_02
 REL_06 --> DOC_02
 ADP_03 --> FUT_01
 VER_01 --> FUT_01
 COO_02 --> FUT_01
 ARC_01 --> RES_01
 RES_01 --> RES_02
 RES_01 --> RES_04
 RES_02 --> RES_04
 RES_03 --> RES_04
 RES_01 --> RES_03
 FND_01 --> FND_02
 ARC_02 --> FND_02
 SEC_03 -.-> REL_01
 RES_04 -.-> REL_01
 ADP_04 -.-> REL_02
 EVT_02 -.-> REL_02
 DSK_01 -.-> REL_05
```

## Traceability matrix

| Task | Release target | Issue | Trello | Diagrams | Explicit prerequisites |
|---|---|---|---|---|---|
| ARC-01 | v0.1.0 | [#2](https://github.com/ameenalqershi/AgentRunAtlas/issues/2) | [Card](https://trello.com/c/S0PTLX3a/1-arc-01-%D8%B1%D8%A4%D9%8A%D8%A9-%D8%A7%D9%84%D9%85%D9%86%D8%AA%D8%AC-%D9%88%D8%AD%D8%AF%D9%88%D8%AF-%D8%A7%D9%84%D8%A5%D8%B5%D8%AF%D8%A7%D8%B1%D8%A7%D8%AA) | [MMD](../trello-flowcharts/ARC-01/release-gates.mmd) · [SVG](../trello-flowcharts/ARC-01/release-gates.svg) · [PNG](../trello-flowcharts/ARC-01/release-gates.png) | None |
| ARC-02 | v0.1.0 | [#3](https://github.com/ameenalqershi/AgentRunAtlas/issues/3) | [Card](https://trello.com/c/IpMFGdtl/2-arc-02-%D8%A7%D9%84%D9%85%D8%B9%D9%85%D8%A7%D8%B1%D9%8A%D8%A9-%D9%88%D8%AD%D8%AF%D9%88%D8%AF-%D8%A7%D9%84%D9%88%D8%AD%D8%AF%D8%A7%D8%AA) | [MMD](../trello-flowcharts/ARC-02/local-architecture.mmd) · [SVG](../trello-flowcharts/ARC-02/local-architecture.svg) · [PNG](../trello-flowcharts/ARC-02/local-architecture.png) | ARC-01, RES-01, SEC-01 |
| ARC-03 | v0.1.0 | [#4](https://github.com/ameenalqershi/AgentRunAtlas/issues/4) | [Card](https://trello.com/c/OstHMPcm/3-arc-03-%D8%AD%D9%88%D9%83%D9%85%D8%A9-%D8%A7%D9%84%D8%AA%D9%86%D9%81%D9%8A%D8%B0-%D9%88%D8%A7%D9%84%D8%AA%D8%A3%D9%87%D9%8A%D9%84) | [MMD](../trello-flowcharts/ARC-03/quality-gate.mmd) · [SVG](../trello-flowcharts/ARC-03/quality-gate.svg) · [PNG](../trello-flowcharts/ARC-03/quality-gate.png) | ARC-01 |
| FND-01 | v0.1.0 | [#5](https://github.com/ameenalqershi/AgentRunAtlas/issues/5) | [Card](https://trello.com/c/6U6ln1sF/8-fnd-01-%D8%A5%D9%86%D8%B4%D8%A7%D8%A1-%D8%A7%D9%84%D9%85%D8%B3%D8%AA%D9%88%D8%AF%D8%B9-%D8%A7%D9%84%D8%B9%D8%A7%D9%85-%D9%88%D9%88%D8%AB%D8%A7%D8%A6%D9%82-%D8%A7%D9%84%D8%AD%D9%88%D9%83%D9%85%D8%A9) | [MMD](../trello-flowcharts/FND-01/repository-bootstrap.mmd) · [SVG](../trello-flowcharts/FND-01/repository-bootstrap.svg) · [PNG](../trello-flowcharts/FND-01/repository-bootstrap.png) | RES-03, ARC-03 |
| CLI-01 | v0.1.0 | [#6](https://github.com/ameenalqershi/AgentRunAtlas/issues/6) | [Card](https://trello.com/c/IpYWVxV6/27-cli-01-%D8%AA%D8%B4%D8%BA%D9%8A%D9%84-watch-%D9%88status-%D9%88doctor-%D9%88%D8%A5%D9%8A%D9%82%D8%A7%D9%81-%D9%85%D8%AD%D9%84%D9%8A-%D8%A2%D9%85%D9%86) | [MMD](../trello-flowcharts/CLI-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/CLI-01/primary-workflow.svg) · [PNG](../trello-flowcharts/CLI-01/primary-workflow.png) | FND-02, API-01, MON-01 |
| CLI-02 | v0.2.0 | [#7](https://github.com/ameenalqershi/AgentRunAtlas/issues/7) | [Card](https://trello.com/c/tO4KZkFB/28-cli-02-%D8%AA%D9%87%D9%8A%D8%A6%D8%A9-%D8%A7%D9%84%D9%85%D8%B4%D8%B1%D9%88%D8%B9-%D9%88%D8%A5%D8%B9%D8%A7%D8%AF%D8%A9-%D8%AA%D8%B4%D8%BA%D9%8A%D9%84-%D8%A7%D9%84%D9%85%D8%B4%D8%A7%D8%B1%D9%8A%D8%B9-%D8%A7%D9%84%D9%85%D8%B9%D8%B1%D9%88%D9%81%D8%A9) | [MMD](../trello-flowcharts/CLI-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/CLI-02/primary-workflow.svg) · [PNG](../trello-flowcharts/CLI-02/primary-workflow.png) | CLI-01, PLN-01, ADP-03 |
| DOM-01 | v0.1.0 | [#8](https://github.com/ameenalqershi/AgentRunAtlas/issues/8) | [Card](https://trello.com/c/NY2UBBkb/10-dom-01-%D9%87%D9%88%D9%8A%D8%A9-%D8%A7%D9%84%D8%AC%D9%84%D8%B3%D8%A9-%D9%88%D9%85%D8%AE%D8%B7%D8%B7-%D8%A7%D9%84%D8%A3%D8%AD%D8%AF%D8%A7%D8%AB-%D8%A7%D9%84%D9%85%D9%88%D8%AD%D8%AF) | [MMD](../trello-flowcharts/DOM-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/DOM-01/primary-workflow.svg) · [PNG](../trello-flowcharts/DOM-01/primary-workflow.png) | ARC-02, FND-02, SEC-01 |
| MON-01 | v0.1.0 | [#9](https://github.com/ameenalqershi/AgentRunAtlas/issues/9) | [Card](https://trello.com/c/jAw0fCe1/12-mon-01-%D8%A7%D9%83%D8%AA%D8%B4%D8%A7%D9%81-%D8%A7%D9%84%D8%AC%D9%84%D8%B3%D8%A7%D8%AA-%D9%88%D8%B1%D8%A8%D8%B7-%D8%A7%D9%84%D9%87%D9%88%D9%8A%D8%A9-%D9%88%D8%AF%D9%88%D8%B1%D8%A9-%D8%A7%D9%84%D8%AD%D9%8A%D8%A7%D8%A9) | [MMD](../trello-flowcharts/MON-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/MON-01/primary-workflow.svg) · [PNG](../trello-flowcharts/MON-01/primary-workflow.png) | DOM-01, MON-02, ADP-01/02 |
| MON-02 | v0.1.0 | [#10](https://github.com/ameenalqershi/AgentRunAtlas/issues/10) | [Card](https://trello.com/c/Tmoogcj3/13-mon-02-%D9%82%D8%A7%D8%B1%D8%A6-jsonl-%D8%AA%D8%B2%D8%A7%D9%8A%D8%AF%D9%8A-%D8%A8%D8%B0%D8%A7%D9%83%D8%B1%D8%A9-%D9%85%D8%AD%D8%AF%D9%88%D8%AF%D8%A9) | [MMD](../trello-flowcharts/MON-02/incremental-reader.mmd) · [SVG](../trello-flowcharts/MON-02/incremental-reader.svg) · [PNG](../trello-flowcharts/MON-02/incremental-reader.png) | DOM-01, SEC-01 |
| ADP-01 | v0.1.0 | [#11](https://github.com/ameenalqershi/AgentRunAtlas/issues/11) | [Card](https://trello.com/c/KRDSozgM/14-adp-01-%D9%85%D8%AD%D9%88%D9%84-claude-code-%D8%A7%D9%83%D8%AA%D8%B4%D8%A7%D9%81-%D8%A7%D9%84%D8%B3%D8%AC%D9%84-%D9%88%D8%A7%D9%84%D8%A3%D8%AF%D9%88%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D9%85%D9%87%D8%A7%D9%85) | [MMD](../trello-flowcharts/ADP-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/ADP-01/primary-workflow.svg) · [PNG](../trello-flowcharts/ADP-01/primary-workflow.png) | DOM-01, MON-02, SEC-01 |
| ADP-02 | v0.1.0 | [#12](https://github.com/ameenalqershi/AgentRunAtlas/issues/12) | [Card](https://trello.com/c/GUlNySNe/15-adp-02-%D9%85%D8%AD%D9%88%D9%84-codex-cli-%D8%A7%D9%83%D8%AA%D8%B4%D8%A7%D9%81-rollouts-%D9%88%D8%A7%D8%B3%D8%AA%D8%B9%D8%A7%D8%AF%D8%A9-%D8%A7%D9%84%D8%B3%D9%8A%D8%A7%D9%82) | [MMD](../trello-flowcharts/ADP-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/ADP-02/primary-workflow.svg) · [PNG](../trello-flowcharts/ADP-02/primary-workflow.png) | DOM-01, MON-02, SEC-01 |
| ADP-03 | v0.2.0 | [#13](https://github.com/ameenalqershi/AgentRunAtlas/issues/13) | [Card](https://trello.com/c/TR4vbB2M/16-adp-03-generic-ingestion-%D9%88claude-hooks-%D8%A7%D9%84%D9%85%D8%B5%D8%B1%D8%AD-%D8%A8%D9%87%D8%A7) | [MMD](../trello-flowcharts/ADP-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/ADP-03/primary-workflow.svg) · [PNG](../trello-flowcharts/ADP-03/primary-workflow.png) | DOM-01, SEC-01, EVT-01 |
| ADP-04 | v0.2.0 | [#14](https://github.com/ameenalqershi/AgentRunAtlas/issues/14) | [Card](https://trello.com/c/NPBdlo7T/17-adp-04-%D8%AA%D9%83%D8%A7%D9%85%D9%84-pi-%D9%88%D9%85%D8%AB%D8%A7%D9%84-provider-sdk) | [MMD](../trello-flowcharts/ADP-04/primary-workflow.mmd) · [SVG](../trello-flowcharts/ADP-04/primary-workflow.svg) · [PNG](../trello-flowcharts/ADP-04/primary-workflow.png) | ADP-03, DOM-01 |
| FS-01 | v0.1.0 | [#15](https://github.com/ameenalqershi/AgentRunAtlas/issues/15) | [Card](https://trello.com/c/5mGZahY0/18-fs-01-%D9%85%D8%B1%D8%A7%D9%82%D8%A8%D8%A9-%D8%A7%D9%84%D9%85%D9%84%D9%81%D8%A7%D8%AA-%D9%85%D8%B9-%D8%A7%D8%B3%D8%AA%D8%A8%D8%B9%D8%A7%D8%AF-%D9%82%D8%A8%D9%84-%D8%A7%D9%84%D8%AA%D8%B3%D8%AC%D9%8A%D9%84-%D9%88%D8%A7%D9%84%D8%A7%D8%B3%D8%AA%D8%B9%D8%A7%D8%AF%D8%A9) | [MMD](../trello-flowcharts/FS-01/watcher-recovery.mmd) · [SVG](../trello-flowcharts/FS-01/watcher-recovery.svg) · [PNG](../trello-flowcharts/FS-01/watcher-recovery.png) | SEC-01, DOM-01, EVT-01 |
| GIT-01 | v0.2.0 | [#16](https://github.com/ameenalqershi/AgentRunAtlas/issues/16) | [Card](https://trello.com/c/BacwdQtY/19-git-01-%D8%A7%D9%83%D8%AA%D8%B4%D8%A7%D9%81-git-%D9%88%D8%A7%D9%84%D9%81%D8%B1%D9%88%D8%B9-%D9%88%D8%A7%D9%84%D9%80-worktrees-%D8%AF%D9%88%D9%86-%D9%83%D8%AA%D8%A7%D8%A8%D8%A9) | [MMD](../trello-flowcharts/GIT-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/GIT-01/primary-workflow.svg) · [PNG](../trello-flowcharts/GIT-01/primary-workflow.png) | DOM-01, SEC-01 |
| PLN-01 | v0.2.0 | [#17](https://github.com/ameenalqershi/AgentRunAtlas/issues/17) | [Card](https://trello.com/c/sIyZkGRF/20-pln-01-%D8%A7%D8%B3%D8%AA%D9%8A%D8%B1%D8%A7%D8%AF-planmd-%D9%88%D8%A7%D9%84%D8%AA%D8%AD%D9%82%D9%82-%D9%85%D9%86-ids-%D9%88%D8%A7%D9%84%D8%A7%D8%B9%D8%AA%D9%85%D8%A7%D8%AF%D9%8A%D8%A7%D8%AA) | [MMD](../trello-flowcharts/PLN-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/PLN-01/primary-workflow.svg) · [PNG](../trello-flowcharts/PLN-01/primary-workflow.png) | DOM-01, GIT-01 |
| PLN-02 | v0.2.0 | [#18](https://github.com/ameenalqershi/AgentRunAtlas/issues/18) | [Card](https://trello.com/c/xCjhXPV3/32-pln-02-%D8%B1%D8%A8%D8%B7-%D8%A7%D9%84%D9%85%D9%84%D9%81%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D9%85%D9%83%D9%88%D9%86%D8%A7%D8%AA-%D9%88%D9%85%D8%B3%D8%A7%D8%B1%D8%A7%D8%AA-%D8%A7%D9%84%D9%86%D8%B4%D8%A7%D8%B7-%D9%88%D8%A7%D9%84%D8%A7%D8%B3%D8%AA%D8%AF%D9%84%D8%A7%D9%84) | [MMD](../trello-flowcharts/PLN-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/PLN-02/primary-workflow.svg) · [PNG](../trello-flowcharts/PLN-02/primary-workflow.png) | PLN-01, GIT-01, FS-01, MON-01 |
| EVT-01 | v0.1.0 | [#19](https://github.com/ameenalqershi/AgentRunAtlas/issues/19) | [Card](https://trello.com/c/vSeWX8g8/21-evt-01-%D8%AA%D8%AE%D8%B2%D9%8A%D9%86-%D8%A7%D9%84%D8%A3%D8%AD%D8%AF%D8%A7%D8%AB-%D9%88%D8%A7%D9%84%D9%80-cursors-%D8%A8%D9%85%D8%B9%D8%A7%D9%85%D9%84%D8%A7%D8%AA-sqlite) | [MMD](../trello-flowcharts/EVT-01/transactional-ingestion.mmd) · [SVG](../trello-flowcharts/EVT-01/transactional-ingestion.svg) · [PNG](../trello-flowcharts/EVT-01/transactional-ingestion.png) | DOM-01, SEC-01 |
| EVT-02 | v0.2.0 | [#20](https://github.com/ameenalqershi/AgentRunAtlas/issues/20) | [Card](https://trello.com/c/TmUtRhcl/31-evt-02-%D8%A3%D8%B1%D8%B4%D9%81%D8%A9-%D8%A7%D9%84%D8%AC%D9%84%D8%B3%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D8%A7%D8%AD%D8%AA%D9%81%D8%A7%D8%B8-%D9%88%D8%A7%D9%84%D8%AA%D8%B5%D8%AF%D9%8A%D8%B1-%D8%A7%D9%84%D8%A2%D9%85%D9%86) | [MMD](../trello-flowcharts/EVT-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/EVT-02/primary-workflow.svg) · [PNG](../trello-flowcharts/EVT-02/primary-workflow.png) | EVT-01, SEC-01 |
| API-01 | v0.1.0 | [#21](https://github.com/ameenalqershi/AgentRunAtlas/issues/21) | [Card](https://trello.com/c/iC0pjw0J/22-api-01-snapshot-api-%D9%88%D8%AA%D8%AD%D8%AF%D9%8A%D8%AB%D8%A7%D8%AA-signalr-%D9%85%D8%B9-%D8%A7%D9%84%D8%A7%D8%B3%D8%AA%D8%B9%D8%A7%D8%AF%D8%A9) | [MMD](../trello-flowcharts/API-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/API-01/primary-workflow.svg) · [PNG](../trello-flowcharts/API-01/primary-workflow.png) | EVT-01, SEC-01 |
| WEB-02 | v0.2.0 | [#22](https://github.com/ameenalqershi/AgentRunAtlas/issues/22) | [Card](https://trello.com/c/j76v8OE8/23-web-02-%D9%84%D9%88%D8%AD%D8%A9-%D8%A7%D9%84%D9%85%D8%B4%D8%A7%D8%B1%D9%8A%D8%B9-%D9%88%D8%A7%D9%84%D8%AC%D9%84%D8%B3%D8%A7%D8%AA-%D9%85%D8%AA%D8%B9%D8%AF%D8%AF%D8%A9-%D8%A7%D9%84%D9%85%D8%B4%D8%A7%D8%B1%D9%8A%D8%B9) | [MMD](../trello-flowcharts/WEB-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/WEB-02/primary-workflow.svg) · [PNG](../trello-flowcharts/WEB-02/primary-workflow.png) | API-01, MON-01 |
| WEB-03 | v0.2.0 | [#23](https://github.com/ameenalqershi/AgentRunAtlas/issues/23) | [Card](https://trello.com/c/2b6KaQbJ/24-web-03-%D8%AE%D8%B1%D9%8A%D8%B7%D8%A9-%D8%A7%D9%84%D9%85%D9%83%D9%88%D9%86%D8%A7%D8%AA-%D8%A7%D9%84%D8%AA%D9%81%D8%A7%D8%B9%D9%84%D9%8A%D8%A9-%D9%88%D8%B7%D8%A8%D9%82%D8%A7%D8%AA-%D8%A7%D9%84%D9%86%D8%B4%D8%A7%D8%B7) | [MMD](../trello-flowcharts/WEB-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/WEB-03/primary-workflow.svg) · [PNG](../trello-flowcharts/WEB-03/primary-workflow.png) | PLN-01, API-01, WEB-02 |
| WEB-01 | v0.1.0 | [#24](https://github.com/ameenalqershi/AgentRunAtlas/issues/24) | [Card](https://trello.com/c/GqbWO8Bl/29-web-01-%D9%84%D9%88%D8%AD%D8%A9-%D8%A7%D9%84%D9%85%D8%B1%D8%A7%D9%82%D8%A8%D8%A9-%D8%A7%D9%84%D9%85%D8%AD%D9%84%D9%8A%D8%A9-%D9%88%D8%A7%D9%84%D8%AC%D9%84%D8%B3%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D8%A3%D8%AF%D9%88%D8%A7%D8%AA) | [MMD](../trello-flowcharts/WEB-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/WEB-01/primary-workflow.svg) · [PNG](../trello-flowcharts/WEB-01/primary-workflow.png) | API-01, MON-01, FS-01 |
| WEB-04 | v0.2.0 | [#25](https://github.com/ameenalqershi/AgentRunAtlas/issues/25) | [Card](https://trello.com/c/aD4bG3PV/30-web-04-%D9%85%D8%B3%D8%AA%D9%83%D8%B4%D9%81-%D8%A7%D9%84%D9%85%D9%84%D9%81%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D9%86%D8%B4%D8%A7%D8%B7-%D9%88%D8%AD%D8%B1%D8%A7%D8%B1%D8%A9-%D8%A7%D9%84%D9%85%D9%83%D9%88%D9%86%D8%A7%D8%AA) | [MMD](../trello-flowcharts/WEB-04/primary-workflow.mmd) · [SVG](../trello-flowcharts/WEB-04/primary-workflow.svg) · [PNG](../trello-flowcharts/WEB-04/primary-workflow.png) | WEB-01, WEB-03, FS-01, GIT-01 |
| DSK-01 | v0.5.0 | [#26](https://github.com/ameenalqershi/AgentRunAtlas/issues/26) | [Card](https://trello.com/c/1BM71J5t/39-dsk-01-%D8%AA%D8%B7%D8%A8%D9%8A%D9%82-%D8%B3%D8%B7%D8%AD-%D8%A7%D9%84%D9%85%D9%83%D8%AA%D8%A8-%D9%88%D8%AA%D8%B4%D8%BA%D9%8A%D9%84-%D8%A7%D9%84%D9%85%D8%B6%D9%8A%D9%81-%D8%A7%D9%84%D9%85%D8%AD%D9%84%D9%8A) | [MMD](../trello-flowcharts/DSK-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/DSK-01/primary-workflow.svg) · [PNG](../trello-flowcharts/DSK-01/primary-workflow.png) | CLI-01, WEB-01, SEC-01 |
| PAR-01 | v0.2.0 | [#27](https://github.com/ameenalqershi/AgentRunAtlas/issues/27) | [Card](https://trello.com/c/9JfRDA7W/33-par-01-%D8%A8%D9%88%D8%A7%D8%A8%D8%A9-%D8%A5%D8%AB%D8%A8%D8%A7%D8%AA-%D8%A7%D9%84%D8%AA%D9%83%D8%A7%D9%81%D8%A4-%D8%A7%D9%84%D9%88%D8%B8%D9%8A%D9%81%D9%8A) | [MMD](../trello-flowcharts/PAR-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/PAR-01/primary-workflow.svg) · [PNG](../trello-flowcharts/PAR-01/primary-workflow.png) | RES-04, QA-01, CLI-02, WEB-04, INTG-01 |
| DST-01 | v0.3.0 | [#28](https://github.com/ameenalqershi/AgentRunAtlas/issues/28) | [Card](https://trello.com/c/Rb4JVds8/40-dst-01-%D8%AA%D8%B3%D8%AC%D9%8A%D9%84-%D8%B9%D9%82%D8%AF-node-%D9%88%D8%B1%D8%A8%D8%B7%D9%87%D8%A7-%D8%A8%D9%80-hub) | [MMD](../trello-flowcharts/DST-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/DST-01/primary-workflow.svg) · [PNG](../trello-flowcharts/DST-01/primary-workflow.png) | REL-02, SEC-02, DOM-01 |
| DST-02 | v0.3.0 | [#29](https://github.com/ameenalqershi/AgentRunAtlas/issues/29) | [Card](https://trello.com/c/wudGLdpv/41-dst-02-%D9%85%D8%B2%D8%A7%D9%85%D9%86%D8%A9-%D8%A7%D9%84%D8%A3%D8%AD%D8%AF%D8%A7%D8%AB-%D9%85%D8%B9-%D8%A7%D9%84%D8%B9%D9%85%D9%84-%D8%AF%D9%88%D9%86-%D8%A7%D8%AA%D8%B5%D8%A7%D9%84) | [MMD](../trello-flowcharts/DST-02/outbox-ack.mmd) · [SVG](../trello-flowcharts/DST-02/outbox-ack.svg) · [PNG](../trello-flowcharts/DST-02/outbox-ack.png) | DST-01, EVT-01, SEC-02 |
| DST-03 | v0.3.0 | [#30](https://github.com/ameenalqershi/AgentRunAtlas/issues/30) | [Card](https://trello.com/c/dOe0glAR/42-dst-03-%D9%85%D8%B1%D8%A7%D9%82%D8%A8%D8%A9-%D8%A7%D9%84%D8%A3%D8%B3%D8%B7%D9%88%D9%84-%D9%88%D8%B5%D8%AD%D8%A9-%D8%A7%D9%84%D8%B9%D9%82%D8%AF) | [MMD](../trello-flowcharts/DST-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/DST-03/primary-workflow.svg) · [PNG](../trello-flowcharts/DST-03/primary-workflow.png) | DST-01, DST-02, API-01, WEB-02 |
| INT-01 | v0.4.0 | [#31](https://github.com/ameenalqershi/AgentRunAtlas/issues/31) | [Card](https://trello.com/c/o0l3BAbO/43-int-01-%D8%AA%D8%AD%D9%84%D9%8A%D9%84-%D8%A7%D9%84%D8%AA%D8%BA%D9%8A%D9%8A%D8%B1%D8%A7%D8%AA-%D9%88%D8%B1%D8%A8%D8%B7%D9%87%D8%A7-%D8%A8%D8%A7%D9%84%D9%85%D9%83%D9%88%D9%86%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D8%B1%D9%85%D9%88%D8%B2) | [MMD](../trello-flowcharts/INT-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/INT-01/primary-workflow.svg) · [PNG](../trello-flowcharts/INT-01/primary-workflow.png) | GIT-01, PLN-02, EVT-01 |
| INT-02 | v0.4.0 | [#32](https://github.com/ameenalqershi/AgentRunAtlas/issues/32) | [Card](https://trello.com/c/6y1XyYsw/44-int-02-%D8%A7%D9%83%D8%AA%D8%B4%D8%A7%D9%81-%D8%A7%D9%84%D8%AA%D8%B9%D8%A7%D8%B1%D8%B6%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D8%A7%D8%B2%D8%AF%D9%88%D8%A7%D8%AC-%D9%81%D9%8A-%D8%B9%D9%85%D9%84-%D8%A7%D9%84%D9%88%D9%83%D9%84%D8%A7%D8%A1) | [MMD](../trello-flowcharts/INT-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/INT-02/primary-workflow.svg) · [PNG](../trello-flowcharts/INT-02/primary-workflow.png) | INT-01, MON-01, DST-02 |
| INT-03 | v0.4.0 | [#33](https://github.com/ameenalqershi/AgentRunAtlas/issues/33) | [Card](https://trello.com/c/Xkzq99Fs/45-int-03-%D8%AA%D8%AD%D9%84%D9%8A%D9%84-%D8%B2%D9%85%D9%86-%D8%A7%D9%84%D8%AA%D9%86%D9%81%D9%8A%D8%B0-%D9%88%D8%A7%D9%84%D8%A7%D8%AE%D8%AA%D9%86%D8%A7%D9%82%D8%A7%D8%AA-%D9%88%D9%85%D8%A4%D8%B4%D8%B1%D8%A7%D8%AA-%D8%A7%D9%84%D8%A3%D8%AF%D8%A7%D8%A1) | [MMD](../trello-flowcharts/INT-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/INT-03/primary-workflow.svg) · [PNG](../trello-flowcharts/INT-03/primary-workflow.png) | MON-01, EVT-02, VER-01 |
| COO-01 | v0.6.0 | [#34](https://github.com/ameenalqershi/AgentRunAtlas/issues/34) | [Card](https://trello.com/c/gD3t5l1t/46-coo-01-%D8%B3%D8%AC%D9%84-%D8%A7%D9%84%D9%85%D9%87%D8%A7%D9%85-%D9%88%D8%AA%D8%AE%D8%B5%D9%8A%D8%B5-%D8%A7%D9%84%D9%86%D8%B7%D8%A7%D9%82-%D9%88%D8%A7%D9%84%D9%88%D9%83%D9%84%D8%A7%D8%A1) | [MMD](../trello-flowcharts/COO-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/COO-01/primary-workflow.svg) · [PNG](../trello-flowcharts/COO-01/primary-workflow.png) | DOM-01, PLN-01, SEC-02 |
| COO-02 | v0.6.0 | [#35](https://github.com/ameenalqershi/AgentRunAtlas/issues/35) | [Card](https://trello.com/c/REogzXAr/47-coo-02-%D9%86%D9%82%D8%A7%D8%B7-%D8%A7%D9%84%D8%A7%D8%B3%D8%AA%D8%A6%D9%86%D8%A7%D9%81-%D9%88%D8%AA%D8%B3%D9%84%D9%8A%D9%85-%D8%A7%D9%84%D9%85%D9%87%D8%A7%D9%85-%D8%A8%D9%8A%D9%86-%D8%A7%D9%84%D9%88%D9%83%D9%84%D8%A7%D8%A1) | [MMD](../trello-flowcharts/COO-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/COO-02/primary-workflow.svg) · [PNG](../trello-flowcharts/COO-02/primary-workflow.png) | COO-01, VER-01, EVT-02 |
| COO-03 | v0.6.0 | [#36](https://github.com/ameenalqershi/AgentRunAtlas/issues/36) | [Card](https://trello.com/c/Ch38cP6j/48-coo-03-%D8%A8%D9%88%D8%A7%D8%A8%D8%A7%D8%AA-%D8%A7%D9%84%D9%85%D9%88%D8%A7%D9%81%D9%82%D8%A9-%D9%88%D8%A7%D9%84%D8%AA%D8%AD%D9%83%D9%85-%D8%A7%D9%84%D9%85%D8%B5%D8%B1%D8%AD-%D8%A8%D9%87) | [MMD](../trello-flowcharts/COO-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/COO-03/primary-workflow.svg) · [PNG](../trello-flowcharts/COO-03/primary-workflow.png) | COO-01, SEC-02, VER-02 |
| VER-01 | v0.4.0 | [#37](https://github.com/ameenalqershi/AgentRunAtlas/issues/37) | [Card](https://trello.com/c/2fgH20Td/49-ver-01-%D8%B3%D8%AC%D9%84-%D8%A7%D9%84%D8%A3%D8%AF%D9%84%D8%A9-%D9%88%D8%B1%D8%A8%D8%B7%D9%87%D8%A7-%D8%A8%D8%A7%D9%84%D9%85%D9%87%D9%85%D8%A9-%D9%88%D8%A7%D9%84%D9%85%D8%B1%D8%A7%D8%AC%D8%B9%D8%A9) | [MMD](../trello-flowcharts/VER-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/VER-01/primary-workflow.svg) · [PNG](../trello-flowcharts/VER-01/primary-workflow.png) | EVT-01, DOM-01, GIT-01 |
| VER-02 | v0.4.0 | [#38](https://github.com/ameenalqershi/AgentRunAtlas/issues/38) | [Card](https://trello.com/c/QoaOYQB9/50-ver-02-%D8%A7%D9%84%D8%AA%D8%AD%D9%82%D9%82-%D9%85%D9%86-%D8%A7%D9%84%D9%81%D8%AD%D9%88%D8%B5-%D9%88ci-%D9%88%D8%A8%D9%88%D8%A7%D8%A8%D8%A7%D8%AA-%D8%A7%D9%84%D9%82%D8%A8%D9%88%D9%84) | [MMD](../trello-flowcharts/VER-02/verification-gate.mmd) · [SVG](../trello-flowcharts/VER-02/verification-gate.svg) · [PNG](../trello-flowcharts/VER-02/verification-gate.png) | VER-01, INT-01, SEC-02 |
| SEC-01 | v0.1.0 | [#39](https://github.com/ameenalqershi/AgentRunAtlas/issues/39) | [Card](https://trello.com/c/f9ypNLct/11-sec-01-threat-model-%D9%88%D8%AD%D8%AF%D9%88%D8%AF-%D8%A7%D9%84%D8%AB%D9%82%D8%A9-%D8%A7%D9%84%D9%85%D8%AD%D9%84%D9%8A%D8%A9) | [MMD](../trello-flowcharts/SEC-01/trust-boundary.mmd) · [SVG](../trello-flowcharts/SEC-01/trust-boundary.svg) · [PNG](../trello-flowcharts/SEC-01/trust-boundary.png) | ARC-01 |
| SEC-02 | v0.3.0 | [#40](https://github.com/ameenalqershi/AgentRunAtlas/issues/40) | [Card](https://trello.com/c/hvqHosG2/51-sec-02-%D9%85%D8%B5%D8%A7%D8%AF%D9%82%D8%A9-%D9%88%D8%B5%D9%84%D8%A7%D8%AD%D9%8A%D8%A7%D8%AA-%D9%88%D8%AA%D8%B4%D9%81%D9%8A%D8%B1-%D8%A7%D9%84%D9%86%D9%82%D9%84-%D9%85%D8%AA%D8%B9%D8%AF%D8%AF-%D8%A7%D9%84%D8%B9%D9%82%D8%AF) | [MMD](../trello-flowcharts/SEC-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/SEC-02/primary-workflow.svg) · [PNG](../trello-flowcharts/SEC-02/primary-workflow.png) | SEC-01, DOM-01 |
| SEC-03 | v0.1.0 | [#41](https://github.com/ameenalqershi/AgentRunAtlas/issues/41) | [Card](https://trello.com/c/UYdhci2v/52-sec-03-%D8%AA%D9%86%D9%82%D9%8A%D8%AD-%D8%A7%D9%84%D8%A8%D9%8A%D8%A7%D9%86%D8%A7%D8%AA-%D9%88%D8%A5%D8%AF%D8%A7%D8%B1%D8%A9-%D8%A7%D9%84%D8%A7%D8%AD%D8%AA%D9%81%D8%A7%D8%B8-%D9%88%D8%A7%D9%84%D8%AE%D8%B5%D9%88%D8%B5%D9%8A%D8%A9) | [MMD](../trello-flowcharts/SEC-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/SEC-03/primary-workflow.svg) · [PNG](../trello-flowcharts/SEC-03/primary-workflow.png) | SEC-01, DOM-01, EVT-01 |
| MOB-01 | v0.5.0 | [#42](https://github.com/ameenalqershi/AgentRunAtlas/issues/42) | [Card](https://trello.com/c/YWGVMTvx/53-mob-01-%D8%AA%D8%B7%D8%A8%D9%8A%D9%82-%D8%A7%D9%84%D9%85%D9%88%D8%A8%D8%A7%D9%8A%D9%84-%D9%84%D9%85%D8%B1%D8%A7%D9%82%D8%A8%D8%A9-%D8%A7%D9%84%D9%85%D8%B4%D8%A7%D8%B1%D9%8A%D8%B9-%D9%88%D8%A7%D9%84%D8%AC%D9%84%D8%B3%D8%A7%D8%AA) | [MMD](../trello-flowcharts/MOB-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/MOB-01/primary-workflow.svg) · [PNG](../trello-flowcharts/MOB-01/primary-workflow.png) | DST-03, SEC-02, API-01 |
| MOB-02 | v0.5.0 | [#43](https://github.com/ameenalqershi/AgentRunAtlas/issues/43) | [Card](https://trello.com/c/t39aiqQ6/56-mob-02-%D8%AA%D9%86%D8%A8%D9%8A%D9%87%D8%A7%D8%AA-%D8%A7%D9%84%D9%85%D9%88%D8%A8%D8%A7%D9%8A%D9%84-%D9%88%D8%AD%D8%A7%D9%84%D8%A7%D8%AA-%D8%A7%D9%84%D8%A7%D8%B3%D8%AA%D8%A6%D9%86%D8%A7%D9%81) | [MMD](../trello-flowcharts/MOB-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/MOB-02/primary-workflow.svg) · [PNG](../trello-flowcharts/MOB-02/primary-workflow.png) | MOB-01, DST-03, VER-02 |
| INTG-01 | v0.2.0 | [#44](https://github.com/ameenalqershi/AgentRunAtlas/issues/44) | [Card](https://trello.com/c/95Bc9fkd/25-intg-01-panel-feed-%D9%88%D8%AA%D9%83%D8%A7%D9%85%D9%84-herdr-%D8%A7%D9%84%D9%88%D8%B8%D9%8A%D9%81%D9%8A) | [MMD](../trello-flowcharts/INTG-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/INTG-01/primary-workflow.svg) · [PNG](../trello-flowcharts/INTG-01/primary-workflow.png) | API-01, WEB-03, SEC-01 |
| INTG-02 | v0.5.0 | [#45](https://github.com/ameenalqershi/AgentRunAtlas/issues/45) | [Card](https://trello.com/c/bWbhHtCW/54-intg-02-%D8%AE%D8%A7%D8%AF%D9%85-mcp-%D9%84%D9%84%D9%82%D8%B1%D8%A7%D8%A1%D8%A9-%D9%88%D8%A7%D9%84%D8%A7%D8%B3%D8%AA%D8%B9%D9%84%D8%A7%D9%85-%D8%B9%D9%86-%D8%A7%D9%84%D8%AD%D8%A7%D9%84%D8%A9-%D9%88%D8%A7%D9%84%D8%A3%D8%AF%D9%84%D8%A9) | [MMD](../trello-flowcharts/INTG-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/INTG-02/primary-workflow.svg) · [PNG](../trello-flowcharts/INTG-02/primary-workflow.png) | API-01, VER-01/02, SEC-02 |
| INTG-03 | v0.5.0 | [#46](https://github.com/ameenalqershi/AgentRunAtlas/issues/46) | [Card](https://trello.com/c/bYVKd7iw/55-intg-03-%D8%AA%D9%83%D8%A7%D9%85%D9%84-github-%D9%88ci-%D9%88%D9%85%D9%88%D8%B5%D9%84%D8%A7%D8%AA-%D8%A5%D8%AF%D8%A7%D8%B1%D8%A9-%D8%A7%D9%84%D9%85%D8%B4%D8%A7%D8%B1%D9%8A%D8%B9) | [MMD](../trello-flowcharts/INTG-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/INTG-03/primary-workflow.svg) · [PNG](../trello-flowcharts/INTG-03/primary-workflow.png) | VER-02, SEC-02, COO-01 (future write operations only) |
| QA-01 | v0.2.0 | [#47](https://github.com/ameenalqershi/AgentRunAtlas/issues/47) | [Card](https://trello.com/c/pny9gciK/26-qa-01-%D8%AA%D8%A3%D9%87%D9%8A%D9%84-windows-linux-macos-%D9%88%D9%85%D8%B4%D9%83%D9%84%D8%A7%D8%AA-%D8%A7%D9%84%D9%85%D9%86%D8%A7%D9%81%D8%B3) | [MMD](../trello-flowcharts/QA-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/QA-01/primary-workflow.svg) · [PNG](../trello-flowcharts/QA-01/primary-workflow.png) | FND-02, ADP-01/02, FS-01, GIT-01 |
| QA-02 | v0.1.0 | [#48](https://github.com/ameenalqershi/AgentRunAtlas/issues/48) | [Card](https://trello.com/c/ikH6B3kx/34-qa-02-%D8%A7%D8%AE%D8%AA%D8%A8%D8%A7%D8%B1-vertical-slice-%D9%85%D8%AD%D9%84%D9%8A-%D9%85%D9%86-%D8%A7%D9%84%D8%B3%D8%AC%D9%84-%D8%A5%D9%84%D9%89-%D8%A7%D9%84%D9%88%D8%A7%D8%AC%D9%87%D8%A9) | [MMD](../trello-flowcharts/QA-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/QA-02/primary-workflow.svg) · [PNG](../trello-flowcharts/QA-02/primary-workflow.png) | CLI-01, WEB-01, ADP-01/02, EVT-01, FS-01 |
| QA-03 | v0.2.0 | [#49](https://github.com/ameenalqershi/AgentRunAtlas/issues/49) | [Card](https://trello.com/c/AIouljUf/35-qa-03-%D8%AE%D8%B7-%D8%A3%D8%B3%D8%A7%D8%B3-%D8%A7%D9%84%D8%A3%D8%AF%D8%A7%D8%A1-%D9%88%D8%A7%D9%84%D8%B0%D8%A7%D9%83%D8%B1%D8%A9-%D9%88%D8%A7%D9%84%D8%B6%D8%BA%D8%B7) | [MMD](../trello-flowcharts/QA-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/QA-03/primary-workflow.svg) · [PNG](../trello-flowcharts/QA-03/primary-workflow.png) | RES-02, MON-02, FS-01, EVT-01, API-01 |
| REL-01 | v0.1.0 | [#50](https://github.com/ameenalqershi/AgentRunAtlas/issues/50) | [Card](https://trello.com/c/KBPZxT3o/36-rel-01-%D8%AA%D8%A3%D9%87%D9%8A%D9%84-%D9%88%D9%86%D8%B4%D8%B1-local-preview-v010) | [MMD](../trello-flowcharts/REL-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/REL-01/primary-workflow.svg) · [PNG](../trello-flowcharts/REL-01/primary-workflow.png) | FND-01/02, CLI-01, QA-02, SEC-01, DOC-01 |
| REL-02 | v0.2.0 | [#51](https://github.com/ameenalqershi/AgentRunAtlas/issues/51) | [Card](https://trello.com/c/rjrOVBWc/37-rel-02-%D8%AA%D8%A3%D9%87%D9%8A%D9%84-%D8%A5%D8%B5%D8%AF%D8%A7%D8%B1-%D8%A7%D9%84%D8%AA%D9%83%D8%A7%D9%81%D8%A4-v020) | [MMD](../trello-flowcharts/REL-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/REL-02/primary-workflow.svg) · [PNG](../trello-flowcharts/REL-02/primary-workflow.png) | REL-01, PAR-01, QA-03, QA-01 |
| REL-03 | v0.3.0 | [#52](https://github.com/ameenalqershi/AgentRunAtlas/issues/52) | [Card](https://trello.com/c/P7shb40U/57-rel-03-%D8%AA%D8%A3%D9%87%D9%8A%D9%84-%D8%A7%D9%84%D8%A5%D8%B5%D8%AF%D8%A7%D8%B1-%D8%A7%D9%84%D9%85%D9%88%D8%B2%D8%B9-v030) | [MMD](../trello-flowcharts/REL-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/REL-03/primary-workflow.svg) · [PNG](../trello-flowcharts/REL-03/primary-workflow.png) | REL-02, DST-01/02/03, SEC-02 |
| REL-04 | v0.4.0 | [#53](https://github.com/ameenalqershi/AgentRunAtlas/issues/53) | [Card](https://trello.com/c/z17ZZzN2/58-rel-04-%D8%AA%D8%A3%D9%87%D9%8A%D9%84-%D8%A7%D9%84%D8%AA%D8%AD%D9%84%D9%8A%D9%84-%D8%A7%D9%84%D9%87%D9%86%D8%AF%D8%B3%D9%8A-%D9%88%D8%A7%D9%84%D8%A3%D8%AF%D9%84%D8%A9-v040) | [MMD](../trello-flowcharts/REL-04/primary-workflow.mmd) · [SVG](../trello-flowcharts/REL-04/primary-workflow.svg) · [PNG](../trello-flowcharts/REL-04/primary-workflow.png) | REL-03, INT-01/02/03, VER-01/02 |
| REL-05 | v0.5.0 | [#54](https://github.com/ameenalqershi/AgentRunAtlas/issues/54) | [Card](https://trello.com/c/oKrC4T57/59-rel-05-%D8%AA%D8%A3%D9%87%D9%8A%D9%84-%D8%A7%D9%84%D8%AA%D9%83%D8%A7%D9%85%D9%84%D8%A7%D8%AA-%D9%88%D8%A7%D9%84%D9%85%D9%88%D8%A8%D8%A7%D9%8A%D9%84-v050) | [MMD](../trello-flowcharts/REL-05/primary-workflow.mmd) · [SVG](../trello-flowcharts/REL-05/primary-workflow.svg) · [PNG](../trello-flowcharts/REL-05/primary-workflow.png) | REL-04, INTG-02/03, MOB-01/02 |
| REL-06 | v0.6.0 | [#55](https://github.com/ameenalqershi/AgentRunAtlas/issues/55) | [Card](https://trello.com/c/Q1fwqVlQ/60-rel-06-%D8%AA%D8%A3%D9%87%D9%8A%D9%84-%D8%AA%D9%86%D8%B3%D9%8A%D9%82-%D8%A7%D9%84%D9%88%D9%83%D9%84%D8%A7%D8%A1-v060) | [MMD](../trello-flowcharts/REL-06/primary-workflow.mmd) · [SVG](../trello-flowcharts/REL-06/primary-workflow.svg) · [PNG](../trello-flowcharts/REL-06/primary-workflow.png) | REL-05, COO-01/02/03 |
| REL-10 | v1.0.0 | [#56](https://github.com/ameenalqershi/AgentRunAtlas/issues/56) | [Card](https://trello.com/c/4Jy5bPIu/61-rel-10-%D8%A5%D8%B7%D9%84%D8%A7%D9%82-%D8%A7%D9%84%D9%85%D9%86%D8%B5%D8%A9-%D8%A7%D9%84%D9%85%D8%B3%D8%AA%D9%82%D8%B1%D8%A9-v100) | [MMD](../trello-flowcharts/REL-10/primary-workflow.mmd) · [SVG](../trello-flowcharts/REL-10/primary-workflow.svg) · [PNG](../trello-flowcharts/REL-10/primary-workflow.png) | REL-06, DSK-01, QA-03, DOC-02 |
| DOC-01 | v0.1.0 | [#57](https://github.com/ameenalqershi/AgentRunAtlas/issues/57) | [Card](https://trello.com/c/PU3rTfJR/38-doc-01-%D8%AF%D9%84%D9%8A%D9%84-%D8%A7%D9%84%D8%AA%D8%AB%D8%A8%D9%8A%D8%AA-%D9%88%D8%A7%D9%84%D8%AA%D8%B4%D8%BA%D9%8A%D9%84-%D8%A7%D9%84%D9%85%D8%AD%D9%84%D9%8A-%D9%88%D8%A7%D9%84%D8%AE%D8%B5%D9%88%D8%B5%D9%8A%D8%A9) | [MMD](../trello-flowcharts/DOC-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/DOC-01/primary-workflow.svg) · [PNG](../trello-flowcharts/DOC-01/primary-workflow.png) | CLI-01, SEC-01, WEB-01 |
| DOC-02 | v1.0.0 | [#58](https://github.com/ameenalqershi/AgentRunAtlas/issues/58) | [Card](https://trello.com/c/r1HbeHi0/62-doc-02-%D9%88%D8%AB%D8%A7%D8%A6%D9%82-%D8%A7%D9%84%D9%85%D8%B9%D9%85%D8%A7%D8%B1%D9%8A%D8%A9-%D9%88%D8%A7%D9%84%D8%AA%D8%B4%D8%BA%D9%8A%D9%84-%D9%88%D8%A7%D9%84%D8%A5%D8%AF%D8%A7%D8%B1%D8%A9-%D9%88%D8%A7%D9%84%D8%AA%D9%83%D8%A7%D9%85%D9%84%D8%A7%D8%AA) | [MMD](../trello-flowcharts/DOC-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/DOC-02/primary-workflow.svg) · [PNG](../trello-flowcharts/DOC-02/primary-workflow.png) | ARC-02, SEC-02, REL-03/04/05/06 |
| FUT-01 | Post-v1 | [#59](https://github.com/ameenalqershi/AgentRunAtlas/issues/59) | [Card](https://trello.com/c/xydOIcTh/63-fut-01-%D8%A8%D8%AD%D8%AB-%D9%85%D8%AD%D9%88%D9%84%D8%A7%D8%AA-%D8%A5%D8%B6%D8%A7%D9%81%D9%8A%D8%A9-%D9%88%D9%86%D9%82%D9%84-%D8%A7%D9%84%D8%B0%D8%A7%D9%83%D8%B1%D8%A9-%D8%A7%D9%84%D9%85%D8%B5%D8%B1%D8%AD-%D8%A8%D9%87) | [MMD](../trello-flowcharts/FUT-01/primary-workflow.mmd) · [SVG](../trello-flowcharts/FUT-01/primary-workflow.svg) · [PNG](../trello-flowcharts/FUT-01/primary-workflow.png) | ADP-03, VER-01, COO-02 |
| RES-01 | v0.1.0 | [#60](https://github.com/ameenalqershi/AgentRunAtlas/issues/60) | [Card](https://trello.com/c/jcHmtfvz/4-res-01-%D8%AA%D8%AB%D8%A8%D9%8A%D8%AA-agenttrail-%D9%88%D8%AA%D8%AD%D9%84%D9%8A%D9%84-%D8%A7%D9%84%D9%83%D9%88%D8%AF-%D9%88%D8%A7%D9%84%D9%85%D8%B9%D9%85%D8%A7%D8%B1%D9%8A%D8%A9) | [MMD](../trello-flowcharts/RES-01/reference-ingestion.mmd) · [SVG](../trello-flowcharts/RES-01/reference-ingestion.svg) · [PNG](../trello-flowcharts/RES-01/reference-ingestion.png) | ARC-01 |
| RES-02 | v0.1.0 | [#61](https://github.com/ameenalqershi/AgentRunAtlas/issues/61) | [Card](https://trello.com/c/dZ4oH5dw/5-res-02-%D8%AA%D8%B4%D8%BA%D9%8A%D9%84-%D8%A7%D9%84%D9%85%D9%86%D8%A7%D9%81%D8%B3-%D9%88%D8%A7%D8%AE%D8%AA%D8%A8%D8%A7%D8%B1%D8%A7%D8%AA-%D8%A7%D9%84%D8%A3%D8%B3%D8%A7%D8%B3) | [MMD](../trello-flowcharts/RES-02/primary-workflow.mmd) · [SVG](../trello-flowcharts/RES-02/primary-workflow.svg) · [PNG](../trello-flowcharts/RES-02/primary-workflow.png) | RES-01 |
| RES-04 | v0.1.0 | [#62](https://github.com/ameenalqershi/AgentRunAtlas/issues/62) | [Card](https://trello.com/c/iJueLjzi/7-res-04-%D9%85%D8%B5%D9%81%D9%88%D9%81%D8%A9-%D8%A7%D9%84%D8%AA%D9%83%D8%A7%D9%81%D8%A4-%D9%88%D8%AA%D9%81%D9%83%D9%8A%D9%83-backlog) | [MMD](../trello-flowcharts/RES-04/primary-workflow.mmd) · [SVG](../trello-flowcharts/RES-04/primary-workflow.svg) · [PNG](../trello-flowcharts/RES-04/primary-workflow.png) | RES-01, RES-02, RES-03 |
| RES-03 | v0.1.0 | [#63](https://github.com/ameenalqershi/AgentRunAtlas/issues/63) | [Card](https://trello.com/c/YI2tZMGw/6-res-03-%D8%AA%D8%AD%D9%84%D9%8A%D9%84-%D8%A7%D9%84%D8%B1%D8%AE%D8%B5%D8%A9-%D9%88%D8%A7%D9%84%D9%82%D8%B6%D8%A7%D9%8A%D8%A7-%D9%88%D8%AA%D8%B9%D8%A7%D8%B1%D8%B6-%D8%A7%D9%84%D8%A7%D8%B3%D9%85) | [MMD](../trello-flowcharts/RES-03/primary-workflow.mmd) · [SVG](../trello-flowcharts/RES-03/primary-workflow.svg) · [PNG](../trello-flowcharts/RES-03/primary-workflow.png) | RES-01 |
| FND-02 | v0.1.0 | [#64](https://github.com/ameenalqershi/AgentRunAtlas/issues/64) | [Card](https://trello.com/c/kOsUsb0M/9-fnd-02-%D8%A8%D9%8A%D8%A6%D8%A9-%D8%A7%D9%84%D8%A8%D9%86%D8%A7%D8%A1-%D9%88%D8%A7%D9%84%D8%A7%D8%AE%D8%AA%D8%A8%D8%A7%D8%B1-%D8%A7%D9%84%D8%A3%D9%88%D9%84%D9%8A%D8%A9) | [MMD](../trello-flowcharts/FND-02/sdk-qualification.mmd) · [SVG](../trello-flowcharts/FND-02/sdk-qualification.svg) · [PNG](../trello-flowcharts/FND-02/sdk-qualification.png) | FND-01, ARC-02 |

## Gate gaps and proposed resolutions

- REL-01: explicitly gate SEC-03 privacy/retention and RES-04 inventory baseline (not final parity).
- REL-02: explicitly gate ADP-04 and EVT-02; accept or formally defer every planned v0.2 capability.
- REL-05: proposed DSK-01 target v0.5 matches the vision; original card only places it after v0.2 and REL-10 directly requires it.
- INTG-03: read-only integration v0.5; write capability only after COO-01 and explicit authorization v0.6 or later.
- Each release requires acceptance evidence for its complete group and previous gate. FUT-01 is research, not a v1 blocker.
- Existing triplets and structural CI do not establish semantic correctness, all subflows, or implementation.

## Acceptance flow

```mermaid
flowchart TD
 T[Task + issue + scope] --> A[Analysis and design] --> B[Implementation and commit evidence] --> C[Required tests] --> D{Exact SHA CI and independent review pass?}
 D -->|No| E[Keep open and record blocker] --> A
 D -->|Yes| F[Authorized merge and main verification] --> G[Close issue and update Trello] --> H{All release gates satisfied?}
 H -->|No| T
 H -->|Yes| I[Release qualification]
```
