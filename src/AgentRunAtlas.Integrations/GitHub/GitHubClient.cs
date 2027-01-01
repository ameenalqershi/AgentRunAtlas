using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentRunAtlas.Integrations.GitHub;

public sealed class ConnectorException(string code, string message, TimeSpan? retryAfter = null, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Minimal GitHub REST access for one repository. The token is kept in memory only, is sent only
/// to the fixed API address and never appears in a message.</summary>
public sealed partial class GitHubClient : IDisposable
{
    private const int MaxResponse = 8 * 1024 * 1024, MaxPages = 10;
    private readonly HttpClient http;
    public string Repository { get; }

    public GitHubClient(string repository, string? token, HttpMessageHandler? handler = null)
    {
        if (!RepositoryPattern().IsMatch(repository) || repository.Split('/').Any(p => p is "." or ".."))
            throw new ConnectorException("repository-invalid", "Use OWNER/NAME for the repository.");
        Repository = repository;
        http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = MaxResponse };
        http.DefaultRequestHeaders.UserAgent.Add(new("AgentRunAtlas", "1.0"));
        http.DefaultRequestHeaders.Accept.Add(new("application/vnd.github+json"));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(token))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
    }

    /// <summary>Token from the environment. Atlas never stores one.</summary>
    public static string? EnvironmentToken() => new[] { "ATLAS_GITHUB_TOKEN", "GITHUB_TOKEN", "GH_TOKEN" }.Select(Environment.GetEnvironmentVariable).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    internal async Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken) => await SendAsync(HttpMethod.Get, path, null, cancellationToken);

    /// <summary>Every item of a list, up to ten pages. The flag tells whether the list is complete.</summary>
    internal async Task<(IReadOnlyList<JsonElement> Items, bool Complete)> ListAsync(string path, string? property, CancellationToken cancellationToken)
    {
        var items = new List<JsonElement>();
        for (int page = 1; page <= MaxPages; page++)
        {
            var body = await GetAsync($"{path}{(path.Contains('?') ? '&' : '?')}per_page=100&page={page}", cancellationToken);
            var list = property is null ? body : body.TryGetProperty(property, out var inner) ? inner : throw Invalid();
            if (list.ValueKind != JsonValueKind.Array)
                throw Invalid();
            items.AddRange(list.EnumerateArray());
            if (list.GetArrayLength() < 100)
                return (items, true);
        }
        return (items, false);
    }

    internal async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"repos/{Repository}/{path}") { Content = body is null ? null : JsonContent.Create(body) };
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var remaining = Header(response, "x-ratelimit-remaining");
            var wait = response.Headers.RetryAfter?.Delta ?? (long.TryParse(Header(response, "x-ratelimit-reset"), out var reset) ? DateTimeOffset.FromUnixTimeSeconds(reset) - DateTimeOffset.UtcNow : null);
            throw response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden when remaining == "0" || response.Headers.RetryAfter is not null =>
                    new ConnectorException("rate-limited", "GitHub's request limit is reached. Nothing was recorded for the missing part.", wait > TimeSpan.Zero ? wait : TimeSpan.FromMinutes(1)),
                HttpStatusCode.Unauthorized => new ConnectorException("credential-rejected", "GitHub rejected the token. It may be expired or revoked."),
                HttpStatusCode.Forbidden => new ConnectorException("not-permitted", "The token does not permit this request."),
                HttpStatusCode.NotFound => new ConnectorException("not-found", "GitHub does not show this item. It does not exist, or the token cannot read it."),
                HttpStatusCode.UnprocessableEntity => new ConnectorException("not-found", "GitHub does not know this commit."),
                _ => new ConnectorException("connector-failed", $"GitHub answered {(int)response.StatusCode}.")
            };
        }
        catch (JsonException ex) { throw new ConnectorException("invalid-response", "GitHub sent an unexpected answer.", inner: ex); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested) { throw new ConnectorException("unreachable", "GitHub cannot be reached.", inner: ex); }
    }
    private static string? Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    internal static ConnectorException Invalid() => new("invalid-response", "GitHub sent an unexpected answer.");
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9._-]{1,100}\\z")]
    private static partial Regex RepositoryPattern();
    public void Dispose() => http.Dispose();
}
