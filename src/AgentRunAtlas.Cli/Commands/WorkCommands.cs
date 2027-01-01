using System.Security.Cryptography;
using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Coordination;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.Insights;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Integrations.GitHub;
using AgentRunAtlas.Mcp;
using AgentRunAtlas.Verification;
using AgentRunAtlas.Verification.Checks;

namespace AgentRunAtlas.Cli;

public sealed partial class AtlasCli
{
    /// <summary>Lets a test replace the connection to GitHub.</summary>
    internal Func<string, GitHubClient> ConnectGitHub { get; init; } = repository => new(repository, GitHubClient.EnvironmentToken());

    private async Task<int> EvidenceAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Required("action: list, add, sync, gate, policy or verify");
        var state = State();
        var project = Project(state, arguments.Option("project"));
        using var ledger = ProjectStores.Evidence(state, project.Id, runtime.Clock);
        var (commit, task, json) = (arguments.Option("commit"), arguments.Option("task"), arguments.Flag("json"));
        switch (action)
        {
            case "list":
                var limit = arguments.Number("limit", 1, EvidenceLedger.MaxPage) ?? 50;
                arguments.Finish();
                var page = InsightMapper.Evidence(ledger, commit, task, long.MaxValue, limit);
                if (json)
                    await WriteJsonAsync(page);
                else if (!page.Intact)
                    await error.WriteLineAsync($"The evidence ledger is damaged at receipt {page.FirstBadSequence}. Nothing in it can be trusted.");
                else
                    foreach (var item in page.Items)
                        await output.WriteLineAsync($"{item.Sequence,5}  {item.Provenance,-8} {item.State,-7} {item.Kind,-8} {item.Commit[..10]}  {item.Subject}{(item.TaskId is null ? "" : $"  [{item.TaskId}]")}  {item.Source}");
                return page.Intact ? ExitCode.Success : ExitCode.Failure;
            case "add":
                return await AddEvidenceAsync(state, project, ledger, arguments, commit, task, json, cancellationToken);
            case "sync":
                var repository = arguments.RequiredOption("repo");
                arguments.Finish();
                return await SyncEvidenceAsync(state, project, ledger, repository, await CommitAsync(state, project, commit, cancellationToken), json, cancellationToken);
            case "gate":
                arguments.Finish();
                var target = await CommitAsync(state, project, commit, cancellationToken);
                if (!ledger.Verify().Intact)
                    throw new AtlasException("evidence-damaged", "The evidence ledger is damaged, so nothing can be accepted.");
                var gate = AcceptanceGate.Evaluate(ProjectStores.Policy(state, project.Id), target, task, ProjectStores.ForCommit(ledger, target));
                if (json)
                    await WriteJsonAsync(InsightMapper.Gate(gate));
                else
                {
                    await output.WriteLineAsync($"{gate.Outcome.ToString().ToUpperInvariant()}  {target[..12]}{(task is null ? "" : "  " + task)}");
                    foreach (var finding in gate.Findings)
                        await output.WriteLineAsync($"  {finding.Effect.ToString().ToLowerInvariant(),-9} {finding.Code}: {finding.Subject}{(finding.Receipt is null ? "" : $" (receipt {finding.Receipt})")}");
                }
                return gate.Outcome switch { GateOutcome.Qualified => ExitCode.Success, GateOutcome.Pending => ExitCode.Failure, _ => ExitCode.Rejected };
            case "policy":
                var (checks, artifacts, noReview, reset) = (arguments.All("check"), arguments.All("artifact"), arguments.Flag("no-review"), arguments.Flag("reset"));
                arguments.Finish();
                if (checks.Count + artifacts.Count > 0 || noReview || reset)
                    ProjectStores.SavePolicy(state, project.Id, reset ? AcceptancePolicy.Default : new(checks, artifacts, !noReview));
                var policy = ProjectStores.Policy(state, project.Id);
                if (json)
                    await WriteJsonAsync(policy);
                else
                    await output.WriteLineAsync($"Checks: {(policy.RequiredChecks.Count == 0 ? "at least one verified check" : string.Join(", ", policy.RequiredChecks))}\nArtifacts: {(policy.RequiredArtifacts.Count == 0 ? "none" : string.Join(", ", policy.RequiredArtifacts))}\nIndependent review: {(policy.RequireIndependentReview ? "required" : "not required")}");
                return ExitCode.Success;
            case "verify":
                arguments.Finish();
                var check = ledger.Verify();
                await (json ? WriteJsonAsync(check) : output.WriteLineAsync(check.Intact ? $"Intact: {check.Receipts} receipt(s)." : $"DAMAGED at receipt {check.FirstBadSequence}."));
                return check.Intact ? ExitCode.Success : ExitCode.Rejected;
            default:
                throw new UsageException($"Unknown evidence action: {action}");
        }
    }

    private async Task<int> AddEvidenceAsync(AtlasState state, ProjectRegistration project, EvidenceLedger ledger, Arguments arguments, string? commit, string? task, bool json, CancellationToken cancellationToken)
    {
        var (kindText, stateText, subject, file, source, reference) = (arguments.Option("kind"), arguments.Option("state"), arguments.RequiredOption("subject"), arguments.Option("file"), arguments.Option("source") ?? "cli", arguments.Option("reference"));
        var attempt = arguments.Number("attempt", 1, 100_000) ?? 1;
        arguments.Finish();
        var kind = file is not null ? EvidenceKind.Artifact : Enum.TryParse<EvidenceKind>(kindText ?? "claim", true, out var k) && k != EvidenceKind.Artifact ? k : throw new UsageException("Use --kind check, review or claim, or --file PATH for an artifact.");
        var outcome = Enum.TryParse<EvidenceState>(stateText ?? "passed", true, out var s) ? s : throw new UsageException("Use --state passed, failed, pending or unknown.");
        string? digest = null;
        if (file is not null)
        {
            await using var stream = new FileStream(Path.GetFullPath(file), FileMode.Open, FileAccess.Read, FileShare.Read);
            digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        }
        var sha = await CommitAsync(state, project, commit, cancellationToken);
        // Whoever runs this command only reports. Atlas observed nothing except the digest of a file.
        var draft = new EvidenceDraft(kind, outcome, file is null ? EvidenceProvenance.Reported : EvidenceProvenance.Observed, sha, source, reference ?? digest ?? $"{subject}:{attempt}", subject, task, attempt, ArtifactSha256: digest);
        try
        {
            var (result, receipt) = ledger.Record(draft);
            await TouchAsync(state, project, cancellationToken);
            await (json ? WriteJsonAsync(InsightMapper.Evidence(receipt)) : output.WriteLineAsync($"{(result == RecordResult.Duplicate ? "Already recorded" : "Recorded")} as receipt {receipt.Sequence} ({receipt.Evidence.Provenance.ToString().ToLowerInvariant()})."));
            return ExitCode.Success;
        }
        catch (ArgumentException ex) { throw new AtlasException("evidence-invalid", ex.Message, ex); }
        catch (EvidenceConflictException ex) { throw new AtlasException("evidence-conflict", ex.Message + " Use --attempt for a repeated run.", ex); }
    }

    private async Task<int> SyncEvidenceAsync(AtlasState state, ProjectRegistration project, EvidenceLedger ledger, string repository, string commit, bool json, CancellationToken cancellationToken)
    {
        try
        {
            using var github = ConnectGitHub(repository);
            var evidence = await new GitHubEvidenceReader(github).ReadAsync(commit, await TaskIdsAsync(state, project, cancellationToken), cancellationToken);
            int added = 0, known = 0, refused = 0;
            foreach (var draft in evidence.Drafts)
                try
                {
                    if (ledger.Record(draft).Result == RecordResult.Recorded)
                        added++;
                    else
                        known++;
                }
                catch (EvidenceConflictException) { refused++; }
            await TouchAsync(state, project, cancellationToken);
            if (json)
                await WriteJsonAsync(new { commit, added, known, refused, evidence.Pulls, evidence.UnmappedPulls, evidence.Complete });
            else
                await output.WriteLineAsync($"{commit[..12]}: {added} new, {known} already recorded{(refused == 0 ? "" : $", {refused} contradict a recorded fact and were not stored")}.{(evidence.UnmappedPulls.Count == 0 ? "" : $" Pull requests without a known task: {string.Join(", ", evidence.UnmappedPulls.Select(p => "#" + p))}.")}{(evidence.Complete ? "" : " The list was too long to read completely.")}");
            return refused == 0 ? ExitCode.Success : ExitCode.Failure;
        }
        catch (ConnectorException ex)
        { throw new AtlasException(ex.Code, ex.Message + (ex.RetryAfter is { } wait ? $" Try again in {Math.Ceiling(wait.TotalMinutes):0} minute(s)." : ""), ex); }
    }

    /// <summary>A complete commit, or the project's current one.</summary>
    private static async Task<string> CommitAsync(AtlasState state, ProjectRegistration project, string? commit, CancellationToken cancellationToken)
    {
        if (commit is not null)
            return commit.Length is 40 or 64 && commit.All(char.IsAsciiHexDigitLower) ? commit : throw new UsageException("Use the complete commit identifier (`git rev-parse HEAD`).");
        var git = LocalRuntime.FindOnPath(OperatingSystem.IsWindows() ? "git.exe" : "git") ?? throw new AtlasException("git-not-found", "Git was not found. Use --commit.");
        try
        { return (await new Git.ReadOnlyGit(git).DiscoverAsync(project.Root, project.Id, state.CopyOwnerKey(), cancellationToken)).Head ?? throw new AtlasException("no-commit", "The project has no commit yet."); }
        catch (Git.GitDiscoveryException ex) { throw new AtlasException("git-unavailable", "The current commit cannot be read. Use --commit. " + ex.Message, ex); }
    }

    private static async Task<IReadOnlyCollection<string>> TaskIdsAsync(AtlasState state, ProjectRegistration project, CancellationToken cancellationToken)
    {
        var ids = ProjectStores.Coordination(state, project.Id, TimeProvider.System).Tasks().Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var plan = Path.Combine(project.Root, "PLAN.md");
        if (File.Exists(plan) && new FileInfo(plan).Length <= 1024 * 1024)
            foreach (var task in Planning.PlanParser.Parse(await File.ReadAllBytesAsync(plan, cancellationToken)).Document?.Components.SelectMany(c => c.Tasks) ?? [])
                ids.Add(task.Id);
        return ids;
    }
    private static async Task TouchAsync(AtlasState state, ProjectRegistration project, CancellationToken cancellationToken)
    {
        using var client = HostClient.TryConnect(state);
        if (client is not null)
            await client.PostAsync("/control/changed?project=" + project.Id.ToString("D"), null, cancellationToken);
    }

    private async Task<int> TasksAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Next() ?? "list";
        var state = State();
        var project = Project(state, arguments.Option("project"));
        var store = ProjectStores.Coordination(state, project.Id, runtime.Clock);
        var json = arguments.Flag("json");
        try
        {
            switch (action)
            {
                case "list":
                    arguments.Finish();
                    var all = InsightMapper.Coordination(store);
                    if (json)
                        await WriteJsonAsync(new { all.Tasks, all.Handoffs });
                    else if (all.Tasks.Count == 0)
                        await output.WriteLineAsync("No task yet. Add one with `agentrunatlas tasks add ID --title TEXT --scope PATTERN`.");
                    else
                        foreach (var t in all.Tasks)
                            await output.WriteLineAsync($"{t.Id}  {t.State}, revision {t.Revision}{(t.Lease is null ? "" : $", held by {t.Lease.Agent} until {t.Lease.ExpiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}")}\n    {t.Title}\n    scope: {string.Join(' ', t.Scope)}");
                    return ExitCode.Success;
                case "audit":
                    var count = arguments.Number("limit", 1, 10_000) ?? 50;
                    arguments.Finish();
                    var audit = store.ReadAudit(count);
                    if (json)
                        await WriteJsonAsync(audit);
                    else
                        foreach (var entry in audit.Entries)
                            await output.WriteLineAsync($"{entry.Sequence,5}  {entry.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {entry.Event,-18} {entry.Subject}  {entry.Actor}  {entry.Detail}");
                    if (!audit.Intact)
                        await error.WriteLineAsync("The audit record is damaged.");
                    return audit.Intact ? ExitCode.Success : ExitCode.Rejected;
                case "add":
                    return await DoneAsync(store.Add(arguments.Required("ID"), arguments.RequiredOption("title"), arguments.All("scope")));
                case "update":
                    var scope = arguments.All("scope");
                    return await DoneAsync(store.Update(arguments.Required("ID"), Revision() ?? throw new UsageException("Missing --revision: the revision that you read."), arguments.Option("title"), scope.Count == 0 ? null : scope));
                case "cancel":
                    return await DoneAsync(store.Close(arguments.Required("ID"), Revision() ?? throw new UsageException("Missing --revision: the revision that you read."), TaskState.Cancelled, "owner"));
                case "claim":
                    return await GrantedAsync(store.Claim(arguments.Required("ID"), arguments.RequiredOption("agent"), Minutes(), Revision()));
                case "renew":
                    return await DoneAsync(store.Renew(arguments.Required("ID"), Lease(), Minutes()));
                case "release":
                    return await DoneAsync(store.Release(arguments.Required("ID"), Lease()));
                case "check-scope":
                    var (id, lease, paths) = (arguments.Required("ID"), Lease(), new List<string>());
                    while (arguments.Next() is { } path)
                        paths.Add(path);
                    arguments.Finish();
                    var outside = store.OutsideScope(id, lease, paths);
                    await TouchAsync(state, project, cancellationToken);
                    await (json ? WriteJsonAsync(new { allowed = outside.Count == 0, outside }) : output.WriteLineAsync(outside.Count == 0 ? "Every path is in scope." : "Outside the scope:\n  " + string.Join("\n  ", outside)));
                    return outside.Count == 0 ? ExitCode.Success : ExitCode.Rejected;
                case "handoff":
                    var (task, token, receipts) = (arguments.Required("ID"), Lease(), arguments.All("receipt").Select(r => long.TryParse(r, out var n) ? n : throw new UsageException("--receipt is the number of an evidence receipt.")).ToArray());
                    var (blockers, next, commit) = (arguments.All("blocker"), arguments.RequiredOption("next"), arguments.Option("commit"));
                    arguments.Finish();
                    var offer = store.Offer(task, token, await CommitAsync(state, project, commit, cancellationToken), receipts, blockers, next);
                    await TouchAsync(state, project, cancellationToken);
                    await (json ? WriteJsonAsync(InsightMapper.Handoff(offer)) : output.WriteLineAsync($"Handoff {offer.Id} is offered for {task} at {offer.Content.Commit[..12]}."));
                    return ExitCode.Success;
                case "accept":
                    var (handoff, agent, at, minutes) = (arguments.Required("HANDOFF"), arguments.RequiredOption("agent"), arguments.Option("commit"), Minutes());
                    arguments.Finish();
                    using (var ledger = ProjectStores.Evidence(state, project.Id, runtime.Clock))
                    {
                        var known = Enumerable.Range(1, (int)ledger.Verify().Receipts).Select(n => (long)n).ToHashSet();
                        return await GrantedAsync(store.Accept(handoff, agent, await CommitAsync(state, project, at, cancellationToken), minutes, known).Lease, finished: true);
                    }
                default:
                    throw new UsageException($"Unknown tasks action: {action}");
            }
        }
        catch (CoordinationException ex)
        {
            await error.WriteLineAsync($"{ex.Message} [{ex.Code}]");
            return ExitCode.Rejected;
        }

        string Lease() => arguments.Option("lease") ?? Environment.GetEnvironmentVariable("ATLAS_LEASE") ?? throw new UsageException("Missing --lease: the token that `agentrunatlas tasks claim` printed.");
        TimeSpan Minutes() => TimeSpan.FromMinutes(arguments.Number("minutes", 1, 720) ?? 60);
        long? Revision() => arguments.Number("revision", 1, int.MaxValue);
        async Task<int> DoneAsync(CoordinatedTask task)
        {
            arguments.Finish();
            await TouchAsync(state, project, cancellationToken);
            await (json ? WriteJsonAsync(InsightMapper.Task(task)) : output.WriteLineAsync($"{task.Id}: {task.State.ToString().ToLowerInvariant()}, revision {task.Revision}{(task.Lease is null ? "" : $", held by {task.Lease.Agent} until {task.Lease.ExpiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}")}."));
            return ExitCode.Success;
        }
        async Task<int> GrantedAsync(LeaseGrant grant, bool finished = false)
        {
            if (!finished)
                arguments.Finish();
            await TouchAsync(state, project, cancellationToken);
            await (json ? WriteJsonAsync(new { task = InsightMapper.Task(grant.Task), lease = grant.Token }) : output.WriteLineAsync($"{grant.Task.Lease!.Agent} holds {grant.Task.Id} until {grant.Task.Lease.ExpiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}.\n  scope  {string.Join(' ', grant.Task.Scope)}\n  lease  {grant.Token}\nKeep the lease token; it is shown once."));
            return ExitCode.Success;
        }
    }

    private async Task<int> ActionsAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Next() ?? "list";
        var state = State();
        var project = Project(state, arguments.Option("project"));
        var store = ProjectStores.Coordination(state, project.Id, runtime.Clock);
        using var ledger = ProjectStores.Evidence(state, project.Id, runtime.Clock);
        var gate = ProjectStores.Actions(state, project.Id, store, ledger, ConnectGitHub);
        var json = arguments.Flag("json");
        try
        {
            ActionProposal result;
            switch (action)
            {
                case "list":
                    arguments.Finish();
                    var (allowed, proposals) = (store.AllowedActions(), store.Proposals().Select(InsightMapper.Proposal).ToArray());
                    if (json)
                        await WriteJsonAsync(new { kinds = gate.Kinds, allowed, proposals });
                    else
                    {
                        await output.WriteLineAsync($"Allowed kinds: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}. Available: {string.Join(", ", gate.Kinds)}.");
                        foreach (var p in proposals)
                            await output.WriteLineAsync($"{p.Id[..8]}  {p.State,-9} {p.Kind} {p.Target}\n          {p.Preview}{(p.Result is null ? "" : "\n          " + p.Result)}");
                    }
                    return ExitCode.Success;
                case "allow" or "disallow":
                    var kind = arguments.Required("KIND");
                    arguments.Finish();
                    if (!gate.Kinds.Contains(kind))
                        throw new UsageException($"Unknown kind. Available: {string.Join(", ", gate.Kinds)}.");
                    if (action == "allow")
                        await RequirePersonAsync($"Permit agents to propose {kind} in {project.Name}? Each action still needs your approval.", "allow");
                    store.Allow(kind, action == "allow");
                    await output.WriteLineAsync(action == "allow" ? $"{kind} can be proposed. Each action still needs approval." : $"{kind} is refused from now on.");
                    return ExitCode.Success;
                case "propose":
                    var (type, task, token, target, reason) = (arguments.Required("KIND"), arguments.RequiredOption("task"), arguments.Option("lease") ?? Environment.GetEnvironmentVariable("ATLAS_LEASE") ?? throw new UsageException("Missing --lease."),
                        arguments.Option("target"), arguments.RequiredOption("reason"));
                    var parameters = arguments.All("set").Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p.Length == 2 ? p[1] : throw new UsageException("Use --set NAME=VALUE."), StringComparer.Ordinal);
                    arguments.Finish();
                    result = await gate.ProposeAsync(task, token, new(type, target ?? task, parameters), reason, cancellationToken);
                    break;
                case "approve":
                    result = Find(arguments.Required("PROPOSAL"));
                    arguments.Finish();
                    await output.WriteLineAsync($"{result.Request.Kind} for {result.TaskId}, proposed by {result.Agent}\n  target  {result.Request.Target}\n  effect  {result.Preview}\n  reason  {result.Reason}{string.Concat(result.Request.Parameters.Select(p => $"\n  {p.Key} = {p.Value}"))}");
                    await RequirePersonAsync($"Approve this one action? The approval is valid for {CoordinationStore.ApprovalLifetime.TotalMinutes:0} minutes.", "approve");
                    result = store.Decide(result.Id, result.Digest, approve: true);
                    break;
                case "deny":
                    result = Find(arguments.Required("PROPOSAL"));
                    arguments.Finish();
                    result = store.Decide(result.Id, result.Digest, approve: false);
                    break;
                case "cancel":
                    result = Find(arguments.Required("PROPOSAL"));
                    arguments.Finish();
                    result = store.Cancel(result.Id, "owner");
                    break;
                case "run":
                    result = Find(arguments.Required("PROPOSAL"));
                    arguments.Finish();
                    result = await gate.ExecuteAsync(result.Id, cancellationToken);
                    break;
                default:
                    throw new UsageException($"Unknown actions action: {action}");
            }
            await TouchAsync(state, project, cancellationToken);
            if (json)
                await WriteJsonAsync(InsightMapper.Proposal(result));
            else
                await output.WriteLineAsync($"{result.Id}  {result.State.ToString().ToLowerInvariant()}\n  {result.Result ?? result.Preview}");
            return result.State == ProposalState.Failed ? ExitCode.Failure : ExitCode.Success;
        }
        catch (CoordinationException ex)
        {
            await error.WriteLineAsync($"{ex.Message} [{ex.Code}]");
            return ExitCode.Rejected;
        }

        ActionProposal Find(string id) => store.Proposals().Where(p => p.Id == id || id.Length >= 8 && p.Id.StartsWith(id, StringComparison.Ordinal)).ToArray() is [var one] ? one : throw new CoordinationException("proposal-not-found", "No single proposal matches.");
    }

    /// <summary>There is no option that skips this question, because an agent can also run this command.</summary>
    private async Task RequirePersonAsync(string question, string word)
    {
        if (!interactive)
            throw new CoordinationException("person-required", "Only a person at a terminal can do this. Run the command yourself.");
        await output.WriteAsync($"{question}\nType `{word}` to continue: ");
        if ((await input.ReadLineAsync())?.Trim() != word)
            throw new CoordinationException("not-confirmed", "Nothing was changed.");
    }

    private async Task<int> InsightsAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var view = arguments.Required("view: changes, conflicts or timing");
        var state = State();
        var project = Project(state, arguments.Option("project"));
        var (json, against) = (arguments.Flag("json"), arguments.Option("against"));
        arguments.Finish();
        using var client = HostClient.Connect(state);
        var path = $"/api/v1/projects/{project.Id:D}/";
        switch (view)
        {
            case "changes":
                var changes = await client.GetAsync<ChangeAnalysisDto>(path + "analysis" + (against is null ? "" : "?against=" + Uri.EscapeDataString(against)), cancellationToken);
                if (json)
                {
                    await WriteJsonAsync(changes);
                    break;
                }
                await output.WriteLineAsync(changes.State == "ready" ? $"{changes.Files.Count} changed file(s) since {changes.Against} ({changes.Base![..10]}..{changes.Head![..10]})" : $"Not available: {changes.State}");
                foreach (var file in changes.Files)
                {
                    await output.WriteLineAsync($"  {file.Kind,-8} {file.Path}{(file.ComponentId is null ? "" : $"  [{file.ComponentId}]")}");
                    foreach (var symbol in file.Symbols)
                        await output.WriteLineAsync($"      {symbol.Kind,-8} {symbol.SymbolKind} {symbol.Symbol}  lines {(symbol.After ?? symbol.Before)!.StartLine}-{(symbol.After ?? symbol.Before)!.EndLine}");
                }
                if (changes.Impact.Count != 0)
                    await output.WriteLineAsync($"Files that mention a changed name (inferred):\n{string.Join('\n', changes.Impact.Select(i => $"  {i.Path}  {string.Join(", ", i.Names)}{(i.AmbiguousNames ? "  (common name)" : "")}"))}");
                break;
            case "conflicts":
                var conflicts = await client.GetAsync<ConflictReportDto>(path + "conflicts", cancellationToken);
                if (json)
                {
                    await WriteJsonAsync(conflicts);
                    break;
                }
                await output.WriteLineAsync(conflicts.Candidates.Count == 0 ? "No possible conflict was found." : $"{conflicts.Candidates.Count} possible conflict(s):");
                foreach (var c in conflicts.Candidates)
                    await output.WriteLineAsync($"  {c.Certainty}, {c.Confidence} confidence: {c.Kind}  {string.Join(" / ", c.Sessions.Select(s => s.Label).Concat(c.Branches))}\n    {string.Join(", ", c.Files)}");
                if (conflicts.MissingEvidence.Count != 0)
                    await output.WriteLineAsync("Not visible to Atlas: " + string.Join(", ", conflicts.MissingEvidence));
                break;
            case "timing":
                var timing = await client.GetAsync<MetricsDto>(path + "metrics", cancellationToken);
                if (json)
                {
                    await WriteJsonAsync(timing);
                    break;
                }
                foreach (var tool in timing.Tools)
                    await output.WriteLineAsync($"  {tool.Tool,-20} {tool.Calls,5} calls  {tool.Failed,4} failed  median {tool.MedianSeconds?.ToString("0.0") ?? "-"} s  p95 {tool.P95Seconds?.ToString("0.0") ?? "-"} s  total {tool.TotalSeconds:0} s");
                await output.WriteLineAsync($"From {timing.Coverage.Events} events; {timing.Coverage.Unpaired} call(s) without a start or an end, {timing.Coverage.ClockAnomalies} with impossible times.");
                break;
            default:
                throw new UsageException($"Unknown view: {view}");
        }
        return ExitCode.Success;
    }

    private async Task<int> McpAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var (names, hub) = (arguments.All("project"), arguments.Flag("hub"));
        arguments.Finish();
        var state = hub ? Hub.HubSettings.Open(home) : State();
        // Standard output carries the protocol, so nothing else may be written there.
        await AtlasMcpServer.RunAsync(openInput(), Console.OpenStandardOutput(), ReadHostAsync(state), names, LocalRuntime.Version, cancellationToken);
        return ExitCode.Success;
    }
    /// <summary>Connects for each read, so the server keeps working when the host restarts.</summary>
    internal static AtlasRead ReadHostAsync(AtlasState state) => async (path, cancellationToken) =>
    {
        try
        {
            using var client = HostClient.Connect(state);
            return JsonSerializer.SerializeToElement(await client.GetAsync<JsonDocument>("/api/v1/" + path, cancellationToken));
        }
        catch (AtlasException ex) { throw new AtlasReadException(ex.Code, ex.Message); }
    };
}
