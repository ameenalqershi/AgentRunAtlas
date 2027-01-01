using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Node;

namespace AgentRunAtlas.Hub;

/// <param name="Listen">Address of the node listener.</param>
/// <param name="Address">Name or address and port that nodes use, when it differs from the listener.</param>
public sealed record HubSettings(int Schema, string Listen, string Address, int RetentionDays)
{
    public const int DefaultNodePort = 47821, DefaultDashboardPort = 47822;
    public static HubSettings Default { get; } = new(1, $"127.0.0.1:{DefaultNodePort}", $"127.0.0.1:{DefaultNodePort}", 90);

    /// <summary>A hub has its own state directory, so it can run next to a local host.</summary>
    public static AtlasState Open(string? home) => AtlasState.Open(Path.Combine(Path.GetFullPath(home ?? AtlasState.DefaultHome()), "hub"));

    public static HubSettings? Read(AtlasState state) => PrivateFiles.ReadJson<HubSettings>(Path.Combine(state.Home, "hub.json"));
    public static void Save(AtlasState state, HubSettings value) => PrivateFiles.WriteJson(Path.Combine(state.Home, "hub.json"), value);

    public static Uri Uri(string address) => System.Uri.TryCreate("https://" + address + "/", UriKind.Absolute, out var uri) && uri is { PathAndQuery: "/", UserInfo: "", Port: > 0 }
        ? uri : throw new AtlasException("address-invalid", "Use HOST:PORT, for example atlas.example.net:47821.");
    public static IPEndPoint Endpoint(string listen) => IPEndPoint.TryParse(listen, out var endpoint) && endpoint.Port is > 0 or 0 && listen.Contains(':')
        ? endpoint : throw new AtlasException("listen-invalid", "Use IP:PORT, for example 0.0.0.0:47821.");

    /// <summary>The hub's own key. Nodes trust exactly this key, so no certificate authority is used.</summary>
    public static X509Certificate2 Certificate(AtlasState state)
    {
        var path = Path.Combine(state.Home, "hub.pfx");
        if (!File.Exists(path))
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=AgentRunAtlas hub", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var now = DateTimeOffset.UtcNow;
            using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
            PrivateFiles.WriteAtomic(path, created.Export(X509ContentType.Pkcs12));
        }
        return X509CertificateLoader.LoadPkcs12FromFile(path, null, OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.DefaultKeySet);
    }
    public static string Pin(X509Certificate2 certificate) => Convert.ToHexStringLower(HubConnection.Pin(certificate));
}
