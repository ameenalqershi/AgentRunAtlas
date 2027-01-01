using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentRunAtlas.Coordination.Tests;

public sealed class CoordinationTests : IDisposable
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class FakeAction : IControlledAction
    {
        public int Runs;
        public Func<string> Result = () => "done";
        public string Kind => "fake.write";
        public Task<string> PreviewAsync(string task, ActionRequest request, CancellationToken cancellationToken) => Task.FromResult("Writes " + request.Target);
        public Task<string> ExecuteAsync(string task, ActionRequest request, CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(Result());
        }
    }

    private static readonly string Commit = new('a', 40);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly string folder = Directory.CreateTempSubdirectory("atlas-coordination-").FullName;
    private readonly ManualClock clock = new();
    private readonly Guid project = Guid.NewGuid();
    private readonly CoordinationStore store;
    private readonly FakeAction action = new();
    private readonly ActionGate gate;

    public CoordinationTests()
    {
        store = Open();
        gate = new(store, [action]);
        store.Add("API-1", "Write the endpoint", ["src/api/**"]);
    }
    private CoordinationStore Open() => new(Path.Combine(folder, "coordination.sqlite"), new byte[32], project, clock);
    public void Dispose() => Directory.Delete(folder, true);
    private static void Refused(string code, Action action) => Assert.Equal(code, Assert.Throws<CoordinationException>(action).Code);
    private static async Task RefusedAsync(string code, Func<Task> action) => Assert.Equal(code, (await Assert.ThrowsAsync<CoordinationException>(action)).Code);

    [Fact]
    public void OneAgentHoldsATaskUntilTheLeaseEnds()
    {
        var first = store.Claim("API-1", "claude", Hour);
        Refused("task-leased", () => store.Claim("API-1", "codex", Hour));
        clock.Now += TimeSpan.FromMinutes(30);
        Assert.Equal(clock.Now + Hour, store.Renew("API-1", first.Token, Hour).Lease!.ExpiresAt);
        clock.Now += Hour;
        // The lease ended, so its holder cannot continue, also when nobody else took the task.
        Refused("lease-invalid", () => store.Renew("API-1", first.Token, Hour));
        var second = Open().Claim("API-1", "codex", Hour);
        Refused("lease-invalid", () => store.Release("API-1", first.Token));
        Assert.Null(store.Release("API-1", second.Token).Lease);
    }

    [Fact]
    public async Task CompetingClaimsGiveExactlyOneLease()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            try
            { return Open().Claim("API-1", "agent-" + i, Hour).Token; }
            catch (CoordinationException ex) when (ex.Code == "task-leased") { return null; }
        })));
        Assert.Single(results, r => r is not null);
        Assert.Single(store.ReadAudit().Entries, e => e.Event == "lease.claimed");
    }

    [Theory]
    [InlineData("src/api/**", true)]
    [InlineData("src/**", true)]
    [InlineData("src/api", true)]
    [InlineData("src/api/v2/users.cs", true)]
    [InlineData("src/a*", true)]
    [InlineData("**/*.cs", true)]
    [InlineData("src/web/**", false)]
    [InlineData("src/apis/**", false)]
    [InlineData("docs", false)]
    public void OverlappingScopesCannotBeHeldTogether(string scope, bool overlaps)
    {
        store.Claim("API-1", "claude", Hour);
        store.Add("T-2", "Other work", [scope]);
        if (overlaps)
            Refused("scope-overlap", () => store.Claim("T-2", "codex", Hour));
        else
            Assert.NotNull(store.Claim("T-2", "codex", Hour).Task.Lease);
    }

    [Fact]
    public void StaleRevisionsAndClosedTasksAreRefused()
    {
        var read = store.Tasks().Single().Revision;
        store.Update("API-1", read, "New title", null);
        Refused("revision-stale", () => store.Update("API-1", read, "Lost update", null));
        Refused("revision-stale", () => store.Claim("API-1", "claude", Hour, read));
        store.Close("API-1", read + 1, TaskState.Cancelled, "owner");
        Refused("task-closed", () => store.Claim("API-1", "claude", Hour));
        Refused("task-exists", () => store.Add("API-1", "Again", ["x"]));
    }

    [Fact]
    public void PathsOutsideTheScopeAreNamedAndAudited()
    {
        var lease = store.Claim("API-1", "claude", Hour);
        Assert.Empty(store.OutsideScope("API-1", lease.Token, ["src/api/users.cs"]));
        Assert.Equal(["src/web/app.ts"], store.OutsideScope("API-1", lease.Token, ["src/api/users.cs", "src/web/app.ts"]));
        Assert.Contains(store.ReadAudit().Entries, e => e.Event == "scope.violation" && e.Detail == "src/web/app.ts");
        foreach (var path in new[] { "/etc/passwd", "src/api/../../x", "C:\\x", "" })
            Refused("path-invalid", () => store.OutsideScope("API-1", lease.Token, [path]));
    }

    [Fact]
    public void HandoffMovesTheLeaseOnceAndKeepsTheHistory()
    {
        var first = store.Claim("API-1", "claude", Hour);
        var older = store.Offer("API-1", first.Token, Commit, [1], [], "Write tests");
        var offer = store.Offer("API-1", first.Token, Commit, [1, 2], ["Needs the schema"], "Add validation");
        var reopened = Open();
        Refused("handoff-superseded", () => reopened.Accept(older.Id, "codex", Commit, Hour, [1, 2]));
        Refused("commit-mismatch", () => reopened.Accept(offer.Id, "codex", new('b', 40), Hour, [1, 2]));
        Refused("evidence-missing", () => reopened.Accept(offer.Id, "codex", Commit, Hour, [1]));
        var (accepted, second) = reopened.Accept(offer.Id, "codex", Commit, Hour, [1, 2]);
        Assert.Equal((HandoffState.Accepted, "codex", "codex"), (accepted.State, accepted.AcceptedBy, second.Task.Lease!.Agent));
        Refused("handoff-accepted", () => store.Accept(offer.Id, "pi", Commit, Hour, [1, 2]));
        Refused("lease-invalid", () => store.Renew("API-1", first.Token, Hour));
        Assert.Equal([HandoffState.Accepted, HandoffState.Superseded], store.Handoffs("API-1").Select(h => h.State));
    }

    [Fact]
    public void HandoffFromAnEarlierTaskRevisionIsStale()
    {
        var lease = store.Claim("API-1", "claude", Hour);
        var offer = store.Offer("API-1", lease.Token, Commit, [], [], "Continue");
        store.Update("API-1", lease.Task.Revision, null, ["src/api/v2/**"]);
        Refused("handoff-stale", () => store.Accept(offer.Id, "codex", Commit, Hour, []));
    }

    [Theory]
    [InlineData("Use token ghp_0123456789abcdefghijABCDEFGHIJ")]
    [InlineData("password = hunter2hunter2")]
    [InlineData("-----BEGIN PRIVATE KEY-----")]
    public void HandoffRefusesCredentials(string text)
    {
        var lease = store.Claim("API-1", "claude", Hour);
        Refused("secret-refused", () => store.Offer("API-1", lease.Token, Commit, [], [], text));
    }

    private static ActionRequest Request(string target = "place") => new("fake.write", target, new Dictionary<string, string> { ["value"] = "1" });
    private async Task<(LeaseGrant Lease, ActionProposal Proposal)> ProposeAsync()
    {
        store.Allow("fake.write", true);
        var lease = store.Claim("API-1", "claude", TimeSpan.FromHours(2));
        return (lease, await gate.ProposeAsync("API-1", lease.Token, Request(), "Needed"));
    }

    [Fact]
    public async Task NothingIsAllowedAtFirstAndUnknownActionsDoNotExist()
    {
        var lease = store.Claim("API-1", "claude", Hour);
        await RefusedAsync("action-not-allowed", () => gate.ProposeAsync("API-1", lease.Token, Request(), "Needed"));
        await RefusedAsync("action-unknown", () => gate.ProposeAsync("API-1", lease.Token, Request() with { Kind = "shell.run" }, "Needed"));
        store.Allow("fake.write", true);
        await RefusedAsync("lease-invalid", () => gate.ProposeAsync("API-1", "wrong", Request(), "Needed"));
        Assert.Equal(0, action.Runs);
    }

    [Fact]
    public async Task ApprovedActionRunsOnceAndLeavesAReceipt()
    {
        var (_, proposal) = await ProposeAsync();
        Assert.Equal("Writes place", proposal.Preview);
        await RefusedAsync("not-approved", () => gate.ExecuteAsync(proposal.Id));
        Refused("proposal-mismatch", () => store.Decide(proposal.Id, new('0', 64), true));
        store.Decide(proposal.Id, proposal.Digest, true);
        Assert.Equal((ProposalState.Executed, "done"), ((await gate.ExecuteAsync(proposal.Id)) is var done ? (done.State, done.Result) : default));
        await RefusedAsync("not-approved", () => gate.ExecuteAsync(proposal.Id));
        Assert.Equal(1, action.Runs);
        Assert.Equal(["action.proposed", "action.approved", "action.started", "action.executed"], store.ReadAudit().Entries.Reverse().Select(e => e.Event).Where(e => e.StartsWith("action.", StringComparison.Ordinal) && e != "action.allowed"));
    }

    [Fact]
    public async Task DeniedCancelledExpiredAndStaleApprovalsDoNotRun()
    {
        var (lease, denied) = await ProposeAsync();
        store.Decide(denied.Id, denied.Digest, false);
        await RefusedAsync("not-approved", () => gate.ExecuteAsync(denied.Id));
        Refused("proposal-decided", () => store.Decide(denied.Id, denied.Digest, true));

        async Task<ActionProposal> ApproveAsync()
        {
            var p = await gate.ProposeAsync("API-1", lease.Token, Request(), "Needed");
            return store.Decide(p.Id, p.Digest, true);
        }
        var cancelled = await ApproveAsync();
        store.Cancel(cancelled.Id, "owner");
        await RefusedAsync("not-approved", () => gate.ExecuteAsync(cancelled.Id));
        var expired = await ApproveAsync();
        clock.Now += CoordinationStore.ApprovalLifetime;
        await RefusedAsync("approval-expired", () => gate.ExecuteAsync(expired.Id));
        var disallowed = await ApproveAsync();
        store.Allow("fake.write", false);
        await RefusedAsync("action-not-allowed", () => gate.ExecuteAsync(disallowed.Id));
        store.Allow("fake.write", true);
        var stale = await ApproveAsync();
        store.Update("API-1", store.Tasks().Single().Revision, null, ["src/other/**"]);
        await RefusedAsync("proposal-stale", () => gate.ExecuteAsync(stale.Id));
        Assert.Equal(0, action.Runs);
    }

    [Fact]
    public async Task FailureUsesUpTheApprovalAndHidesDetails()
    {
        var (_, proposal) = await ProposeAsync();
        store.Decide(proposal.Id, proposal.Digest, true);
        action.Result = () => throw new InvalidOperationException("private detail");
        var failed = await gate.ExecuteAsync(proposal.Id);
        Assert.Equal((ProposalState.Failed, "InvalidOperationException"), (failed.State, failed.Result));
        await RefusedAsync("not-approved", () => gate.ExecuteAsync(proposal.Id));
    }

    [Theory]
    [InlineData("UPDATE audit SET actor='someone' WHERE sequence=1")]
    [InlineData("DELETE FROM audit WHERE sequence=1")]
    public void ChangedAuditIsFound(string change)
    {
        store.Claim("API-1", "claude", Hour);
        Assert.True(store.ReadAudit().Intact);
        using var db = new SqliteConnection($"Data Source={Path.Combine(folder, "coordination.sqlite")};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = change;
        command.ExecuteNonQuery();
        Assert.False(store.ReadAudit().Intact);
    }

    [Fact]
    public async Task ChangedProposalCannotBeApproved()
    {
        var (_, proposal) = await ProposeAsync();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(folder, "coordination.sqlite")};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE proposal SET content=replace(content,'place','elsewhere')";
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => store.Decide(proposal.Id, proposal.Digest, true));
    }
}
