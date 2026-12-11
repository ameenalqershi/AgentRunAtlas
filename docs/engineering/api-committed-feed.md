# API-01 — committed feed first slice

Base: provisional EVT-01 40c76e4. No MON-02, storage, shared solution or prior workflow edits.

The owner supplies one immutable source scope and a separate expiring read grant. The host binds only ephemeral IPv4 loopback, ignores forwarded headers, rejects foreign origins and URL credentials, and exposes GET /snapshot and SignalR /live. Snapshot pagination pins a committed byte watermark; offsets include rejected ranges. Subscribe resumes at the client's last applied boundary, reads committed rows only, and fails explicitly on an invalid checkpoint. Stream slots, page count, transport buffers and send deadlines are bounded. Cancellation releases stream slots. Use header credentials; browser clients must use long polling rather than URL credentials. No public listener or command endpoint.

Four local tests: snapshot/new commit race, scoped HTTP authorization, real WebSocket disconnect/resume, invalid checkpoint. Reproduce with locked restore and dotnet test on the dedicated test project. Pending: explicit slow-client stress/expiry tests, browser long-poll integration, product-wide multi-source composition and independent review. The snapshot is a paged committed source history, not a complete aggregate projection of the whole project. No completion or merge claim.
