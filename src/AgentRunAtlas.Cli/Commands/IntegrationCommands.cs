using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentRunAtlas.Api.Panel;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Providers.Generic;

namespace AgentRunAtlas.Cli;

public sealed partial class AtlasCli
{
    /// <summary>Called by Claude Code for an installed hook. The payload can contain prompts and
    /// arguments, so it is reduced to metadata in this process and is never logged or sent anywhere.
    /// The event goes straight to the project's private queue, so it works without a running host.</summary>
    private async Task RunHookAsync(IReadOnlyList<string> args)
    {
        try
        {
            var arguments = new Arguments(args.Skip(1));
            if (arguments.Next() != "claude")
                return;
            var stateHome = arguments.Option("home") ?? home ?? AtlasState.DefaultHome();
            if (!AtlasState.Exists(stateHome))
                return;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var buffer = new MemoryStream();
            await using var stream = openInput();
            var chunk = new byte[16 * 1024];
            int count;
            while ((count = await stream.ReadAsync(chunk, limit.Token)) != 0)
            {
                if (buffer.Length + count > ClaudeHookNormalizer.MaxBytes)
                    return;
                buffer.Write(chunk, 0, count);
            }
            var state = AtlasState.Open(stateHome);
            foreach (var project in state.Registry.Read().OrderByDescending(p => p.Root.Length))
            {
                var observation = ClaudeHookNormalizer.Normalize(buffer.ToArray(), state.DeviceId, project.ProjectId, project.Root, state.OwnerKey, runtime.Clock.GetUtcNow());
                if (observation is null)
                    continue;
                using var journal = new IngressJournal(ProjectRuntime.IngressPath(state.ProjectDirectory(project.ProjectId)), state.DeviceId, project.ProjectId, state.OwnerKey);
                journal.Append(observation);
                return;
            }
        }
        catch (Exception)
        {
            // Deliberate: monitoring must never interrupt the agent that it observes.
        }
    }

