# Roadmap — proposed release gates
No milestone is released. The features of v0.1 to v0.6 are implemented, and their gates wait for independent review. [Current state](docs/engineering/implementation-checkpoint.md)
| Version | Scope | Gate |
|---|---|---|
| v0.1.0 | Local preview | REL-01 |
| v0.2.0 | Reference parity | REL-02 |
| v0.3.0 | Distributed monitoring | REL-03 |
| v0.4.0 | Engineering intelligence and evidence | REL-04 |
| v0.5.0 | Integrations, desktop and mobile | REL-05 |
| v0.6.0 | Authorized coordination | REL-06 |
| v1.0.0 | Stable platform | REL-10 |
See [product vision](docs/product-vision.md) and [quality gates](docs/engineering/quality-gates.md). Release only after exact-SHA evidence, required tests and independent review.

## Task coverage and acceptance gates

[Master plan and full 63-task traceability](docs/engineering/master-plan.md) is the planning baseline. Counts include the release gate itself. All tasks remain subject to acceptance; no release is represented as shipped.

| Version | Tasks | Gate |
|---|---:|---|
| v0.1.0 | 24 | [REL-01](https://github.com/ameenalqershi/AgentRunAtlas/issues/50) |
| v0.2.0 | 15 | [REL-02](https://github.com/ameenalqershi/AgentRunAtlas/issues/51) |
| v0.3.0 | 5 | [REL-03](https://github.com/ameenalqershi/AgentRunAtlas/issues/52) |
| v0.4.0 | 6 | [REL-04](https://github.com/ameenalqershi/AgentRunAtlas/issues/53) |
| v0.5.0 | 6 | [REL-05](https://github.com/ameenalqershi/AgentRunAtlas/issues/54) |
| v0.6.0 | 4 | [REL-06](https://github.com/ameenalqershi/AgentRunAtlas/issues/55) |
| v1.0.0 | 2 | [REL-10](https://github.com/ameenalqershi/AgentRunAtlas/issues/56) |
| Post-v1 research | 1 | [FUT-01](https://github.com/ameenalqershi/AgentRunAtlas/issues/59) |

The desktop window is part of v0.5. Atlas has no native mobile application; see [ADR-003](docs/adr/003-desktop-mobile-alerts.md). Writes through an integration exist only as approved single actions of v0.6.
