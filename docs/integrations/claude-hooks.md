# Claude Code hooks

Hooks are optional. Atlas reads Claude Code's transcripts without them. Hooks add two facts that a transcript does not show in time: that a session ended, and that the agent waits for a person.

```sh
agentrunatlas hooks install claude            # shows the change
agentrunatlas hooks install claude --apply    # writes it
agentrunatlas hooks uninstall claude --apply
```

The command edits the project's `.claude/settings.local.json`. It adds or removes only its own entries and keeps every other setting. It stops without a change when the file is not valid JSON.

The registered events are `SessionStart`, `SessionEnd`, `PreToolUse`, `PostToolUse`, `PostToolUseFailure` and `Notification`. Each runs `agentrunatlas hook claude`, which keeps the tool's name, the identity of the call and the written file, and discards the rest of the payload. It prints nothing and always lets the agent continue. Hook and transcript describe the same call with one identity, so nothing is counted twice.
