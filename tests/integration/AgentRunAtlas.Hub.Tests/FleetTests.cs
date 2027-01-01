using System.Text.RegularExpressions;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Host.Tests;
using AgentRunAtlas.Node.Sync;
using Xunit;

namespace AgentRunAtlas.Hub.Tests;

/// <summary>Real hosts that monitor synthetic logs and synchronize through a real hub, driven by the
/// same commands that a person uses.</summary>
public sealed class FleetTests
{
    private static Workspace Computer()
    {
        var workspace = new Workspace();
        workspace.Options = workspace.Options with
        {
            Node = new NodeTiming { Heartbeat = TimeSpan.FromMilliseconds(200), Sync = TimeSpan.FromMilliseconds(50), MinBackoff = TimeSpan.FromMilliseconds(50), MaxBackoff = TimeSpan.FromMilliseconds(200) }
        };
        return workspace;
    }
    private static async Task OkAsync(Task<(int Code, string Output, string Error)> command)
    {
        var (code, output, error) = await command;
        Assert.True(code == 0, output + error);
    }
    private static async Task JoinAsync(Workspace hub, Workspace computer, string name)
    {
        var (_, enrolled, _) = await hub.CliAsync("hub", "enroll");
        var ticket = Regex.Match(enrolled, @"atlas-join-1\.\S+").Value;
        await OkAsync(computer.CliAsync("node", "join", ticket, "--name", name, "--yes"));
        await OkAsync(hub.CliAsync("hub", "approve", name, "--yes"));
    }

    [Fact]
    public async Task TwoComputersReachOneHubAndContinueAfterAnInterruption()
    {
        using var home = new Workspace();
        using var laptop = Computer();
        using var desktop = Computer();
        var hubState = HubSettings.Open(home.Home);
        var settings = HubSettings.Default with { Listen = "127.0.0.1:0" };
        var hub = await HubHost.StartAsync(hubState, settings, port: 0);
        settings = settings with { Listen = hub.NodeEndpoint.ToString(), Address = hub.NodeEndpoint.ToString() };
        HubSettings.Save(hubState, settings);

        string app = laptop.Project("secret-folder"), api = desktop.Project("api"), local = desktop.Project("local-only");
        var laptopState = laptop.Approve();
        laptopState.Registry.Add(app, [ProviderLog.Claude], DateTimeOffset.UtcNow, "app");
        var desktopState = desktop.Approve(api, local);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), hidden = Guid.NewGuid();
        laptop.Claude(app, first, "assistant", new[] { Workspace.Use("a", "Edit", new { file_path = Path.Combine(app, "src", "main.cs") }) }, "tool_use");
        desktop.Claude(api, second, "assistant", new[] { Workspace.Use("b", "Bash") }, "tool_use");
        desktop.Claude(local, hidden, "assistant", new[] { Workspace.Use("c", "Bash") }, "tool_use");

        await using var one = await AtlasHost.StartAsync(laptopState, laptop.Options, 0);
        await using var two = await AtlasHost.StartAsync(desktopState, desktop.Options, 0);
        await JoinAsync(home, laptop, "laptop");
        await JoinAsync(home, desktop, "desktop");
        await OkAsync(laptop.CliAsync("node", "share", "app", "--yes"));
        await OkAsync(desktop.CliAsync("node", "share", "api", "--yes"));

        var status = await Workspace.EventuallyAsync(() => Task.FromResult(hub.Runtime.Status()), s => s.Projects.Count == 2 && s.Projects.All(p => p.Sessions.Total == 1) && s.Nodes.All(n => n.State == "online" && n.Lag == 0));
        Assert.Equal(["api", "app"], status.Projects.Select(p => p.Name));
        Assert.Equal(status.Nodes.Single(n => n.Name == "laptop").Id, status.Projects.Single(p => p.Name == "app").NodeId);
        var exported = System.Text.Encoding.UTF8.GetString(hub.Runtime.Export(status.Projects[1].Id, null)!.Content) + System.Text.Json.JsonSerializer.Serialize(status);
        foreach (var secret in new[] { "main.cs", "secret-folder", "local-only", "PRIVATE" })
            Assert.DoesNotContain(secret, exported);
        Assert.Contains("online", (await home.CliAsync("hub", "status")).Output);

