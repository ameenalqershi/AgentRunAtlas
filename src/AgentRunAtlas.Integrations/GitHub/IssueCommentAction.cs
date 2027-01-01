using System.Globalization;
using AgentRunAtlas.Coordination;

namespace AgentRunAtlas.Integrations.GitHub;

/// <summary>Writes one comment on a GitHub issue or pull request after approval. It is the only external
/// write in Atlas. Target: <c>OWNER/NAME#NUMBER</c>.</summary>
public sealed class IssueCommentAction(Func<string, GitHubClient> connect) : IControlledAction
{
    public const string ActionKind = "github.issue-comment";
    public string Kind => ActionKind;

    public async Task<string> PreviewAsync(string task, ActionRequest request, CancellationToken cancellationToken)
    {
        var (repository, number, text) = Parse(request);
        using var client = connect(repository);
        var issue = await ReadAsync(() => client.GetAsync($"issues/{number}", cancellationToken));
        var title = issue.TryGetProperty("title", out var value) ? value.GetString() ?? "" : "";
        return $"Adds a comment of {text.Length} characters to {repository}#{number}: {new string([.. title.Where(c => !char.IsControl(c)).Take(100)])}";
    }

    public async Task<string> ExecuteAsync(string task, ActionRequest request, CancellationToken cancellationToken)
    {
        var (repository, number, text) = Parse(request);
        using var client = connect(repository);
        var created = await ReadAsync(() => client.SendAsync(HttpMethod.Post, $"issues/{number}/comments", new { body = text }, cancellationToken));
        return created.TryGetProperty("html_url", out var url) ? url.GetString() ?? "created" : "created";
    }

    private static (string Repository, int Number, string Text) Parse(ActionRequest request)
    {
        var parts = request.Target.Split('#');
        if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 || request.Parameters.Count != 1 || !request.Parameters.TryGetValue("body", out var text))
            throw new CoordinationException("action-invalid", "Use the target OWNER/NAME#NUMBER and one parameter named body.");
        return (parts[0], number, text);
    }
    private static async Task<T> ReadAsync<T>(Func<Task<T>> call)
    {
        try
        { return await call(); }
        catch (ConnectorException ex) { throw new CoordinationException(ex.Code, ex.Message); }
    }
}
