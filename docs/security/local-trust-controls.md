# SEC-01 — local trust controls, first implementation slice

> History of the first security increments. The current controls and their tests are in the [threat model](threat-model.md). Statements below about pending composition and platforms describe the state at that time.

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

## Second implementation slice

- PinnedSourceRoot: Linux x64/arm64 with openat2 and statx; no symlink/magic-link/mount traversal, no special-file I/O, single-link regular inode, reopen through trusted procfs and identity recheck. Retains root handle across rename. No fallback for missing kernel support or other OS. Windows junction preflight is tested separately; macOS and Windows native safe-open implementations are not qualified. Root provisioning, mount namespace/procfs integrity and source authorization remain owner responsibilities. Same-user malicious processes are not sandboxed by this component.
- LocalMetadataEndpoint: actual ASP.NET Core request handler, validates socket peer, Host, Origin and bearer grant, exact device/project/provider/generation, POST and JSON only; max 16 KiB, eight concurrent readers, five-second body deadline, bounded queue and explicit overload. Only immutable normalized metadata is queued, response has no payload, no-store/nosniff/CSP. HTTP 202 is admission, not durability. Repeated admission may occur until the storage idempotency boundary. The handler does not issue grants or bind a production host. API-01 must configure Kestrel limits, loopback and composition; MON-01 owns discovery and generation identity. No general UI rendering or arbitrary user-facing data is exposed.
- Linux local: 43 passed (Windows junction fixture filtered). Platform CI selects actual applicable fixtures explicitly. Real Kestrel loopback tests and synthetic hostile metadata included. No product release or independent security sign-off claimed.

Remaining gates: macOS/Windows safe-open implementation and race qualification, owner-only grant issuance and registry, production source/HTTP composition, integration with durable event receipt/replay and FS-01/UI security, independent review. No merge before prerequisite acceptance.

## Source capability and file identity hardening
The admission endpoint now requires SourceAccessGrant, which binds the token to exact device, project, provider and generation, rather than merely a project. A grant accidentally wired to an endpoint for a different source fails closed before reading its body. The pinned Linux open operation also returns the identity of the actual read handle (device/inode); rename and replacement are covered by real filesystem tests. This is not a durable generation algorithm: inode reuse across closed handles, truncation, authorization revocation, and per-source lease coordination remain MON-01 responsibilities.

Linux 45 security cases passed locally. On macOS/Windows the secure native open continues to fail closed; Windows junction preflight is not equivalent to safe native opening. The production host and source provisioning are not yet accepted. Independent review remains required.

## Windows candidate
WindowsPinnedRoot uses local NTFS only, opens a trusted drive-root path one component at a time using NtCreateFile RootDirectory and FILE_OPEN_REPARSE_POINT, validates each returned handle, denies directory delete sharing during traversal, and rejects reparse points, device handles, different volume identities and multiple hard links. File handles allow delete sharing to support rotation, and their volume serial/file index is returned (DeviceMajor is the Windows volume serial, DeviceMinor zero). Windows test creates a genuine junction and hard link and compares replacement identities. Linux compilation and 45 applicable tests passed; native Windows qualification requires the actual Windows CI result and independent review. macOS still fails closed; no claimed native implementation on that platform. Drive mappings and owner-approved root provisioning remain trusted configuration, not a sandbox against privileged local attackers. No production guarantee of NTFS rename ordering beyond tested and documented API contracts.

## Darwin candidate
On macOS 15.4+ x64/arm64 the new native opener pins an owner-approved canonical root, uses Darwin fstatat no-follow/beneath flags for the preliminary metadata lookup and openat with kernel no-symlink/beneath/unique-link flags for actual opening, then verifies regular-file type, device and inode. Nonblocking/no-controlling-terminal flags and pre-open type validation are defense in depth; a privileged attacker able to create device nodes or mutate mount configuration is not within the supported boundary. Older versions fail closed; no path-based fallback. Native fixture covers links, FIFO, hard links, traversal and replacement. Linux regression passed 45 applicable tests; Darwin qualification depends on real macOS CI. The caller still owns source-generation identity and authorized provisioning.

Platform contract references: Apple XNU bsd/sys/fcntl.h and bsd/sys/stat.h, bsd/vfs/vfs_vnops.c (https://github.com/apple-oss-distributions/xnu). No vendor code copied.

## Owner-invoked host composition

LocalIngressHost starts a real HTTP/1 Kestrel listener on an ephemeral IPv4 loopback port only, with bounded connections, headers, body size and timeouts; it clears configuration sources and log providers, disables forwarded headers, and exposes only /ingest. The owner supplies a source-specific grant; there is no public grant issuance or command endpoint. The endpoint rejects caller-asserted host timestamps and observed/inferred evidence; external input remains reported or unknown. HTTP 202 is still admission, not a durable receipt. API-01 owns wider product composition and authorization UI. Two additional tests passed on Linux (47 applicable cases total): real host route/loopback/header checks and refusal of untrusted observation claims. Cross-platform qualification follows exact-SHA CI.
