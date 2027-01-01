using System.Text;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.State;

namespace AgentRunAtlas.Cli;

public sealed partial class AtlasCli
{
    private async Task<int> InitAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var root = ProjectRegistry.Canonicalize(arguments.Next() ?? ".");
        var apply = arguments.Flag("apply");
        arguments.Finish();
        var path = Path.Combine(root, "PLAN.md");
        if (Path.Exists(path))
        {
            await output.WriteLineAsync($"{path} already exists. Nothing was changed.");
            return ExitCode.Success;
        }
        var content = StarterPlan(root);
        await output.WriteLineAsync($"New file: {path}\n");
        foreach (var line in content.TrimEnd('\n').Split('\n'))
            await output.WriteLineAsync("+ " + line);
        await output.WriteLineAsync();
        if (!await ConfirmAsync("Create this file?", apply))
        {
            await output.WriteLineAsync("Nothing was written. Use --apply to create the file.");
            return ExitCode.Success;
        }
        cancellationToken.ThrowIfCancellationRequested();
        // CreateNew refuses to replace a file that appeared after the check above.
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            await stream.WriteAsync(Encoding.UTF8.GetBytes(content), CancellationToken.None);
        await output.WriteLineAsync("Created PLAN.md.");
        return ExitCode.Success;
    }

    /// <summary>One component per visible top-level directory. Names come from the project; statuses
    /// are left open because Atlas cannot know them.</summary>
    internal static string StarterPlan(string root)
    {
        string[] skipped = ["bin", "obj", "node_modules", "dist", "build", "target", "coverage"];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var plan = new StringBuilder("# ").Append(Clean(Path.GetFileName(root))).Append("\n\n");
        foreach (var name in Directory.EnumerateDirectories(root).Select(p => Path.GetFileName(p)!).Where(n => !n.StartsWith('.') && !skipped.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).Take(20))
        {
            var id = string.Concat(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')).Trim('-');
            if (id.Length == 0 || id.Length > 40 || !char.IsAsciiLetter(id[0]) || id == "decisions" || !ids.Add(id) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                continue;
            plan.Append($"## {name} {{#{id}}}\nfiles: [{name}/**]\n- [ ] Describe the next step for {name} {{#{id}-next}}\n\n");
        }
        if (ids.Count == 0)
            plan.Append("## Project {#project}\n- [ ] Describe the next step {#project-next}\n\n");
        return plan.Append("## Decisions\n- Record decisions here, one per line.\n").ToString();
        static string Clean(string? value) => string.IsNullOrWhiteSpace(value) ? "Plan" : new string(value.Where(c => !char.IsControl(c)).ToArray());
    }

    private async Task<int> ProjectsAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Next() ?? "list";
        var state = State();
        switch (action)
        {
            case "list":
                var json = arguments.Flag("json");
                arguments.Finish();
                var projects = state.Registry.Read();
                if (json)
                    await WriteJsonAsync(projects.Select(p => new { id = p.Id, p.Name, p.Root, logs = p.Logs.Select(l => l.ToString().ToLowerInvariant()), p.RetentionDays, exists = Directory.Exists(p.Root) }));
                else if (projects.Count == 0)
                    await output.WriteLineAsync("No project is approved. Start with `agentrunatlas watch PATH`.");
                else
                    foreach (var p in projects)
                        await output.WriteLineAsync($"{p.Id.ToString("D")[..8]}  {p.Name}\n          {p.Root}{(Directory.Exists(p.Root) ? "" : "  (missing)")}\n          logs: {(p.Logs.Count == 0 ? "none" : string.Join(", ", p.Logs).ToLowerInvariant())}; kept {p.RetentionDays} days");
                return ExitCode.Success;
            case "add":
                var path = arguments.Required("PATH");
                var (logs, name, yes, days) = (ParseLogs(arguments.Option("logs")), arguments.Option("name"), arguments.Flag("yes"), arguments.Number("retention-days", 1, ProjectRegistry.MaxRetentionDays));
                arguments.Finish();
                var added = await RegisterAsync(state, path, logs, name, yes);
                if (days is not null)
                    added = state.Registry.Add(added.Root, [], runtime.Clock.GetUtcNow(), retentionDays: days);
                await output.WriteLineAsync($"Approved {added.Name} [{added.Id.ToString("D")[..8]}].");
                break;
            case "logs":
                var target = Project(state, arguments.Required("NAME"));
                var chosen = ParseLogs(arguments.RequiredOption("logs"))!;
                arguments.Finish();
                state.Registry.SetLogs(target.Id, chosen);
                await output.WriteLineAsync($"Approved logs for {target.Name}: {(chosen.Count == 0 ? "none" : string.Join(", ", chosen).ToLowerInvariant())}.");
                break;
            case "remove":
                var removed = Project(state, arguments.Required("NAME"));
                var (purge, confirmed) = (arguments.Flag("purge"), arguments.Flag("yes"));
                arguments.Finish();
                if (!await ConfirmAsync($"Stop monitoring {removed.Name}{(purge ? " and delete the data that Atlas stored for it" : "")}?", confirmed))
                {
                    await output.WriteLineAsync("Nothing was changed. Use --yes to confirm.");
                    return ExitCode.Rejected;
                }
                state.Registry.Remove(removed.Id);
                await ReloadAsync(state, cancellationToken);
                if (purge)
                    state.DeleteProjectData(new AtlasId(removed.Id));
                await output.WriteLineAsync($"Removed {removed.Name}. {(purge ? "Its stored data was deleted." : "Its stored data was kept; --purge deletes it.")} The project and its agent logs were not changed.");
                return ExitCode.Success;
            default:
                throw new UsageException($"Unknown projects action: {action}");
        }
        await ReloadAsync(state, cancellationToken);
        return ExitCode.Success;
    }

    private static async Task ReloadAsync(AtlasState state, CancellationToken cancellationToken)
    {
        using var client = HostClient.TryConnect(state);
        if (client is not null)
            await client.PostAsync("/control/reload", null, cancellationToken);
    }

    private sealed record PortableProject(string Name, string Root, IReadOnlyList<ProviderLog> Logs, int RetentionDays);
    private sealed record PortableConfig(string Schema, int Version, IReadOnlyList<PortableProject> Projects);

    private async Task<int> ConfigAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Required("action: export or import");
        var file = Path.GetFullPath(arguments.Required("FILE"));
        var state = State();
        if (action == "export")
        {
            var force = arguments.Flag("force");
            arguments.Finish();
            if (Path.Exists(file) && !force)
                throw new AtlasException("file-exists", $"{file} already exists. Use --force to replace it.");
            // No identifier, key or credential: another computer creates its own.
            var config = new PortableConfig("atlas.config", 1, [.. state.Registry.Read().Select(p => new PortableProject(p.Name, p.Root, p.Logs, p.RetentionDays))]);
            PrivateFiles.WriteJson(file, config);
            await output.WriteLineAsync($"Exported {config.Projects.Count} project(s) to {file}. The file contains project paths.");
            return ExitCode.Success;
        }
        if (action != "import")
            throw new UsageException($"Unknown config action: {action}");
        var yes = arguments.Flag("yes");
        arguments.Finish();
        PortableConfig imported;
        try
        { imported = PrivateFiles.ReadJson<PortableConfig>(file, 1024 * 1024) ?? throw new AtlasException("file-not-found", $"{file} does not exist."); }
        catch (InvalidDataException ex) { throw new AtlasException("import-invalid", $"{file} is not a valid Atlas configuration.", ex); }
        if (imported.Schema != "atlas.config" || imported.Version != 1)
            throw new AtlasException("import-schema", "This configuration version is not supported.");
        if (imported.Projects is null || imported.Projects.Count > ProjectRegistry.MaxProjects || imported.Projects.Any(p => p?.Root is null || p.Logs is null || p.Name is null))
            throw new AtlasException("import-invalid", $"{file} is not a valid Atlas configuration.");
        var usable = new List<(PortableProject Project, string Root)>();
        foreach (var project in imported.Projects)
            try
            {
                usable.Add((project, ProjectRegistry.Canonicalize(project.Root)));
                await output.WriteLineAsync($"  {project.Name}  {project.Root}  (logs: {(project.Logs.Count == 0 ? "none" : string.Join(", ", project.Logs).ToLowerInvariant())})");
            }
            catch (AtlasException ex) { await output.WriteLineAsync($"  skipped {project.Name}: {ex.Message}"); }
        if (usable.Count == 0 || !await ConfirmAsync($"Approve {usable.Count} project(s) and the listed logs?", yes))
        {
            await output.WriteLineAsync("Nothing was changed." + (usable.Count == 0 ? "" : " Use --yes to confirm."));
            return usable.Count == 0 ? ExitCode.Failure : ExitCode.Rejected;
        }
        var projects = state.Registry.Read().ToList();
        foreach (var (project, root) in usable)
        {
            int index = projects.FindIndex(p => ProjectRegistry.SamePath(p.Root, root));
            var next = new ProjectRegistration(index < 0 ? Guid.NewGuid() : projects[index].Id, project.Name, root, [.. project.Logs.Distinct()], index < 0 ? runtime.Clock.GetUtcNow() : projects[index].AddedAt, project.RetentionDays);
            if (index < 0)
                projects.Add(next);
            else
                projects[index] = next;
        }
        // All or nothing: validation runs before the registry file is replaced.
        state.Registry.Replace(projects);
        await ReloadAsync(state, cancellationToken);
        await output.WriteLineAsync($"Imported {usable.Count} project(s).");
        return ExitCode.Success;
    }

    private async Task<int> AutostartAsync(Arguments arguments, CancellationToken cancellationToken)
    {
        var action = arguments.Required("action: enable, disable or status");
        var apply = arguments.Flag("apply");
        arguments.Finish();
        var (path, content) = AutostartFile();
        if (action == "status")
        {
            await output.WriteLineAsync(File.Exists(path) ? $"Enabled: {path}" : "Disabled.");
            return ExitCode.Success;
        }
        if (action == "enable")
        {
            await output.WriteLineAsync($"File: {path}\n\n{content}");
            if (!await ConfirmAsync("Start Atlas when you sign in?", apply))
            {
                await output.WriteLineAsync("Nothing was written. Use --apply to create the file.");
                return ExitCode.Success;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, cancellationToken);
            if (OperatingSystem.IsLinux())
            {
                var link = SystemdLink(path);
                Directory.CreateDirectory(Path.GetDirectoryName(link)!);
                if (new FileInfo(link).LinkTarget is null)
                    File.CreateSymbolicLink(link, path);
            }
            await output.WriteLineAsync("Enabled. It takes effect the next time you sign in.");
            return ExitCode.Success;
        }
        if (action != "disable")
            throw new UsageException($"Unknown autostart action: {action}");
        if (OperatingSystem.IsLinux())
            File.Delete(SystemdLink(path));
        File.Delete(path);
        await output.WriteLineAsync("Disabled.");
        return ExitCode.Success;
        static string SystemdLink(string unit) => Path.Combine(Path.GetDirectoryName(unit)!, "default.target.wants", Path.GetFileName(unit));
    }

    private (string Path, string Content) AutostartFile()
    {
        var (file, prefix) = Self();
        string[] command = [file, .. prefix, "up", "--no-open"];
        if (command.Any(c => c.IndexOfAny(['"', '\n', '\r', '%', '\\']) >= 0 && !OperatingSystem.IsWindows() || c.Contains('"')))
            throw new AtlasException("path-unsupported", "The agentrunatlas program path contains a character that a service file cannot represent safely.");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var stateHome = Path.GetFullPath(home ?? AtlasState.DefaultHome());
        if (OperatingSystem.IsWindows())
            return (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "AgentRunAtlas.cmd"),
                $"@echo off\r\nset \"ATLAS_HOME={stateHome}\"\r\nstart \"AgentRunAtlas\" /min {string.Join(' ', command.Select(c => $"\"{c}\""))}\r\n");
        if (OperatingSystem.IsMacOS())
            return (Path.Combine(profile, "Library", "LaunchAgents", "io.github.ameenalqershi.agentrunatlas.plist"), $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>Label</key><string>io.github.ameenalqershi.agentrunatlas</string>
                  <key>ProgramArguments</key><array>{string.Concat(command.Select(c => $"<string>{System.Security.SecurityElement.Escape(c)}</string>"))}</array>
                  <key>EnvironmentVariables</key><dict><key>ATLAS_HOME</key><string>{System.Security.SecurityElement.Escape(stateHome)}</string></dict>
                  <key>RunAtLoad</key><true/>
                </dict></plist>

                """);
        var configured = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return (Path.Combine(Path.IsPathFullyQualified(configured ?? "") ? configured! : Path.Combine(profile, ".config"), "systemd", "user", "agentrunatlas.service"), $"""
            [Unit]
            Description=AgentRunAtlas local monitor

            [Service]
            Environment="ATLAS_HOME={stateHome}"
            ExecStart={string.Join(' ', command.Select(c => $"\"{c}\""))}
            Restart=on-failure
            RestartSec=5
            NoNewPrivileges=yes

            [Install]
            WantedBy=default.target

            """);
    }
}
