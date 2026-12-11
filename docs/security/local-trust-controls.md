# SEC-01 — local trust controls, first implementation slice

Base: DOM-01 062097e6086c2daf953855ada4536b30d7cf332e. Independent branch; no MON-02 changes.

| Control | Implementation and owner | Current evidence / remaining risk |
|---|---|---|
| Actual peer, exact Host and same Origin | LocalRequestPolicy, Security/API-01 | Unit fixtures. Host must bind loopback, reject duplicate raw headers, avoid untrusted forwarded headers and enforce a grant independently. HTTP integration pending. |
| Least privilege grant | ScopedGrant, Security/API-01/ADP-03 | Random 256-bit bearer, digest only, fixed-time comparison, exact project and capability, expiration and revocation. Owner-only issuance, bounded registry, secure distribution, trusted clock and HTTP enforcement pending. Bearer grants may be replayed while valid; event idempotency is separate. Revocation does not cancel an already authorized operation. |
| Source path preflight | SourcePathPreflight, Security/MON-01 | Reject ambiguous relative paths, devices, traversal, missing entries and reparse points. This is NOT safe file opening: mutable ancestors, hard links, special files, mount changes and check/open races require handle-level identity/type enforcement. Root must be trusted/pinned externally. Windows junction coverage pending. |
| Metadata-only storage, XSS, queue bounds, replay | DOM-01, EVT-01, API-01, SEC-03 | Integration and adversarial tests pending. No raw provider payload persistence or public listener authorized. |

Reference comparison: sodiumsun/agenttrail at 3785d4ea62ca58b9ded853b2e4c3b99f12c02c97 implements local Host/Origin checks and a daemon action token in bin/agenttrail.mjs. This independent implementation adds an explicit socket peer check and scoped expiring grants; comparative product superiority is not established.

Reproduce:
```sh
dotnet restore tests/security/AgentRunAtlas.Security.Tests/AgentRunAtlas.Security.Tests.csproj --locked-mode
dotnet test tests/security/AgentRunAtlas.Security.Tests/AgentRunAtlas.Security.Tests.csproj -c Release --no-restore
```
On Windows use filter Platform!=UnixSymlinks; the Unix symlink fixture is deliberately excluded, not counted as passing. The separate security workflow avoids editing the shared solution or existing workflows while MON-02 is active. Merge only after prerequisite acceptance, CI and independent security review. No acceptance checklist closed.
