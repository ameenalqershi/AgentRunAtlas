# GitHub

Atlas can read checks and reviews for one commit and store them as verified [evidence](../operations/coordination.md).

```sh
export ATLAS_GITHUB_TOKEN=…        # or GITHUB_TOKEN, or GH_TOKEN
agentrunatlas evidence sync --repo owner/name [--commit SHA]
```

A public repository needs no token. For a private one, use a token for that repository that can read its checks, contents and pull requests. Atlas reads the token from the environment, sends it only to `api.github.com`, and never stores or prints it. The command sends only `GET` requests and runs only when you start it.

- Only results for the exact commit count. A skipped or neutral check is stored as `unknown`, not as passed.
- A review counts as independent when its author differs from the pull request's author.
- A pull request belongs to a task when its title, branch or text contains the identifier of a known task as a whole word. Others are reported as unmapped and are not guessed.
- Failures have stable codes: `credential-rejected`, `not-permitted`, `rate-limited`, `not-found`, `connector-failed`.

Writing is separate. `github.issue-comment` is a [controlled action](../operations/coordination.md#controlled-actions): it is refused until you allow it, and each comment needs your approval in a terminal.

The tests answer with recorded shapes of the public API and never contact GitHub.
