using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Security;

/// <summary>Capability for exactly one device/project/provider/source generation.
/// The trusted composition root issues the grant after owner authorization.
/// No wildcard source, write/control operation, or cross-project grant.</summary>
public sealed class SourceAccessGrant
{
    private readonly ScopedGrant grant;
    private readonly AtlasId device, project, generation;
    private readonly AgentProvider provider;

    private SourceAccessGrant(ScopedGrant grant, AtlasId device, AtlasId project, AgentProvider provider, AtlasId generation)
        => (this.grant, this.device, this.project, this.provider, this.generation) = (grant, device, project, provider, generation);

    public static (SourceAccessGrant Grant, string Token) Issue(AtlasId device, AtlasId project, AgentProvider provider,
        AtlasId generation, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(generation);
        if (!Enum.IsDefined(provider))
            throw new ArgumentOutOfRangeException(nameof(provider));
        var (grant, token) = ScopedGrant.Issue(project.ToString(), LocalCapability.IngestMetadata, now, lifetime);
        return (new(grant, device, project, provider, generation), token);
    }

    public bool Allows(string? token, AtlasId requestedDevice, AtlasId requestedProject, AgentProvider requestedProvider,
        AtlasId requestedGeneration, DateTimeOffset now)
        => device == requestedDevice && project == requestedProject && provider == requestedProvider &&
           generation == requestedGeneration && grant.Allows(token, project.ToString(), LocalCapability.IngestMetadata, now);

    public void Revoke() => grant.Revoke();
}