    private async Task<int> HooksAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Required("action: install or uninstall");
        if (arguments.Required("agent: claude") != "claude")
            throw new UsageException("Only Claude Code hooks are supported.");
        if (action is not ("install" or "uninstall"))
            throw new UsageException($"Unknown hooks action: {action}");
        var root = ProjectRegistry.Canonicalize(arguments.Next() ?? ".");
        var (apply, shared) = (arguments.Flag("apply"), arguments.Flag("shared"));
        arguments.Finish();
        var state = State();
        if (action == "install" && !state.Registry.Read().Any(p => ProjectRegistry.SamePath(p.Root, root)))
            throw new AtlasException("project-not-found", "Approve the project first with `agentrunatlas watch` or `agentrunatlas projects add`.");
        var path = Path.Combine(root, ".claude", shared ? "settings.json" : "settings.local.json");
        string? before = File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : null;
        JsonObject settings;
        try
        { settings = before is null ? [] : JsonNode.Parse(before, documentOptions: new() { MaxDepth = 64 }) as JsonObject ?? throw new JsonException(); }
        catch (JsonException ex) { throw new AtlasException("settings-invalid", $"{path} is not a valid JSON object. Nothing was changed.", ex); }
        var (file, prefix) = Self();
        ClaudeHookSettings.Update(settings, install: action == "install", file, [.. prefix, "hook", "claude", "--home", state.Home]);
        var after = settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
        if (before is null && action == "uninstall" || before is not null && JsonNode.DeepEquals(JsonNode.Parse(before), settings))
        {
            await output.WriteLineAsync("No change is needed.");
            return ExitCode.Success;
        }
        await output.WriteLineAsync($"File: {path}\n");
        var old = (before ?? "").Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
        foreach (var line in after.TrimEnd('\n').Split('\n'))
            await output.WriteLineAsync((old.Contains(line) ? "  " : "+ ") + line);
        await output.WriteLineAsync("\nThe hook sends tool names, times and outcomes to this computer's Atlas state only.");
        if (!await ConfirmAsync("Write this file?", apply))
        {
            await output.WriteLineAsync("Nothing was written. Use --apply to write the file.");
            return ExitCode.Success;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) != before : before is not null)
            throw new AtlasException("settings-changed", $"{path} changed in the meantime. Nothing was written; run the command again.");
        var temporary = path + ".atlas-tmp";
        await File.WriteAllTextAsync(temporary, after, cancellationToken);
        File.Move(temporary, path, overwrite: true);
        await output.WriteLineAsync(action == "install" ? "Installed. New Claude Code sessions use the hook." : "Removed.");
        return ExitCode.Success;
    }

    private async Task<int> EmitAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var state = State();
        var project = Project(state, arguments.Option("project"));
        var file = arguments.Next();
        var streaming = arguments.Flag("stream");
        arguments.Finish();
        if (streaming)
            return file is null ? await EmitStreamAsync(state, project, cancellationToken) : throw new UsageException("--stream reads standard input, not a file.");
        byte[] body;
        if (file is not null)
            body = await File.ReadAllBytesAsync(file, cancellationToken);
        else
        {
            using var buffer = new MemoryStream();
            await using var stream = openInput();
            await stream.CopyToAsync(buffer, cancellationToken);
            body = buffer.ToArray();
        }
        var (envelope, problem) = IngressEnvelope.Parse(body);
        if (envelope is null)
            throw new AtlasException(problem!, "The event was rejected. See docs/integrations/generic-events.md.");
        using var normalizer = new IngressNormalizer(state.DeviceId, project.ProjectId, project.Root, state.OwnerKey);
        using var journal = new IngressJournal(ProjectRuntime.IngressPath(state.ProjectDirectory(project.ProjectId)), state.DeviceId, project.ProjectId, state.OwnerKey);
        var result = journal.Append(normalizer.Normalize(envelope));
        await output.WriteLineAsync(result.ToString().ToLowerInvariant());
        return result is IngressCommit.Committed or IngressCommit.Replayed ? ExitCode.Success : ExitCode.Rejected;
    }

    /// <summary>One event on each line until the input ends. An integration can keep one process
    /// open instead of starting one for each event. A bad line is counted and does not stop the rest.</summary>
    private async Task<int> EmitStreamAsync(AtlasState state, ProjectRegistration project, CancellationToken cancellationToken)
    {
        using var normalizer = new IngressNormalizer(state.DeviceId, project.ProjectId, project.Root, state.OwnerKey);
        using var journal = new IngressJournal(ProjectRuntime.IngressPath(state.ProjectDirectory(project.ProjectId)), state.DeviceId, project.ProjectId, state.OwnerKey);
        int accepted = 0, rejected = 0;
        var line = new MemoryStream();
        bool oversized = false;
        async Task CommitAsync()
        {
            var text = line.ToArray().AsMemory();
            line.SetLength(0);
            var skip = oversized;
            oversized = false;
            if (!skip && text.Span.Trim(" \t\r"u8).IsEmpty)
                return;
            var (envelope, problem) = skip ? (null, "payload-too-large") : IngressEnvelope.Parse(text);
            if (envelope is not null)
                problem = journal.Append(normalizer.Normalize(envelope)) switch { IngressCommit.Conflict => "conflicting-event", IngressCommit.Capacity => "capacity", _ => null };
            if (problem is null)
                accepted++;
            else if (rejected++ < 20)
                await error.WriteLineAsync($"Rejected: {problem}");
        }
        await using var stream = openInput();
        var chunk = new byte[16 * 1024];
        int count;
        while ((count = await stream.ReadAsync(chunk, cancellationToken)) != 0)
        {
            var rest = chunk.AsMemory(0, count);
            while (!rest.IsEmpty)
            {
                var end = rest.Span.IndexOf((byte)'\n');
                var part = end < 0 ? rest : rest[..end];
                if (oversized || line.Length + part.Length > IngressEnvelope.MaxBytes)
                    (oversized, _) = (true, line.Seek(0, SeekOrigin.Begin));
                else
                    line.Write(part.Span);
                if (end < 0)
                    break;
                await CommitAsync();
                rest = rest[(end + 1)..];
            }
        }
        await CommitAsync();
        await output.WriteLineAsync($"{accepted} accepted, {rejected} rejected");
        return rejected == 0 ? ExitCode.Success : ExitCode.Rejected;
    }

    private async Task<int> TokenAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var state = State();
        var project = Project(state, arguments.Option("project"));
        var minutes = arguments.Number("minutes", 1, 720) ?? 60;
        arguments.Finish();
        using var client = HostClient.Connect(state);
        var result = await client.PostAsync($"/control/token?project={project.Id:D}&minutes={minutes}", null, cancellationToken);
        await output.WriteLineAsync($"Endpoint: {client.Host.Address}api/v1/projects/{project.Id:D}/events\nToken ({minutes} minutes, this project, ingestion only):\n{result!.Value.GetProperty("token").GetString()}");
        return ExitCode.Success;
    }

    private async Task<int> PanelAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var state = State();
        var project = Project(state, arguments.Option("project"));
        var (json, follow) = (arguments.Flag("json"), arguments.Flag("follow"));
        var herdr = arguments.Flag("herdr") ? HerdrReporter.Create() ?? throw new AtlasException("not-in-herdr", "--herdr works only inside a Herdr pane (HERDR_ENV and HERDR_PANE_ID are not set).") : null;
        var interval = TimeSpan.FromSeconds(arguments.Number("interval", 1, 60) ?? 2);
        arguments.Finish();
        long last = -1;
        string? shown = null;
        while (true)
        {
            PanelDocument? panel = null;
            try
            {
                using var client = HostClient.Connect(state);
                panel = await client.GetAsync<PanelDocument>($"/api/v1/projects/{project.Id:D}/panel", cancellationToken);
            }
            catch (AtlasException) when (follow) { }
            // A restarted host continues the same stored sequence, so an older reply is a stale one.
            if (panel is null || panel.Sequence >= last)
            {
                last = panel?.Sequence ?? last;
                var text = json ? JsonSerializer.Serialize(panel is null ? new { schema = PanelFeed.Schema, projectId = project.Id.ToString("D"), offline = true } : (object)panel, JsonSerializerOptions.Web)
                    : panel is null ? $"{project.Name}: no host is running" : Render(panel);
                var identity = panel is null ? text : JsonSerializer.Serialize(panel with { GeneratedAt = default });
                if (identity != shown)
                    await output.WriteLineAsync(text);
                shown = identity;
                if (herdr is not null)
                    await herdr.ReportAsync(panel?.Headline ?? "offline", interval, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            if (!follow)
                return ExitCode.Success;
            await Task.Delay(interval, cancellationToken);
        }
        static string Render(PanelDocument panel)
        {
            var text = new StringBuilder($"{panel.ProjectName}: {panel.Headline}\n");
            foreach (var row in panel.Rows)
                text.Append($"  {row.Label,-9} {row.Value}\n");
            foreach (var s in panel.Sessions)
                text.Append($"  {(s.Tone == "attention" ? "!" : s.Tone == "active" ? "*" : " ")} {s.Label,-18} {s.Status}{(s.Detail is null ? "" : " " + s.Detail)}\n");
            return text.ToString().TrimEnd('\n');
        }
    }
}

