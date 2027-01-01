# ADR-003 — Desktop window, phone access and alerts
Status: implemented, awaiting the owner's review.

**Desktop.** One small program shows the existing web application in the system's web view through Photino.NET (Apache-2.0). It adds no interface of its own and no bridge from the page to the program. Alternatives: Electron ships a browser with each release and needs a second runtime. .NET MAUI has no supported Linux target. Two native interfaces would repeat every view.

**Phone.** The web application is responsive and installable. A native application would need store accounts, signing identities and devices that this project does not have, and v0.5 asks only for read-only monitoring. Atlas makes no claim about a native application. `apps/mobile` does not exist for this reason.

**Alerts.** The open page computes alerts from the status that it already reads, so there is no separate notification service and no push server that would learn about a project. The cost is that nothing arrives while the page and the installed application are closed.

Consequence: a request for background delivery or a store application needs a new decision about a relay and its privacy.
