using AgentRunAtlas.Host.State;

namespace AgentRunAtlas.Host.Tests;

/// <summary>The desktop window's host lifecycle, without a window.</summary>
public sealed class HostSessionTests : IDisposable
{
    private readonly Workspace work = new();
    public void Dispose() => work.Dispose();

    [Fact]
    public async Task Window_owns_the_host_that_it_started_and_releases_it()
    {
        var state = work.State();
        await using (var session = await HostSession.AcquireAsync(state, work.Options))
        {
            Assert.True(session.OwnsHost);
            Assert.StartsWith("http://127.0.0.1:", await session.CreateLinkAsync());
            // A second window shares the host and leaves it running.
            await using (var second = await HostSession.AcquireAsync(state, work.Options))
                Assert.False(second.OwnsHost);
            Assert.NotNull(state.RunningHost());
            Assert.False(await session.FollowAsync());
        }
        Assert.Null(state.RunningHost());
    }

    [Fact]
    public async Task Attached_window_follows_a_restarted_host_and_never_stops_it()
    {
        var state = work.State();
        var host = await AtlasHost.StartAsync(state, work.Options, 0);
        await using (var session = await HostSession.AcquireAsync(state, work.Options))
        {
            Assert.False(session.OwnsHost);
            await host.DisposeAsync();
            // Somebody stopped the host, so the window does not start another one.
            Assert.False(await session.FollowAsync());
            Assert.Null(state.RunningHost());
            Assert.Equal("not-running", (await Assert.ThrowsAsync<AtlasException>(() => session.CreateLinkAsync())).Code);
            host = await AtlasHost.StartAsync(state, work.Options, 0);
            Assert.True(await session.FollowAsync());
            Assert.False(await session.FollowAsync());
        }
        Assert.NotNull(state.RunningHost());
        await host.DisposeAsync();
    }

    [Fact]
    public async Task Stop_command_ends_an_owned_host_and_several_windows_agree_on_one()
    {
        var state = work.State();
        var sessions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => HostSession.AcquireAsync(state, work.Options)));
        var owner = Assert.Single(sessions, s => s.OwnsHost);
        using (var client = HostClient.Connect(state))
            await client.PostAsync("/control/stop", null, default);
        await Workspace.EventuallyAsync(async () =>
        {
            await owner.FollowAsync();
            return owner.OwnsHost;
        }, owns => !owns);
        Assert.Null(state.RunningHost());
        foreach (var session in sessions)
            await session.DisposeAsync();
    }
}
