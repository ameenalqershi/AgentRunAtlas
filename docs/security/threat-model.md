# SEC-01 — Local threat model (draft)
Assets: project paths, source metadata, session events, CI receipts, local DB, credentials, consent records, project scope.
Actors: authorized owner, local process, untrusted provider log/hook, browser origin, external connector, potentially compromised agent. Local access alone is not authorization.
| Threat | Control | Acceptance evidence |
|---|---|---|
| Symlink or path traversal | normalize + resolve approved root; reject escaping paths; bounded enumeration; no arbitrary file content endpoint | traversal and symlink fixtures |
| Spoofed agent or event replay | authenticated ingress, source-scoped ID, stable dedupe and explicit provenance | unauthorized/replay/duplicate tests |
| Secret leakage | allowlisted normalized fields before DB/UI/export; sanitized diagnostics; reject unsafe raw payload | synthetic secret markers absent in store/API/log |
| XSS/HTML injection | escaped text, safe URL handling, CSP, no raw HTML from provider logs | hostile strings in UI and API |
| Resource exhaustion | bounded bytes/queues, ignored directories before watcher registration, rate limits and reconciliation | large fixture, overflow/recovery, slow client |
| Stale/incorrect state | durable cursor and evidence provenance; unknown/partial vs complete; transactional projection | crash/restart, out-of-order, gap |
| Unauthorized control | read-only watch, explicit approvals for init/control, separate restricted interfaces | denied mutation, invalid scope, expired approval |
| Network exposure | loopback binding; Host/Origin validation and scoped auth; no public endpoint by default | foreign origin and remote bind tests |
This is a design threat register, not a completed security audit. Distributed trust model belongs to SEC-02.

## Implementation ownership and evidence
See [local trust controls](local-trust-controls.md) for implementation and residual risks. Security owns local admission and source opening primitives; MON-01 owns authorized root provisioning and source identity; API-01 owns production binding and credential issuance; EVT-01 owns durable replay and transaction; FS-01 owns filtered watch reconciliation; SEC-03 and WEB-01 own downstream privacy/rendering. An HTTP admission response must never be presented as a durable receipt. Unsupported native safe-open platforms fail closed, not by falling back to path preflight. Independent review and platform qualification remain mandatory.
