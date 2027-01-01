# Contributing
1. Select or discuss a task with stable ID and acceptance criteria.
2. Branch from the current main revision; do not overwrite unrelated work.
3. Implement a coherent change with reproducible tests and documentation.
4. Submit a PR identifying the task, evidence, limitations and exact revision.
5. Obtain independent review and pass all required checks before an authorized merge.
The [quality gates](docs/engineering/quality-gates.md) define completion. Do not submit secrets, private logs or third-party material without compatible licensing and provenance.

## Checks

```sh
(cd apps/web && npm ci && npm test && npm run build)
dotnet test AgentRunAtlas.slnx -c Release
dotnet format whitespace AgentRunAtlas.slnx --verify-no-changes
dotnet run --project tooling/AgentRunAtlas.FoundationValidator -- --self-test .
(cd tests/e2e && npm ci && npx playwright install chromium && npm test)   # needs a Release build of the command
```

Package versions are in `Directory.Packages.props`. After a change, run `dotnet restore AgentRunAtlas.slnx --force-evaluate` and commit the lock files.
