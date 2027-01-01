# Herdr and other terminals

`agentrunatlas panel` prints a short status of one project. `--follow` repeats it when it changes, and `--json` prints the versioned feed.

Inside a [Herdr](https://herdr.dev) pane, `--herdr` also publishes the headline as pane metadata under the name `atlas`:

```sh
agentrunatlas panel --project my-app --follow --herdr
```

It runs `herdr pane report-metadata` for the pane that Herdr names in `HERDR_PANE_ID`. The value expires by itself when the command stops. The pane belongs to the project that you name, and Atlas never guesses a project from the focused window. It calls Herdr less often after a failure. See [integrations/herdr](../../integrations/herdr/README.md) for a layout.

## Panel feed, version 1

`GET /api/v1/projects/PROJECT/panel` and `panel --json` return the same document: `schema`, `projectId`, `projectName`, `sequence`, `generatedAt`, `headline`, `tone`, up to 12 `sessions` and a few `rows`. A reader ignores a document with a lower `sequence` than the last one for the same project, and refuses a `schema` that it does not know. When no host runs, the command prints `{"schema":1,"projectId":"…","offline":true}`.

This was tested with a stand-in for the `herdr` command, against Herdr's published interface. It was not tested in a running Herdr.
