using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Node;

/// <param name="Code">Stable code from the hub, or "unreachable", "untrusted-hub" or "invalid-response".</param>
public sealed class HubException(string code, string message, int status = 0, TimeSpan? retryAfter = null, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>HTTPS to one hub. The hub is recognised by the exact key in the join ticket, never by a
/// certificate authority or a name, and plain HTTP is not possible.</summary>
public sealed class HubConnection : IDisposable
{
    private readonly HttpClient http;

    public HubConnection(Uri hub, string pin, TimeSpan? timeout = null)
    {
        if (hub.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("A hub address uses https.", nameof(hub));
        var expected = Convert.FromHexString(pin);
        http = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.None,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && CryptographicOperations.FixedTimeEquals(Pin(certificate), expected) }
        })
        { BaseAddress = hub, Timeout = timeout ?? TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 1024 * 1024 };
    }

    public static byte[] Pin(X509Certificate certificate)
    {
        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return SHA256.HashData(copy.PublicKey.ExportSubjectPublicKeyInfo());
    }

    public Task<EnrollResponse> EnrollAsync(EnrollRequest request, CancellationToken cancellationToken) => SendAsync<EnrollResponse>(NodeProtocol.Enroll, request, null, null, TimeProvider.System, cancellationToken);

    public async Task<T> SendAsync<T>(string target, object body, ECDsa? key, string? node, TimeProvider clock, CancellationToken cancellationToken) where T : class
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(body, NodeProtocol.Json);
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(content) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (key is not null)
        {
            var signature = NodeSignature.Create(key, node!, "POST", target, content, clock.GetUtcNow());
            request.Headers.Add(NodeSignature.NodeHeader, signature.Node);
            request.Headers.Add(NodeSignature.TimeHeader, signature.Time);
            request.Headers.Add(NodeSignature.NonceHeader, signature.Nonce);
            request.Headers.Add(NodeSignature.SignatureHeader, signature.Value);
        }
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var answer = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
                return JsonSerializer.Deserialize<T>(answer, NodeProtocol.Json) ?? throw new HubException("invalid-response", "The hub sent an empty response.");
            ProblemDto? problem = null;
            try
            { problem = JsonSerializer.Deserialize<ProblemDto>(answer, NodeProtocol.Json); }
            catch (JsonException) { }
            throw new HubException(problem?.Code ?? "http-" + (int)response.StatusCode, problem?.Message ?? $"The hub answered {(int)response.StatusCode}.", (int)response.StatusCode, response.Headers.RetryAfter?.Delta);
        }
        catch (JsonException ex) { throw new HubException("invalid-response", "The hub sent a response that this version cannot read.", inner: ex); }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        { throw new HubException("untrusted-hub", "The server at this address is not the hub that this computer joined.", inner: ex); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        { throw new HubException("unreachable", "The hub cannot be reached.", inner: ex); }
    }
    public void Dispose() => http.Dispose();
}