        // The hub is away. Local monitoring continues and nothing is lost.
        await hub.DisposeAsync();
        for (int i = 0; i < 300; i++)
            laptop.Claude(app, first, i % 2 == 0 ? "user" : "assistant", i % 2 == 0 ? new[] { Workspace.Result(i == 0 ? "a" : "t" + (i - 1)) } : new[] { Workspace.Use("t" + i, "Bash") }, i % 2 == 0 ? null : "tool_use");
        var project = one.Runtime.Status().Projects.Single();
        await Workspace.EventuallyAsync(async () => (await laptop.CliAsync("node", "status")).Output, o => o.Contains("retrying", StringComparison.Ordinal));
        var node = (IActivityOutbox)one.Runtime;
        var high = await Workspace.EventuallyAsync(() => Task.FromResult(node.ReadActivity(Guid.Parse(project.Id), 0, 1)!.HighWatermark), h => h >= 300);

        hub = await HubHost.StartAsync(hubState, settings, port: 0);
        try
        {
            var synced = await Workspace.EventuallyAsync(() => Task.FromResult(hub.Runtime.Status()), s => s.Nodes.Single(n => n.Name == "laptop") is { Lag: 0, State: "online" } n && n.AcknowledgedSequence >= high);
            Assert.Equal(0, synced.Nodes.Sum(n => n.Gaps));
            var here = one.Runtime.Activity(project.Id, 0, 1000, null)!.Items.Select(a => (a.Signal, a.CallId, a.SourceAt)).ToArray();
            var there = hub.Runtime.Activity(project.Id, 0, 1000, null)!.Items.Select(a => (a.Signal, a.CallId, a.SourceAt)).ToArray();
            Assert.Equal(here, there[..here.Length]);

            // Sharing ends, a key is replaced and a revoked computer is refused.
            await OkAsync(desktop.CliAsync("node", "unshare", "api"));
            var before = (await laptop.CliAsync("node", "status")).Output.Split('\n')[1];
            await OkAsync(laptop.CliAsync("node", "rotate"));
            await Workspace.EventuallyAsync(async () => (await laptop.CliAsync("node", "status")).Output, o => !o.Contains(before, StringComparison.Ordinal) && o.Contains("connected", StringComparison.Ordinal));
            await OkAsync(home.CliAsync("hub", "revoke", "laptop", "--yes"));
            await Workspace.EventuallyAsync(async () => (await laptop.CliAsync("node", "status")).Output, o => o.Contains("rejected", StringComparison.Ordinal) && o.Contains("revoked", StringComparison.Ordinal));
            await OkAsync(laptop.CliAsync("node", "leave"));
            Assert.Equal(1, (await laptop.CliAsync("node", "status")).Code);
            await OkAsync(home.CliAsync("hub", "forget", "app", "--yes"));
            Assert.Equal("api", Assert.Single(hub.Runtime.Status().Projects).Name);
        }
        finally { await hub.DisposeAsync(); }
    }

    [Fact]
    public async Task LostRotationAnswerDoesNotLockTheComputerOut()
    {
        using var home = new Workspace();
        using var laptop = Computer();
        var hubState = HubSettings.Open(home.Home);
        await using var hub = await HubHost.StartAsync(hubState, HubSettings.Default with { Listen = "127.0.0.1:0" }, port: 0);
        HubSettings.Save(hubState, HubSettings.Default with { Address = hub.NodeEndpoint.ToString() });
        await JoinAsync(home, laptop, "laptop");
        // The hub accepted a new key, and the computer stopped before it read the answer.
        var state = laptop.Approve(laptop.Project("app"));
        var pending = Node.NodeMembership.NewKey();
        var membership = NodeSettings.Update(state, m => m! with { PendingKey = pending })!;
        using (var key = Node.NodeMembership.Import(pending))
            Assert.True(hub.Runtime.Registry.ReplaceKey(membership.NodeId, key.ExportSubjectPublicKeyInfo()));
        await using var host = await AtlasHost.StartAsync(state, laptop.Options, 0);
        await Workspace.EventuallyAsync(async () => (await laptop.CliAsync("node", "status")).Output, o => o.Contains("connected", StringComparison.Ordinal));
        Assert.Null(NodeSettings.Read(state)!.PendingKey);
        Assert.Equal(pending, NodeSettings.Read(state)!.PrivateKey);
    }

    [Fact]
    public async Task HubRefusesARemoteListenerWithoutConsentAndANameForEveryAddress()
    {
        using var home = new Workspace();
        var (code, _, error) = await home.CliAsync("hub", "up", "--listen", "0.0.0.0:0");
        Assert.Equal(1, code);
        Assert.Contains("remote-not-allowed", error);
        Assert.Equal(2, (await home.CliAsync("hub", "up", "--listen", "0.0.0.0:0", "--allow-remote")).Code);
        Assert.Contains("hub-not-started", (await home.CliAsync("hub", "enroll")).Error);
        Assert.Equal(4, (await home.CliAsync("node", "join", new Node.JoinTicket(new("https://127.0.0.1:1/"), new string('a', 64), new string('b', 64)).ToString())).Code);
    }
}
