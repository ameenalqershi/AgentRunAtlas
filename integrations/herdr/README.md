# Herdr

Run the panel in a small pane beside the agent:

```sh
agentrunatlas panel --project my-app --follow --interval 2 --herdr
```

The pane shows each session's status. Its metadata value `atlas` holds the headline, for example `2 sessions active`, so Herdr can show it where you display pane metadata. The feed and its limits are described in [docs/integrations/herdr.md](../../docs/integrations/herdr.md).
