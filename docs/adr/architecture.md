# ADR-002 — Local modular monolith
Status: proposed implementation decision, not owner-approved change of project scope.
Use .NET 10, local SQLite, ASP.NET Core + SignalR, React/TypeScript. Domain and Application define core types and ports, adapters implement ports; Host is composition root. Prefer one local process for v0.1; future Node/Hub split preserves normalized contracts. Alternatives: premature microservices (operational overhead); unbounded JSON state (weak atomicity); direct UI DB access (boundary violation).
Consequences: transaction-backed event/checkpoint consistency, platform tests and schema migrations required. No mandatory PostgreSQL or paid AI services for local preview.
