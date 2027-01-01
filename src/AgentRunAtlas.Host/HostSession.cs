using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;

namespace AgentRunAtlas.Host;

/// <summary>A window's relation to the local host. It attaches to a host that already runs, and otherwise
/// starts one that it owns. Only an owned host stops with the window.</summary>
public sealed class HostSession : IAsyncDisposable
{
    private readonly AtlasState state;
    private AtlasHost? owned;
    private string instance;
    public bool OwnsHost => owned is not null;

    private HostSession(AtlasState state, AtlasHost? owned, string instance) => (this.state, this.owned, this.instance) = (state, owned, instance);

    public static async Task<HostSession> AcquireAsync(AtlasState state, RuntimeOptions? options = null, CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (state.RunningHost() is { } running)
                return new(state, null, running.InstanceId);
            try
            {
                var host = await AtlasHost.StartAsync(state, options, cancellationToken: cancellationToken);
                return new(state, host, host.Descriptor.InstanceId);
            }
            // Another program is starting or stopping its host. Attach when it is ready.
            catch (AtlasException ex) when (ex.Code == "already-running" && attempt < 50)
            { await Task.Delay(200, cancellationToken); }
        }
    }

    public async Task<string> CreateLinkAsync(CancellationToken cancellationToken = default)
    {
        using var client = HostClient.Connect(state);
        return await client.CreateLaunchLinkAsync(cancellationToken);
    }

    /// <summary>Call regularly. True means that another host took over, for example after an update, and
    /// the window needs a new link. A host that somebody stopped is not started again.</summary>
    public async Task<bool> FollowAsync()
    {
        if (owned is { StopRequested.IsCompleted: true })
            await ReleaseAsync();
        if (owned is not null || state.RunningHost() is not { } running || running.InstanceId == instance)
            return false;
        instance = running.InstanceId;
        return true;
    }

    private async ValueTask ReleaseAsync()
    {
        if (Interlocked.Exchange(ref owned, null) is { } host)
            await host.DisposeAsync();
    }
    public ValueTask DisposeAsync() => ReleaseAsync();
}
