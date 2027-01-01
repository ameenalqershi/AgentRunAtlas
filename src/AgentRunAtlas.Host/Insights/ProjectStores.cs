using AgentRunAtlas.Coordination;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Integrations.GitHub;
using AgentRunAtlas.Verification;
using AgentRunAtlas.Verification.Checks;

namespace AgentRunAtlas.Host.Insights;

/// <summary>Evidence and coordination data of one project. Commands and the running host open the same
/// files, and every operation is one transaction, so neither needs the other.</summary>
public static class ProjectStores
{
    private static string File_(AtlasState state, Guid project, string name) => Path.Combine(state.ProjectDirectory(new AtlasId(project)), name);

    public static EvidenceLedger Evidence(AtlasState state, Guid project, TimeProvider clock) => new(PrivateFiles.Reserve(File_(state, project, "evidence.sqlite")), state.OwnerKey, project, clock);
    public static CoordinationStore Coordination(AtlasState state, Guid project, TimeProvider clock) => new(PrivateFiles.Reserve(File_(state, project, "coordination.sqlite")), state.OwnerKey, project, clock);

    public static AcceptancePolicy Policy(AtlasState state, Guid project) => PrivateFiles.ReadJson<AcceptancePolicy>(File_(state, project, "acceptance.json")) ?? AcceptancePolicy.Default;
    public static void SavePolicy(AtlasState state, Guid project, AcceptancePolicy policy) => PrivateFiles.WriteJson(File_(state, project, "acceptance.json"), policy);

    /// <summary>Every receipt that the gate may use for one commit.</summary>
    public static IReadOnlyList<EvidenceReceipt> ForCommit(EvidenceLedger ledger, string commit)
    {
        var receipts = new List<EvidenceReceipt>();
        long before = long.MaxValue;
        while (ledger.Read(commit, before: before, limit: EvidenceLedger.MaxPage) is { Count: > 0 } page)
        {
            receipts.AddRange(page);
            before = page[^1].Sequence;
        }
        return receipts;
    }

    public static ActionGate Actions(AtlasState state, Guid project, CoordinationStore coordination, EvidenceLedger ledger, Func<string, GitHubClient> connect) =>
        new(coordination, [new CompleteTaskAction(coordination, ledger, () => Policy(state, project)), new IssueCommentAction(connect)]);
}

/// <summary>Marks a task as completed. Approval by a person is necessary and not sufficient: the
/// acceptance gate must also find complete evidence for the exact commit.</summary>
public sealed class CompleteTaskAction(CoordinationStore store, EvidenceLedger ledger, Func<AcceptancePolicy> policy) : IControlledAction
{
    public const string ActionKind = "task.complete";
    public string Kind => ActionKind;

    public Task<string> PreviewAsync(string task, ActionRequest request, CancellationToken cancellationToken)
    {
        var commit = Check(task, request);
        return Task.FromResult($"Marks {task} as completed with verified evidence for commit {commit[..12]}.");
    }
    public Task<string> ExecuteAsync(string task, ActionRequest request, CancellationToken cancellationToken)
    {
        var commit = Check(task, request);
        store.Close(task, store.Tasks().Single(t => t.Id == task).Revision, TaskState.Completed, "owner");
        return Task.FromResult($"{task} completed at {commit[..12]}");
    }
    private string Check(string task, ActionRequest request)
    {
        if (request.Target != task || request.Parameters.Count != 1 || !request.Parameters.TryGetValue("commit", out var commit))
            throw new CoordinationException("action-invalid", "Use the task itself as target and one parameter named commit.");
        if (!ledger.Verify().Intact)
            throw new CoordinationException("evidence-damaged", "The evidence ledger is damaged, so nothing can be accepted.");
        var gate = AcceptanceGate.Evaluate(policy(), commit, task, ProjectStores.ForCommit(ledger, commit));
        return gate.Outcome == GateOutcome.Qualified ? commit : throw new CoordinationException("gate-not-qualified",
            "The evidence for this commit is not complete: " + string.Join(", ", gate.Findings.Where(f => f.Effect != GateOutcome.Qualified).Select(f => $"{f.Code} ({f.Subject})")));
    }
}
