using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRunAtlas.Verification;

namespace AgentRunAtlas.Integrations.GitHub;

/// <param name="UnmappedPulls">Pull requests that name no known task.</param>
public sealed record GitHubEvidence(string Commit, IReadOnlyList<EvidenceDraft> Drafts, IReadOnlyList<int> Pulls, IReadOnlyList<int> UnmappedPulls, bool Complete);

/// <summary>Reads checks and reviews of one exact commit. It only sends GET requests.</summary>
public sealed partial class GitHubEvidenceReader(GitHubClient client)
{
    /// <param name="tasks">Task identifiers of this project. Another identifier is never mapped.</param>
    public async Task<GitHubEvidence> ReadAsync(string commit, IReadOnlyCollection<string> tasks, CancellationToken cancellationToken = default)
    {
        if (!CommitPattern().IsMatch(commit))
            throw new ConnectorException("commit-invalid", "Use the complete commit identifier.");
        var source = "github:" + client.Repository.ToLowerInvariant();
        var drafts = new List<EvidenceDraft>();
        var (runs, complete) = await client.ListAsync($"commits/{commit}/check-runs?filter=latest", "check_runs", cancellationToken);
        foreach (var run in runs)
        {
            // The answer names the commit itself, so a check of another commit cannot slip in.
            if (Text(run, "head_sha") != commit)
                continue;
            var state = Text(run, "status") != "completed" ? EvidenceState.Pending : Text(run, "conclusion") switch
            {
                "success" => EvidenceState.Passed,
                "failure" or "timed_out" or "cancelled" or "action_required" or "startup_failure" => EvidenceState.Failed,
                _ => EvidenceState.Unknown // skipped, neutral and stale prove nothing
            };
            drafts.Add(new(EvidenceKind.Check, state, EvidenceProvenance.Verified, commit, source, "check-run:" + Id(run), Subject(run, "name"), OccurredAt: Date(run, "completed_at") ?? Date(run, "started_at"), Url: Url(run)));
        }

        var (pulls, allPulls) = await client.ListAsync($"commits/{commit}/pulls", null, cancellationToken);
        complete &= allPulls;
        var (numbers, unmapped) = (new List<int>(), new List<int>());
        foreach (var pull in pulls)
        {
            var number = pull.GetProperty("number").GetInt32();
            numbers.Add(number);
            var text = $"{Text(pull, "title")} {(pull.TryGetProperty("head", out var head) ? Text(head, "ref") : "")} {Text(pull, "body")}";
            var mapped = tasks.Where(t => Regex.IsMatch(text, $@"(?<![A-Za-z0-9._:-]){Regex.Escape(t)}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))).ToArray();
            if (mapped.Length == 0)
                unmapped.Add(number);
            var author = pull.TryGetProperty("user", out var user) ? Text(user, "login") : null;
            var (reviews, allReviews) = await client.ListAsync($"pulls/{number}/reviews", null, cancellationToken);
            complete &= allReviews;
            foreach (var review in reviews)
            {
                // A review of an earlier commit does not cover this one.
                if (Text(review, "commit_id") != commit || !review.TryGetProperty("user", out var reviewer) || Text(reviewer, "login") is not { } login)
                    continue;
                EvidenceState? state = Text(review, "state") switch { "APPROVED" => EvidenceState.Passed, "CHANGES_REQUESTED" => EvidenceState.Failed, "DISMISSED" => EvidenceState.Unknown, _ => null };
                if (state is null)
                    continue;
                foreach (var task in mapped.Length == 0 ? [null] : mapped.Cast<string?>())
                    drafts.Add(new(EvidenceKind.Review, state.Value, EvidenceProvenance.Verified, commit, source, $"pull:{number}:review:{Id(review)}:{state.Value}", login, task, Author: author, OccurredAt: Date(review, "submitted_at"), Url: Url(review)));
            }
        }
        return new(commit, drafts, numbers, unmapped, complete);
    }

    private static string? Text(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Id(JsonElement item) => item.TryGetProperty("id", out var id) && id.TryGetInt64(out var number) ? number.ToString(CultureInfo.InvariantCulture) : throw GitHubClient.Invalid();
    private static string Subject(JsonElement item, string name) => Text(item, name) is { Length: > 0 } text ? new([.. text.Where(c => !char.IsControl(c)).Take(200)]) : throw GitHubClient.Invalid();
    private static DateTimeOffset? Date(JsonElement item, string name) => DateTimeOffset.TryParse(Text(item, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    private static string? Url(JsonElement item) => Text(item, "html_url") is { Length: <= 500 } url && url.StartsWith("https://", StringComparison.Ordinal) ? url : null;
    [GeneratedRegex("^(?:[0-9a-f]{40}|[0-9a-f]{64})\\z")]
    private static partial Regex CommitPattern();
}
