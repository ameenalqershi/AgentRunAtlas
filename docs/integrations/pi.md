# pi

[The extension](../../integrations/pi/index.ts) reports pi's lifecycle and tool events as [generic events](generic-events.md).

```sh
agentrunatlas projects add . --logs none
pi install /path/to/AgentRunAtlas/integrations/pi
```

It sends the kind of event, the tool's name, the path of a written file, and opaque identifiers. It never sends prompts, answers, arguments, output or file contents. It starts one `agentrunatlas emit --stream` process for a session. When the command is missing, the project is not approved or the queue is full, it stops reporting and pi continues. Set `ATLAS_COMMAND` to the full path when the program is not on `PATH`.

Its tests use a stand-in for pi's extension interface and the real Atlas program: `cd integrations/pi && npm test`. It was not tested inside a pi release.
