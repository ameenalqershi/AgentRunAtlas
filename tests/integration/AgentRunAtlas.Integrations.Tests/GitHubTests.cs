using System.Net;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Coordination;
using AgentRunAtlas.Integrations.GitHub;
using AgentRunAtlas.Verification;
using Xunit;

namespace AgentRunAtlas.Integrations.Tests;

/// <summary>No test contacts GitHub: a handler answers with synthetic data and records each request.</summary>
public sealed class GitHubTests
{
    private const string Token = "fixture-token";
    private static readonly string Commit = new('a', 40), Other = new('b', 40);

    private sealed class Api(Func<HttpRequestMessage, (HttpStatusCode, object?)> answer) : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, Uri Uri, string? Authorization)> Requests = [];
        public Action<HttpResponseMessage>? Shape;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
            var (status, body) = answer(request);
            var response = new HttpResponseMessage(status) { Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            Shape?.Invoke(response);
            return Task.FromResult(response);
        }
    }
    private static object Run(long id, string name, string status, string? conclusion, string? sha = null) => new { id, name, head_sha = sha ?? Commit, status, conclusion, completed_at = "2026-12-01T09:00:00Z", html_url = "https://github.com/o/r/runs/" + id };
    private static object Review(long id, string login, string state, string? commit = null) => new { id, user = new { login }, state, commit_id = commit ?? Commit, submitted_at = "2026-12-01T09:00:00Z" };
    private static Api Answer(object[] runs, object[] pulls, object[] reviews) => new(r => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath switch
    {
        var p when p.EndsWith("/check-runs", StringComparison.Ordinal) => new { total_count = runs.Length, check_runs = runs },
        var p when p.EndsWith("/pulls", StringComparison.Ordinal) => pulls,
        var p when p.EndsWith("/reviews", StringComparison.Ordinal) => reviews,
        _ => throw new InvalidOperationException(r.RequestUri.ToString())
    }));
    private static Task<GitHubEvidence> ReadAsync(Api api, params string[] tasks) => new GitHubEvidenceReader(new("o/r", Token, api)).ReadAsync(Commit, tasks);

    [Fact]
    public async Task ChecksAndReviewsOfTheExactCommitBecomeVerifiedEvidence()
    {
        var api = Answer([Run(1, "build", "completed", "success"), Run(2, "test", "completed", "failure"), Run(3, "lint", "in_progress", null), Run(4, "docs", "completed", "skipped"), Run(5, "old", "completed", "success", Other)],
            [new { number = 7, title = "API-1: add endpoint", body = "", head = new { @ref = "x" }, user = new { login = "author" } }], [Review(1, "reviewer", "APPROVED"), Review(2, "late", "APPROVED", Other), Review(3, "talk", "COMMENTED")]);
        var evidence = await ReadAsync(api, "API-1", "API-10");
        Assert.Equal(["build Passed", "test Failed", "lint Pending", "docs Unknown", "reviewer Passed"], evidence.Drafts.Select(d => $"{d.Subject} {d.State}"));
        Assert.All(evidence.Drafts, d => Assert.Equal((EvidenceProvenance.Verified, Commit), (d.Provenance, d.Commit)));
        Assert.Equal(("API-1", "author"), (evidence.Drafts[^1].TaskId, evidence.Drafts[^1].Author));
        Assert.Empty(evidence.UnmappedPulls);
        Assert.All(api.Requests, r => Assert.Equal((HttpMethod.Get, "api.github.com", "Bearer " + Token), (r.Method, r.Uri.Host, r.Authorization)));
    }

    [Fact]
    public async Task PullRequestWithoutAKnownTaskIsReportedAndNotGuessed()
    {
        var evidence = await ReadAsync(Answer([], [new { number = 8, title = "API-10 and XAPI-1", body = "", user = new { login = "author" } }], [Review(1, "reviewer", "APPROVED")]), "API-1");
        Assert.Equal([8], evidence.UnmappedPulls);
        Assert.Null(Assert.Single(evidence.Drafts).TaskId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, null, "credential-rejected")]
    [InlineData(HttpStatusCode.Forbidden, null, "not-permitted")]
    [InlineData(HttpStatusCode.Forbidden, "0", "rate-limited")]
    [InlineData(HttpStatusCode.TooManyRequests, "0", "rate-limited")]
    [InlineData(HttpStatusCode.NotFound, null, "not-found")]
    [InlineData(HttpStatusCode.Found, null, "connector-failed")]
    [InlineData(HttpStatusCode.InternalServerError, null, "connector-failed")]
    public async Task FailuresHaveAStableCodeAndNeverShowTheToken(HttpStatusCode status, string? remaining, string code)
    {
        var api = new Api(_ => (status, new { message = Token })) { Shape = r => { if (remaining is not null) { r.Headers.Add("x-ratelimit-remaining", remaining); } } };
        var failure = await Assert.ThrowsAsync<ConnectorException>(() => ReadAsync(api));
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain(Token, failure.ToString());
        Assert.Equal(code == "rate-limited", failure.RetryAfter is not null);
    }

    [Theory]
    [InlineData("o")]
    [InlineData("o/r/x")]
    [InlineData("../r")]
    [InlineData("o/..")]
    [InlineData("o/r?x")]
    public void RepositoryNameCannotLeaveTheRepositoryPath(string repository) => Assert.Equal("repository-invalid", Assert.Throws<ConnectorException>(() => new GitHubClient(repository, null)).Code);

    [Fact]
    public async Task UnexpectedAnswersAndLongListsAreNotTreatedAsComplete()
    {
        Assert.Equal("invalid-response", (await Assert.ThrowsAsync<ConnectorException>(() => ReadAsync(new(_ => (HttpStatusCode.OK, "not json"))))).Code);
        Assert.Equal("invalid-response", (await Assert.ThrowsAsync<ConnectorException>(() => ReadAsync(new(_ => (HttpStatusCode.OK, new { other = 1 }))))).Code);
        var many = Enumerable.Range(1, 100).Select(i => Run(i, "c" + i, "completed", "success")).ToArray();
        Assert.False((await ReadAsync(Answer(many, [], []))).Complete);
    }

    [Fact]
    public async Task CommentIsPreviewedWithoutWritingAndWrittenOnce()
    {
        var api = new Api(r => r.Method == HttpMethod.Post ? (HttpStatusCode.Created, new { html_url = "https://github.com/o/r/issues/5#issuecomment-1" }) : (HttpStatusCode.OK, new { title = "Fixture issue" }));
        var action = new IssueCommentAction(r => new(r, Token, api));
        var request = new ActionRequest(IssueCommentAction.ActionKind, "o/r#5", new Dictionary<string, string> { ["body"] = "Ready" });
        Assert.Contains("Fixture issue", await action.PreviewAsync("T", request, default));
        Assert.All(api.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal("https://github.com/o/r/issues/5#issuecomment-1", await action.ExecuteAsync("T", request, default));
        Assert.Single(api.Requests, r => r.Method == HttpMethod.Post);
        foreach (var target in new[] { "o/r", "o/r#0", "o/r#x", "o/r#5#6" })
            Assert.Equal("action-invalid", (await Assert.ThrowsAsync<CoordinationException>(() => action.PreviewAsync("T", request with { Target = target }, default))).Code);
    }
}
