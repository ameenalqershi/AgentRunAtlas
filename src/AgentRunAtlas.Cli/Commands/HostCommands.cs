using System.Diagnostics;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;

namespace AgentRunAtlas.Cli;

public sealed partial class AtlasCli
{
    private static IReadOnlyList<ProviderLog>? ParseLogs(string? value) => value?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) switch
    {
        null => null,
        ["none"] => [],
        { Length: > 0 } names => [.. names.Select(n => n switch { "claude" => ProviderLog.Claude, "codex" => ProviderLog.Codex, _ => throw new UsageException($"Unknown log: {n}. Use claude, codex or none.") }).Distinct()],
        _ => throw new UsageException("Use --logs claude,codex or --logs none.")
    };

    private async Task<ProjectRegistration> RegisterAsync(AtlasState state, string path, IReadOnlyList<ProviderLog>? logs, string? name, bool yes)
    {
        var root = ProjectRegistry.Canonicalize(path);
        var existing = state.Registry.Read().FirstOrDefault(p => ProjectRegistry.SamePath(p.Root, root));
        if (logs is null && existing is null)
        {
            // Reading an agent log is a separate decision from monitoring a directory.
            await output.WriteLineAsync($"Project: {root}");
            await output.WriteLineAsync($"Atlas can read these agent logs and keep only metadata (tool names, times, outcomes):\n  Claude Code  {runtime.ResolveClaudeRoot()}\n  Codex CLI    {runtime.ResolveCodexRoot()}\nOnly sessions whose working directory is in this project are used. Prompts, arguments and output are never stored.");
            logs = await ConfirmAsync("Read these logs for this project?", yes) ? [ProviderLog.Claude, ProviderLog.Codex] : [];
            if (logs.Count == 0)
                await output.WriteLineAsync("No agent log was approved. Use `--logs claude,codex` to approve them.");
        }
        return state.Registry.Add(root, logs ?? [], runtime.Clock.GetUtcNow(), name);
    }

    private async Task<int> WatchAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var path = arguments.Next() ?? ".";
        var (logs, name, port, noOpen, yes) = (ParseLogs(arguments.Option("logs")), arguments.Option("name"), arguments.Number("port", 0, 65535), arguments.Flag("no-open"), arguments.Flag("yes"));
        var origin = Origin(arguments);
        arguments.Finish();
        var state = State();
        var project = await RegisterAsync(state, path, logs, name, yes);
        using (var running = HostClient.TryConnect(state))
            if (running is not null)
            {
                await running.PostAsync("/control/reload", null, cancellationToken);
                await output.WriteLineAsync($"Added {project.Name} to the running host (process {running.Host.ProcessId}).");
                return await ShowLinkAsync(running, print: noOpen, cancellationToken);
            }
        return await ServeAsync(state, port, origin, noOpen, cancellationToken);
    }

    private async Task<int> UpAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var (port, noOpen, detach) = (arguments.Number("port", 0, 65535), arguments.Flag("no-open"), arguments.Flag("detach"));
        var origin = Origin(arguments);
        arguments.Finish();
        var state = State();
        if (state.Registry.Read().Count == 0)
            throw new AtlasException("no-projects", "No project is approved. Start with `agentrunatlas watch PATH`.");
        using (var running = HostClient.TryConnect(state))
            if (running is not null)
            {
                await running.PostAsync("/control/reload", null, cancellationToken);
                await output.WriteLineAsync($"The host is already running (process {running.Host.ProcessId}).");
                return ExitCode.Success;
            }
        return detach ? await DetachAsync(state, port, origin, cancellationToken) : await ServeAsync(state, port, origin, noOpen, cancellationToken);
    }

    private async Task<int> ServeAsync(AtlasState state, int? port, Uri? origin, bool noOpen, CancellationToken cancellationToken)
    {
        await using var host = await AtlasHost.StartAsync(state, runtime, port, cancellationToken, origin);
        await output.WriteLineAsync($"AgentRunAtlas {LocalRuntime.Version} is listening on {host.Descriptor.Address} (this computer only).");
        foreach (var project in host.Runtime.Status().Projects)
            await output.WriteLineAsync($"  {project.Name}  {Describe(project)}");
        using (var client = HostClient.Connect(state))
            await ShowLinkAsync(client, print: noOpen, cancellationToken);
        await output.WriteLineAsync("Press Ctrl+C to stop.");
        try
        { await host.StopRequested.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { }
        await output.WriteLineAsync("Stopping.");
        return ExitCode.Success;
    }

    private static (string File, string[] Prefix) Self() => Environment.ProcessPath is { } path && Path.GetFileNameWithoutExtension(path) != "dotnet"
        ? (path, []) : (Environment.ProcessPath ?? throw new AtlasException("self-unknown", "The agentrunatlas program path is unknown."), [Path.Combine(AppContext.BaseDirectory, "agentrunatlas.dll")]);

    private async Task<int> DetachAsync(AtlasState state, int? port, Uri? origin, CancellationToken cancellationToken)
    {
        var (file, prefix) = Self();
        var start = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, CreateNoWindow = true, WorkingDirectory = state.Home };
        foreach (var argument in prefix.Concat(["up", "--no-open"]).Concat(port is null ? [] : ["--port", port.Value.ToString()]).Concat(origin is null ? [] : ["--public-origin", origin.ToString()]))
            start.ArgumentList.Add(argument);
        start.Environment[AtlasState.HomeVariable] = state.Home;
        start.Environment["ATLAS_DETACHED"] = "1";
        using var process = Process.Start(start) ?? throw new AtlasException("start-failed", "The background host did not start.");
        process.StandardInput.Close();
        for (int i = 0; i < 150; i++)
        {
            await Task.Delay(100, cancellationToken);
            if (state.RunningHost() is { } host && host.ProcessId == process.Id)
            {
                await output.WriteLineAsync($"The host runs in the background (process {process.Id}) at {host.Address}. Use `agentrunatlas open` or `agentrunatlas stop`.");
                return ExitCode.Success;
            }
            if (process.HasExited)
                throw new AtlasException("start-failed", "The background host stopped: " + (await process.StandardError.ReadToEndAsync(cancellationToken)).Trim());
        }
        throw new AtlasException("start-timeout", "The background host did not become ready in 15 seconds.");
    }

    private async Task<int> OpenAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var print = arguments.Flag("print");
        arguments.Finish();
        using var client = HostClient.Connect(State());
        return await ShowLinkAsync(client, print, cancellationToken);
    }

    private async Task<int> ShowLinkAsync(HostClient client, bool print, CancellationToken cancellationToken)
    {
        var url = await client.CreateLaunchLinkAsync(cancellationToken);
        if (!print && interactive && OpenBrowser(url))
            await output.WriteLineAsync("The dashboard was opened in your browser.");
        else
            await output.WriteLineAsync($"Open this link once within 2 minutes:\n  {url}");
        return ExitCode.Success;
    }

    private static bool OpenBrowser(string url)
    {
        var (program, arguments) = OperatingSystem.IsWindows() ? ("rundll32.exe", new[] { "url.dll,FileProtocolHandler", url }) : OperatingSystem.IsMacOS() ? ("open", [url]) : ("xdg-open", new[] { url });
        try
        {
            if (!OperatingSystem.IsWindows() && LocalRuntime.FindOnPath(program) is null)
                return false;
            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    private static string Describe(ProjectSummaryDto project)
    {
        var s = project.Sessions;
        var text = $"{s.Total} sessions: {s.Active} active, {s.Idle} idle, {s.Unknown} unknown, {s.Ended} ended";
        return s.NeedsAttention == 0 ? text : text + $", {s.NeedsAttention} waiting for you";
    }

    private Task<int> StatusAsync(Arguments arguments, CancellationToken cancellationToken) => ShowStatusAsync(State(), arguments, cancellationToken);
    private async Task<int> ShowStatusAsync(AtlasState state, Arguments arguments, CancellationToken cancellationToken)
    {
        var json = arguments.Flag("json");
        arguments.Finish();
        using var client = HostClient.TryConnect(state);
        if (client is null)
        {
            await (json ? WriteJsonAsync(new { running = false }) : output.WriteLineAsync("No host is running."));
            return ExitCode.NotRunning;
        }
        var status = await client.GetAsync<HostStatusDto>("/api/v1/status", cancellationToken);
        if (json)
        {
            await WriteJsonAsync(new { running = true, processId = client.Host.ProcessId, address = client.Host.Address, status });
            return ExitCode.Success;
        }
        await output.WriteLineAsync($"Running: {client.Host.Address} (process {client.Host.ProcessId}, version {status.Version}, since {status.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)})");
        foreach (var node in status.Nodes)
            await output.WriteLineAsync($"\nnode {node.Name}  {node.State}, {node.Lag} events behind{string.Concat(node.Reasons.Select(r => "\n  " + r))}");
        foreach (var project in status.Projects)
        {
            await output.WriteLineAsync($"\n{project.Name}  [{project.Id[..8]}]\n  {Describe(project)}");
            foreach (var source in project.Sources)
                await output.WriteLineAsync($"  {source.Source,-8} {Words(source.State)}{(source.Detail is null ? "" : " - " + source.Detail)}");
            if (project.Git is { State: "ready" } git)
                await output.WriteLineAsync($"  git      {git.Branch ?? "detached"}, {git.ChangedEntries} changed");
            if (project.Plan is { State: not "missing" } plan)
                await output.WriteLineAsync($"  plan     {plan.State}, {plan.TasksDone}/{plan.Tasks} done{(plan.Error is null ? "" : $" - {plan.Error} on line {plan.ErrorLine}")}");
        }
        return ExitCode.Success;
    }

    /// <summary>"notApproved" becomes "not approved".</summary>
    private static string Words(string code) => string.Concat(code.Select(c => char.IsUpper(c) ? " " + char.ToLowerInvariant(c) : c.ToString()));

    private Task<int> StopAsync(Arguments arguments, CancellationToken cancellationToken) => StopHostAsync(State(), arguments, cancellationToken);
    private async Task<int> StopHostAsync(AtlasState state, Arguments arguments, CancellationToken cancellationToken)
    {
        arguments.Finish();
        using var client = HostClient.TryConnect(state);
        if (client is null)
        {
            await output.WriteLineAsync("No host is running.");
            return ExitCode.NotRunning;
        }
        // Ask the host that proves ownership of this state directory. A recorded process identifier
        // can belong to another program by now, so nothing is ever killed by number.
        await client.PostAsync("/control/stop", null, cancellationToken);
        for (int i = 0; i < 200; i++)
        {
            if (state.RunningHost()?.InstanceId != client.Host.InstanceId)
            {
                await output.WriteLineAsync("The host stopped.");
                return ExitCode.Success;
            }
            await Task.Delay(100, cancellationToken);
        }
        throw new AtlasException("stop-timeout", $"The host (process {client.Host.ProcessId}) accepted the request but is still running.");
    }

    private sealed record Check(string Name, string State, string Detail);
    private async Task<int> DoctorAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var json = arguments.Flag("json");
        arguments.Finish();
        var checks = new List<Check>();
        AtlasState? state = null;
        IReadOnlyList<ProjectRegistration> projects = [];
        void Try(string name, Func<string> check)
        {
            try
            { checks.Add(new(name, "ok", check())); }
            catch (Exception ex) when (ex is AtlasException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            { checks.Add(new(name, "error", ex.Message)); }
        }
        Try("state", () =>
        {
            state = State();
            var probe = Path.Combine(state.Home, "run", "probe-" + Guid.NewGuid().ToString("N"));
            PrivateFiles.WriteAtomic(probe, "ok"u8);
            File.Delete(probe);
            return $"{state.Home} is private and writable.";
        });
        if (state is not null)
        {
            Try("registry", () =>
            {
                projects = state.Registry.Read();
                return $"{projects.Count} approved project(s).";
            });
            foreach (var project in projects)
                Try("project " + project.Name, () =>
                {
                    if (ProjectRegistry.Canonicalize(project.Root) != project.Root)
                        throw new AtlasException("moved", "The project path is now a link. Register the real path again.");
                    return project.Root + (project.Logs.Count == 0 ? " (no agent log approved)" : $" (logs: {string.Join(", ", project.Logs).ToLowerInvariant()})");
                });
        }
        foreach (var (name, root) in new[] { ("claude logs", runtime.ResolveClaudeRoot()), ("codex logs", runtime.ResolveCodexRoot()) })
            checks.Add(Directory.Exists(root) ? new(name, "ok", root) : new(name, "info", $"{root} does not exist. The agent may not be installed."));
        var git = LocalRuntime.FindOnPath(OperatingSystem.IsWindows() ? "git.exe" : "git");
        checks.Add(git is null ? new("git", "warning", "Git was not found on PATH. Branch information is unavailable.") : new("git", "ok", git));
        if (state is not null)
        {
            using var client = HostClient.TryConnect(state);
            if (client is null)
                checks.Add(new("host", "info", "No host is running."));
            else
                try
                {
                    var status = await client.GetAsync<HostStatusDto>("/api/v1/status", cancellationToken);
                    checks.Add(new("host", "ok", $"{client.Host.Address}, process {client.Host.ProcessId}, version {status.Version}"));
                    foreach (var (project, source) in status.Projects.SelectMany(p => p.Sources.Select(s => (p, s))))
                        if (source.State is not ("watching" or "notApproved" or "notFound" or "pending"))
                            checks.Add(new($"{project.Name} {source.Source}", source.State == "error" ? "error" : "warning", source.Detail ?? source.State));
                }
                catch (AtlasException ex) { checks.Add(new("host", "error", ex.Message)); }
        }
        if (json)
            await WriteJsonAsync(checks);
        else
            foreach (var check in checks)
                await output.WriteLineAsync($"{check.State,-8} {check.Name}: {check.Detail}");
        return checks.Any(c => c.State == "error") ? ExitCode.Failure : ExitCode.Success;
    }
}
