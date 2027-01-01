using AgentRunAtlas.Verification.Checks;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgentRunAtlas.Verification.Tests;

public sealed class EvidenceTests : IDisposable
{
    private static readonly string Commit = new('a', 40), Other = new('b', 40);
    private readonly string folder = Directory.CreateTempSubdirectory("atlas-evidence-").FullName;
    private readonly byte[] key = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
    private readonly Guid project = Guid.NewGuid();
    private string Database => Path.Combine(folder, "evidence.sqlite");
    private EvidenceLedger Open(Guid? id = null) => new(Database, key, id ?? project);
    public void Dispose() => Directory.Delete(folder, true);

    private static EvidenceDraft Check(string name, EvidenceState state = EvidenceState.Passed, string? commit = null, string reference = "1", EvidenceProvenance provenance = EvidenceProvenance.Verified, string? task = null) =>
        new(EvidenceKind.Check, state, provenance, commit ?? Commit, "github:o/r", reference, name, task);
    private static EvidenceDraft Review(string reviewer, string? author, EvidenceState state = EvidenceState.Passed, string reference = "r1", EvidenceProvenance provenance = EvidenceProvenance.Verified) =>
        new(EvidenceKind.Review, state, provenance, Commit, "github:o/r", reference, reviewer, Author: author);
    private void Sql(string text)
    {
        using var db = new SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = text;
        Assert.True(command.ExecuteNonQuery() > 0);
    }

    [Fact]
    public void SameFactIsRecordedOnceAndAContradictionIsRefused()
    {
        using var ledger = Open();
        var first = ledger.Record(Check("build"));
        Assert.Equal((RecordResult.Recorded, 1L), (first.Result, first.Receipt.Sequence));
        Assert.Equal((RecordResult.Duplicate, 1L), (ledger.Record(Check("build")).Result, ledger.Record(Check("build")).Receipt.Sequence));
        Assert.Throws<EvidenceConflictException>(() => ledger.Record(Check("build", EvidenceState.Failed)));
        // A run that was pending may finish.
        ledger.Record(Check("test", EvidenceState.Pending, reference: "2"));
        Assert.Equal(RecordResult.Recorded, ledger.Record(Check("test", reference: "2")).Result);
        Assert.Equal(new LedgerCheck(true, 3, null), ledger.Verify());
    }

    [Theory]
    [InlineData("UPDATE evidence SET payload=replace(CAST(payload AS TEXT),'build','tests') WHERE sequence=2", 2)]
    [InlineData("UPDATE evidence SET commit_id='bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb' WHERE sequence=1", 1)]
    [InlineData("DELETE FROM evidence WHERE sequence=2", 2)]
    [InlineData("DELETE FROM evidence WHERE sequence=3", 3)]
    [InlineData("DELETE FROM evidence WHERE sequence=3; UPDATE evidence_head SET sequence=2,mac=(SELECT mac FROM evidence WHERE sequence=2)", 3)]
    [InlineData("DELETE FROM evidence_head", 4)]
    public void AnyChangeToStoredReceiptsIsFound(string change, long expected)
    {
        using var ledger = Open();
        for (int i = 1; i <= 3; i++)
            ledger.Record(Check("build", reference: i.ToString()));
        Sql(change);
        var check = ledger.Verify();
        Assert.Equal((false, expected), (check.Intact, check.FirstBadSequence));
    }

    [Fact]
    public void AnotherProjectCannotUseTheLedgerAndAReopenedOneContinues()
    {
        using (var ledger = Open())
            ledger.Record(Check("build"));
        using (var foreign = Open(Guid.NewGuid()))
            Assert.False(foreign.Verify().Intact);
        using var again = Open();
        Assert.Equal(2, again.Record(Check("build", reference: "2")).Receipt.Sequence);
        Assert.True(again.Verify().Intact);
        Assert.Equal([2L], again.Read(limit: 1).Select(r => r.Sequence));
        Assert.Equal([1L], again.Read(before: 2).Select(r => r.Sequence));
        Assert.Empty(again.Read(commit: Other));
    }

    [Fact]
    public void InvalidEvidenceIsRefused()
    {
        using var ledger = Open();
        foreach (var draft in new[]
        {
            Check("build", commit: "abc"), Check(""), Check("line\nbreak"), Check("x") with { TaskId = "a b" }, Check("x") with { Url = "http://example.com" }, Check("x") with { Url = "https://user@example.com" },
            Check("x") with { Kind = EvidenceKind.Artifact }, Check("x") with { Kind = EvidenceKind.Claim }, Check("x") with { ArtifactSha256 = "zz" }, Check("x") with { State = (EvidenceState)9 }
        })
            Assert.ThrowsAny<ArgumentException>(() => ledger.Record(draft));
        Assert.Equal(0, ledger.Verify().Receipts);
    }

