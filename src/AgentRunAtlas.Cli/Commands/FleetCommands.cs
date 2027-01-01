using System.Net;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Hub;
using AgentRunAtlas.Hub.Auth;
using AgentRunAtlas.Node;
using AgentRunAtlas.Node.Sync;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Cli;

public sealed partial class AtlasCli
{
    private async Task<int> HubAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Required("action: up, enroll, nodes, approve, revoke, forget, open, status or stop");
        var state = HubSettings.Open(home);
        switch (action)
        {
            case "up":
                return await HubUpAsync(state, arguments, cancellationToken);
            case "enroll":
                arguments.Finish();
                var settings = HubSettings.Read(state) ?? throw new AtlasException("hub-not-started", "Start the hub once with `agentrunatlas hub up` first.");
                using (var certificate = HubSettings.Certificate(state))
                {
                    var ticket = new JoinTicket(HubSettings.Uri(settings.Address), HubSettings.Pin(certificate), new NodeRegistry(state, runtime.Clock).CreateCode());
                    await output.WriteLineAsync($"Run this once on the other computer within {NodeRegistry.CodeLifetime.TotalMinutes:0} minutes:\n\n  agentrunatlas node join {ticket}\n\nThen compare the fingerprint in `agentrunatlas hub nodes` and approve the node.");
                }
                return ExitCode.Success;
            case "nodes":
                return await HubNodesAsync(state, arguments.Flag("json"), arguments);
            case "approve" or "revoke":
                var registry = new NodeRegistry(state, runtime.Clock);
                var node = Node(registry, arguments.Required("NODE"));
                var yes = arguments.Flag("yes");
                arguments.Finish();
                bool approve = action == "approve";
                await output.WriteLineAsync($"{node.Name}  [{node.Id[..8]}]  fingerprint {node.Fingerprint}");
                if (!await ConfirmAsync(approve ? "Does the other computer show the same fingerprint?" : "Revoke this node? It cannot connect again with this identity.", yes))
                {
                    await output.WriteLineAsync("Nothing was changed. Use --yes to confirm.");
                    return ExitCode.Rejected;
                }
                if (!registry.SetState(node.Id, approve ? NodeState.Approved : NodeState.Revoked))
                    throw new AtlasException("node-revoked", "This node is revoked. It must join again as a new node.");
                await output.WriteLineAsync(approve ? $"Approved {node.Name}. It connects within one minute." : $"Revoked {node.Name}. Data that it already sent is kept; `agentrunatlas hub forget PROJECT` deletes it.");
                return ExitCode.Success;
            case "forget":
                return await HubForgetAsync(state, arguments, cancellationToken);
            case "open":
                var print = arguments.Flag("print");
                arguments.Finish();
                using (var client = HostClient.Connect(state))
                    return await ShowLinkAsync(client, print, cancellationToken);
            case "status":
                return await ShowStatusAsync(state, arguments, cancellationToken);
            case "stop":
                return await StopHostAsync(state, arguments, cancellationToken);
            default:
                throw new UsageException($"Unknown hub action: {action}");
        }
    }

    private async Task<int> HubUpAsync(AtlasState state, Arguments arguments, CancellationToken cancellationToken)
    {
        var (listen, address, port, noOpen, remote, days) = (arguments.Option("listen"), arguments.Option("address"), arguments.Number("port", 0, 65535), arguments.Flag("no-open"), arguments.Flag("allow-remote"),
            arguments.Number("retention-days", 1, 3650));
        var origin = Origin(arguments);
        arguments.Finish();
        var saved = HubSettings.Read(state) ?? HubSettings.Default;
        var endpoint = HubSettings.Endpoint(listen ?? saved.Listen);
        if (!IPAddress.IsLoopback(endpoint.Address) && !remote)
            throw new AtlasException("remote-not-allowed", $"{endpoint} is reachable from other computers. Add --allow-remote to accept signed node connections there.");
        // An any-address listener has no name that another computer can use.
        address ??= listen is null ? saved.Address : endpoint.Address.Equals(IPAddress.Any) || endpoint.Address.Equals(IPAddress.IPv6Any)
            ? throw new UsageException("Add --address HOST:PORT: the name or address that the other computers use.") : endpoint.ToString();
        if (endpoint.Port != 0)
            _ = HubSettings.Uri(address);
        var settings = saved with { Listen = endpoint.ToString(), Address = address, RetentionDays = days ?? saved.RetentionDays };
        await using var hub = await HubHost.StartAsync(state, settings, new() { Clock = runtime.Clock, RetentionDays = settings.RetentionDays }, port, origin, cancellationToken);
        if (endpoint.Port == 0) // Any free port: nodes can use it only until the hub stops.
            settings = settings with { Listen = hub.NodeEndpoint.ToString(), Address = hub.NodeEndpoint.ToString() };
        HubSettings.Save(state, settings);
        await output.WriteLineAsync($"AgentRunAtlas hub {LocalRuntime.Version}\n  dashboard  {hub.Descriptor.Address} (this computer only)\n  nodes      https://{hub.NodeEndpoint} (signed requests only), announced as {settings.Address}");
        using (var client = HostClient.Connect(state))
            await ShowLinkAsync(client, print: noOpen, cancellationToken);
        await output.WriteLineAsync("Add a computer with `agentrunatlas hub enroll`. Press Ctrl+C to stop.");
        try
        { await hub.StopRequested.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { }
        await output.WriteLineAsync("Stopping.");
        return ExitCode.Success;
    }

    private async Task<int> HubNodesAsync(AtlasState state, bool json, Arguments arguments)
    {
        arguments.Finish();
        var nodes = new NodeRegistry(state, runtime.Clock).Nodes();
        if (json)
            await WriteJsonAsync(nodes.Select(n => new { n.Id, n.Name, state = n.State.ToString().ToLowerInvariant(), n.Fingerprint, n.Version, n.EnrolledAt, n.LastSeenAt }));
        else if (nodes.Count == 0)
            await output.WriteLineAsync("No node joined yet. Create a code with `agentrunatlas hub enroll`.");
        else
            foreach (var node in nodes)
                await output.WriteLineAsync($"{node.Id[..8]}  {node.State.ToString().ToLowerInvariant(),-9} {node.Name}\n          fingerprint {node.Fingerprint}, last contact {node.LastSeenAt?.ToLocalTime().ToString("g") ?? "never"}");
        return ExitCode.Success;
    }

    private static RegisteredNode Node(NodeRegistry registry, string value)
    {
        var all = registry.Nodes();
        var matches = all.Where(n => n.Id == value || string.Equals(n.Name, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && value.Length >= 4)
            matches = [.. all.Where(n => n.Id.StartsWith(value, StringComparison.OrdinalIgnoreCase))];
        // A revoked node with the same name does not hide the current one.
        if (matches.Length > 1 && matches.Where(n => n.State != NodeState.Revoked).ToArray() is { Length: 1 } current)
            matches = current;
        return matches.Length == 1 ? matches[0] : throw new AtlasException(matches.Length == 0 ? "node-not-found" : "node-ambiguous",
            matches.Length == 0 ? "No node matches. `agentrunatlas hub nodes` lists them." : "More than one node matches. Use its identifier.");
    }

    private async Task<int> HubForgetAsync(AtlasState state, Arguments arguments, CancellationToken cancellationToken)
    {
        var (value, yes) = (arguments.Required("PROJECT"), arguments.Flag("yes"));
        arguments.Finish();
        var registry = new NodeRegistry(state, runtime.Clock);
        var matches = registry.Projects().Where(p => p.Id.StartsWith(value, StringComparison.OrdinalIgnoreCase) && value.Length >= 4 || string.Equals(p.Summary.Name, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new AtlasException(matches.Length == 0 ? "project-not-found" : "project-ambiguous", matches.Length == 0 ? "No project on this hub matches." : "More than one project matches. Use its identifier.");
        var project = matches[0];
        if (!await ConfirmAsync($"Delete everything that this hub stored for {project.Summary.Name} [{project.Id[..8]}]?", yes))
        {
            await output.WriteLineAsync("Nothing was changed. Use --yes to confirm.");
            return ExitCode.Rejected;
        }
        using (var client = HostClient.TryConnect(state))
            if (client is not null)
                await client.PostAsync("/control/forget?project=" + project.Id, null, cancellationToken);
            else
            {
                registry.Forget(project.Id);
                state.DeleteProjectData(AtlasId.Parse(project.Id));
            }
        await output.WriteLineAsync($"Deleted {project.Summary.Name} from the hub. If its computer still shares it, it arrives again; use `agentrunatlas node unshare` there.");
        return ExitCode.Success;
    }

    private async Task<int> NodeAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Required("action: join, share, unshare, status, rotate or leave");
        var state = State();
        switch (action)
        {
            case "join":
                return await JoinAsync(state, arguments, cancellationToken);
            case "share" or "unshare":
                var project = Project(state, arguments.Next());
                var yes = arguments.Flag("yes");
                arguments.Finish();
                var membership = Membership(state);
                bool share = action == "share";
                if (share && !await ConfirmAsync($"Send session metadata of {project.Name} to {membership.Hub.Authority}? This includes the project name, branch name, tool names, times and outcomes. Prompts, file names, plans and output stay here.", yes))
                {
                    await output.WriteLineAsync("Nothing was changed. Use --yes to confirm.");
                    return ExitCode.Rejected;
                }
                NodeSettings.Update(state, m => m is null ? null : m with { Shared = [.. m.Shared.Where(p => p != project.Id).Concat(share ? [project.Id] : [])] });
                await ReloadAsync(state, cancellationToken);
                await output.WriteLineAsync(share ? $"{project.Name} is shared with the hub." : $"{project.Name} is no longer sent. The hub keeps what it has; `agentrunatlas hub forget` deletes it there.");
                return ExitCode.Success;
            case "status":
                return await NodeStatusAsync(state, arguments, cancellationToken);
            case "rotate":
                arguments.Finish();
                _ = Membership(state);
                NodeSettings.Update(state, m => m is null ? null : m with { KeyCreatedAt = DateTimeOffset.UnixEpoch });
                await ReloadAsync(state, cancellationToken);
                await output.WriteLineAsync("The key is replaced at the next contact with the hub.");
                return ExitCode.Success;
            case "leave":
                arguments.Finish();
                NodeSettings.Delete(state);
                await ReloadAsync(state, cancellationToken);
                await output.WriteLineAsync("This computer left the hub and its key was deleted. Revoke the node on the hub with `agentrunatlas hub revoke`.");
                return ExitCode.Success;
            default:
                throw new UsageException($"Unknown node action: {action}");
        }
    }
    private static NodeMembership Membership(AtlasState state) => NodeSettings.Read(state) ?? throw new AtlasException("not-joined", "This computer has not joined a hub. Use `agentrunatlas node join`.");

    private async Task<int> JoinAsync(AtlasState state, Arguments arguments, CancellationToken cancellationToken)
    {
        var (text, name, yes) = (arguments.Required("TICKET"), (arguments.Option("name") ?? Environment.MachineName).Trim(), arguments.Flag("yes"));
        arguments.Finish();
        var ticket = JoinTicket.Parse(text) ?? throw new AtlasException("ticket-invalid", "This is not a complete join ticket. Copy the whole line from `agentrunatlas hub enroll`.");
        if (NodeSettings.Read(state) is { } old)
            throw new AtlasException("already-joined", $"This computer already joined {old.Hub.Authority}. Use `agentrunatlas node leave` first.");
        if (!await ConfirmAsync($"Join the hub at {ticket.Hub.Authority} as \"{name}\"? No project is shared until you choose one.", yes))
        {
            await output.WriteLineAsync("Nothing was changed. Use --yes to confirm.");
            return ExitCode.Rejected;
        }
        var key = NodeMembership.NewKey();
        var now = runtime.Clock.GetUtcNow();
        var membership = new NodeMembership(1, ticket.Hub, ticket.Pin, "", name, key, null, now, now, []);
        try
        {
            using var hub = new HubConnection(ticket.Hub, ticket.Pin);
            var answer = await hub.EnrollAsync(new(NodeProtocol.Version, ticket.Code, name, state.DeviceId.ToString(), Convert.ToBase64String(membership.PublicKey()), LocalRuntime.Version, NodeProtocol.Capabilities), cancellationToken);
            NodeSettings.Update(state, _ => membership with { NodeId = answer.NodeId });
        }
        catch (HubException ex) { throw new AtlasException(ex.Code, ex.Message, ex); }
        await ReloadAsync(state, cancellationToken);
        await output.WriteLineAsync($"Joined {ticket.Hub.Authority} as {name}.\n  fingerprint {NodeSignature.Fingerprint(membership.PublicKey())}\n\nThe hub's owner must compare this fingerprint and run `agentrunatlas hub approve \"{name}\"`.\nChoose what to send with `agentrunatlas node share PROJECT`.");
        return ExitCode.Success;
    }

    private async Task<int> NodeStatusAsync(AtlasState state, Arguments arguments, CancellationToken cancellationToken)
    {
        var json = arguments.Flag("json");
        arguments.Finish();
        var membership = Membership(state);
        using var client = HostClient.TryConnect(state);
        var status = client is null ? null : await client.GetAsync<NodeAgentStatus>("/control/node", cancellationToken);
        if (json)
        {
            await WriteJsonAsync(new { hub = membership.Hub, membership.Name, membership.NodeId, fingerprint = NodeSignature.Fingerprint(membership.PublicKey()), membership.Shared, running = client is not null, status });
            return ExitCode.Success;
        }
        await output.WriteLineAsync($"{membership.Name} at {membership.Hub.Authority}\n  fingerprint {NodeSignature.Fingerprint(membership.PublicKey())}\n  state       {(status is null ? "not running (start with `agentrunatlas up`)" : status.State)}{(status?.Error is { } problem ? " - " + problem : "")}");
        var names = state.Registry.Read().ToDictionary(p => p.Id, p => p.Name);
        foreach (var id in membership.Shared)
        {
            var progress = status?.Projects.FirstOrDefault(p => p.ProjectId == id);
            await output.WriteLineAsync($"  {names.GetValueOrDefault(id, id.ToString("D")[..8])}  {(progress is null ? "waiting" : $"{progress.Acknowledged} of {progress.High} events accepted{(progress.Problem is null ? "" : " - " + progress.Problem)}")}");
        }
        if (membership.Shared.Count == 0)
            await output.WriteLineAsync("  No project is shared. Use `agentrunatlas node share PROJECT`.");
        return ExitCode.Success;
    }

    private static Uri? Origin(Arguments arguments) => arguments.Option("public-origin") is not { } text ? null : Uri.TryCreate(text, UriKind.Absolute, out var origin) && LocalRequestPolicy.IsPublicOrigin(origin)
        ? origin : throw new UsageException("--public-origin must be an https address without a path, for example https://atlas.example.net.");
}