/// <summary>Adds or removes only the entries that belong to Atlas. Every other setting stays.</summary>
internal static class ClaudeHookSettings
{
    public static void Update(JsonObject settings, bool install, string command, string[] arguments)
    {
        if (settings["hooks"] is { } existing and not JsonObject)
            throw new AtlasException("settings-invalid", "The hooks setting is not a JSON object. Nothing was changed.");
        var hooks = settings["hooks"] as JsonObject;
        if (hooks is null)
        {
            if (!install)
                return;
            settings["hooks"] = hooks = [];
        }
        foreach (var (name, groups) in hooks.ToArray())
        {
            if (groups is not JsonArray list)
                continue;
            foreach (var group in list.OfType<JsonObject>().ToArray())
                if (group["hooks"] is JsonArray handlers)
                {
                    foreach (var handler in handlers.Where(IsOurs).ToArray())
                        handlers.Remove(handler);
                    if (handlers.Count == 0)
                        list.Remove(group);
                }
            if (list.Count == 0)
                hooks.Remove(name);
        }
        if (install)
            foreach (var name in ClaudeHookNormalizer.SupportedEvents)
            {
                if (hooks[name] is not JsonArray list)
                    hooks[name] = list = [];
                var handler = new JsonObject { ["type"] = "command", ["command"] = command, ["args"] = new JsonArray([.. arguments.Select(a => (JsonNode)a)]), ["timeout"] = 10 };
                // Session end runs while the agent exits, so a background process could be lost.
                if (name != "SessionEnd")
                    handler["async"] = true;
                list.Add(new JsonObject { ["hooks"] = new JsonArray(handler) });
            }
        if (hooks.Count == 0)
            settings.Remove("hooks");
    }

    private static bool IsOurs(JsonNode? node) => node is JsonObject handler && handler["args"] is JsonArray { Count: >= 2 } args && handler["command"] is JsonValue &&
        args.Select(a => a is JsonValue v && v.TryGetValue<string>(out var text) ? text : null).ToArray() is var values &&
        Array.IndexOf(values, "hook") is >= 0 and var index && index + 1 < values.Length && values[index + 1] == "claude" &&
        (Path.GetFileNameWithoutExtension(handler["command"]!.ToString()) is "agentrunatlas" || values[..index].Any(v => v is not null && Path.GetFileName(v) == "agentrunatlas.dll"));
}
