using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Host;

/// <summary>Authenticated calls to the host that holds this state directory's lock.</summary>
public sealed class HostClient : IDisposable
{
    private readonly HttpClient http;
    public HostDescriptor Host { get; }

    private HostClient(AtlasState state, HostDescriptor host)
    {
        Host = host;
        // A configured proxy must never see a loopback request that carries the owner proof.
        http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = host.Address, Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(OwnerProof.Scheme, state.OwnerProofFor(host));
    }

    public static HostClient? TryConnect(AtlasState state) => state.RunningHost() is { } host ? new(state, host) : null;
    public static HostClient Connect(AtlasState state) => TryConnect(state) ?? throw new AtlasException("not-running", "No host is running. Start one with `agentrunatlas watch PATH` or `agentrunatlas up`.");

    /// <summary>A link that signs one browser in, once, within two minutes.</summary>
    public async Task<string> CreateLaunchLinkAsync(CancellationToken cancellationToken) => (await PostAsync("/control/launch", null, cancellationToken))?.GetProperty("url").GetString()
        ?? throw new AtlasException("invalid-response", "The host returned no link.");

    public async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken) ?? throw new AtlasException("invalid-response", "The host returned an empty response.");
    }
    public async Task<JsonElement?> PostAsync(string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, path, content, cancellationToken);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return body.Length == 0 ? null : JsonSerializer.Deserialize<JsonElement>(body);
    }
    public async Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete, path, null, cancellationToken);
    }
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        { response = await http.SendAsync(new HttpRequestMessage(method, path) { Content = content }, cancellationToken); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        { throw new AtlasException("host-unreachable", "The host did not answer. It may be stopping; try again.", ex); }
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
        {
            ProblemDto? problem = null;
            try
            { problem = await response.Content.ReadFromJsonAsync<ProblemDto>(cancellationToken); }
            catch (JsonException) { }
            throw new AtlasException(problem?.Code ?? "http-" + (int)response.StatusCode, problem?.Message ?? "The host rejected the request.");
        }
    }
    public void Dispose() => http.Dispose();
}