    private (GateOutcome Outcome, string[] Codes) Gate(AcceptancePolicy? policy, params EvidenceDraft[] drafts)
    {
        using var ledger = Open();
        foreach (var draft in drafts)
            ledger.Record(draft);
        var result = AcceptanceGate.Evaluate(policy ?? AcceptancePolicy.Default, Commit, "T-1", ledger.Read(limit: 100));
        return (result.Outcome, [.. result.Findings.Select(f => f.Code)]);
    }

    [Fact]
    public void CompleteEvidenceForTheExactCommitQualifies() =>
        Assert.Equal((GateOutcome.Qualified, "checkPassed reviewApproved"), Join(Gate(null, Check("build"), Review("reviewer", "author"))));
    [Fact]
    public void EvidenceOfAnotherCommitOrTaskDoesNotCount() =>
        Assert.Equal((GateOutcome.Pending, "checkMissing reviewMissing"), Join(Gate(null, Check("build", commit: Other), Check("build", reference: "2", task: "T-2"))));
    [Fact]
    public void MissingRequiredCheckIsPending() =>
        Assert.Equal((GateOutcome.Pending, "checkMissing checkPassed reviewApproved"), Join(Gate(new(["build", "test"], []), Check("build"), Review("r", "a"))));
    [Fact]
    public void FailedCheckRejectsEvenWhenItIsNotRequired() =>
        Assert.Equal((GateOutcome.Rejected, "checkPassed checkFailed reviewApproved"), Join(Gate(new(["build"], []), Check("build"), Check("lint", EvidenceState.Failed, reference: "2"), Review("r", "a"))));
    [Fact]
    public void RerunReplacesTheEarlierResultInBothDirections()
    {
        Assert.Equal(GateOutcome.Qualified, Gate(null, Check("build", EvidenceState.Failed), Check("build", reference: "2"), Review("r", "a")).Outcome);
        Assert.Equal(GateOutcome.Rejected, Gate(null, Check("build", EvidenceState.Failed, reference: "3")).Outcome);
    }
    [Theory]
    [InlineData(EvidenceState.Pending, "checkPending")]
    [InlineData(EvidenceState.Unknown, "checkUnknown")]
    public void UnfinishedOrUnclearCheckIsNotAPass(EvidenceState state, string code) =>
        Assert.Equal((GateOutcome.Pending, code + " reviewApproved"), Join(Gate(null, Check("build", state), Review("r", "a"))));
    [Fact]
    public void AgentReportsNeverQualifyAndCannotHideAVerifiedFailure()
    {
        Assert.Equal((GateOutcome.Pending, "checkOnlyReported reviewOnlyReported"), Join(Gate(null, Check("build", provenance: EvidenceProvenance.Reported), Review("r", "a", provenance: EvidenceProvenance.Reported))));
        Assert.Equal(GateOutcome.Rejected, Gate(null, Check("test", EvidenceState.Failed, reference: "5"), Check("test", reference: "6", provenance: EvidenceProvenance.Reported)).Outcome);
    }
    [Theory]
    [InlineData("Author", "author", "reviewNotIndependent")]
    [InlineData("someone", null, "reviewNotIndependent")]
    public void AuthorCannotReviewAndAnUnknownAuthorProvesNothing(string reviewer, string? author, string code) =>
        Assert.Equal((GateOutcome.Pending, "checkPassed " + code), Join(Gate(null, Check("build"), Review(reviewer, author))));
    [Fact]
    public void RequestedChangesReject() =>
        Assert.Equal((GateOutcome.Rejected, "checkPassed reviewRequestsChanges reviewApproved"), Join(Gate(null, Check("build"), Review("one", "a", EvidenceState.Failed), Review("two", "a", reference: "r2"))));
    [Fact]
    public void ArtifactNeedsOneDigestThatAtlasMeasured()
    {
        var policy = new AcceptancePolicy([], ["app.zip"], RequireIndependentReview: false);
        EvidenceDraft Artifact(char digest, EvidenceProvenance provenance, string reference) => new(EvidenceKind.Artifact, EvidenceState.Passed, provenance, Commit, "cli", reference, "app.zip", ArtifactSha256: new(digest, 64));
        Assert.Equal((GateOutcome.Pending, "checkPassed artifactMissing"), Join(Gate(policy, Check("build"), Artifact('1', EvidenceProvenance.Reported, "x"))));
        Assert.Equal((GateOutcome.Qualified, "checkPassed artifactRecorded"), Join(Gate(policy, Artifact('1', EvidenceProvenance.Observed, "y"))));
        Assert.Equal((GateOutcome.Rejected, "checkPassed artifactDigestsDiffer"), Join(Gate(policy, Artifact('2', EvidenceProvenance.Observed, "z"))));
    }
    private static (GateOutcome, string) Join((GateOutcome Outcome, string[] Codes) value) => (value.Outcome, string.Join(' ', value.Codes));
}
