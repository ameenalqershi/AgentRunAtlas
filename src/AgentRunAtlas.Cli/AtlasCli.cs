using System.Text.Json;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;

namespace AgentRunAtlas.Cli;

public static class ExitCode
{
    public const int Success = 0, Failure = 1, Usage = 2, NotRunning = 3, Rejected = 4;
}

/// <summary>Command routing. Results go to standard output and diagnostics to standard error.
/// Messages never contain a credential, except the sign-in link that the user asked to see.</summary>
public sealed partial class AtlasCli(TextWriter output, TextWriter error, TextReader input, Func<Stream> openInput, bool interactive, string? home = null, RuntimeOptions? runtime = null)
{
    private readonly RuntimeOptions runtime = runtime ?? new();
    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerOptions.Web) { WriteIndented = true };

    public async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        // A hook runs inside another tool. It must stay silent and successful whatever happens.
        if (args.Count != 0 && args[0] == "hook")
        {
            await RunHookAsync(args);
            return ExitCode.Success;
        }
        try
        {
            var command = args.Count == 0 ? "help" : args[0];
            var arguments = new Arguments(args.Skip(1));
            if (command is "--version" or "version")
            {
                await output.WriteLineAsync(LocalRuntime.Version);
                return ExitCode.Success;
            }
            if (command is "help" or "--help" or "-h" || arguments.Flag("help"))
            {
                await output.WriteLineAsync(Help);
                return ExitCode.Success;
            }
            return await (command switch
            {
                "watch" => WatchAsync(arguments, cancellationToken),
                "up" => UpAsync(arguments, cancellationToken),
                "status" => StatusAsync(arguments, cancellationToken),
                "doctor" => DoctorAsync(arguments, cancellationToken),
                "stop" => StopAsync(arguments, cancellationToken),
                "open" => OpenAsync(arguments, cancellationToken),
                "init" => InitAsync(arguments, cancellationToken),
                "projects" => ProjectsAsync(arguments, cancellationToken),
                "config" => ConfigAsync(arguments, cancellationToken),
                "autostart" => AutostartAsync(arguments, cancellationToken),
                "hooks" => HooksAsync(arguments, cancellationToken),
                "emit" => EmitAsync(arguments, cancellationToken),
                "token" => TokenAsync(arguments, cancellationToken),
                "evidence" => EvidenceAsync(arguments, cancellationToken),
                "tasks" => TasksAsync(arguments, cancellationToken),
                "actions" => ActionsAsync(arguments, cancellationToken),
                "insights" => InsightsAsync(arguments, cancellationToken),
                "mcp" => McpAsync(arguments, cancellationToken),
                "hub" => HubAsync(arguments, cancellationToken),
                "node" => NodeAsync(arguments, cancellationToken),
                "panel" => PanelAsync(arguments, cancellationToken),
                _ => throw new UsageException($"Unknown command: {command}")
            });
        }
        catch (UsageException ex)
        {
            await error.WriteLineAsync($"{ex.Message}\nRun `atlas help` for the commands.");
            return ExitCode.Usage;
        }
        catch (AtlasException ex)
        {
            await error.WriteLineAsync($"{ex.Message} [{ex.Code}]");
            return ex.Code == "not-running" ? ExitCode.NotRunning : ExitCode.Failure;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return ExitCode.Success; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or Microsoft.Data.Sqlite.SqliteException)
        {
            await error.WriteLineAsync($"{ex.Message} [{ex.GetType().Name}]");
            return ExitCode.Failure;
        }
    }

    private AtlasState State() => AtlasState.Open(home);
    private Task WriteJsonAsync(object value) => output.WriteLineAsync(JsonSerializer.Serialize(value, PrettyJson));

    private async Task<bool> ConfirmAsync(string question, bool yes)
    {
        if (yes)
            return true;
        if (!interactive)
            return false;
        await output.WriteAsync(question + " [y/N] ");
        return (await input.ReadLineAsync())?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    /// <summary>Finds a registered project by identifier, unique identifier prefix, name or path.</summary>
    private static ProjectRegistration Project(AtlasState state, string? value)
    {
        var projects = state.Registry.Read();
        if (value is null)
        {
            var here = Directory.GetCurrentDirectory();
            var containing = projects.Where(p => here == p.Root || here.StartsWith(p.Root + Path.DirectorySeparatorChar, StringComparison.Ordinal)).MaxBy(p => p.Root.Length);
            return containing ?? (projects.Count == 1 ? projects[0] : throw new UsageException("Name a project with --project. `atlas projects` lists them."));
        }
        var matches = projects.Where(p => p.Id.ToString("D") == value || string.Equals(p.Name, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && value.Length >= 4)
            matches = [.. projects.Where(p => p.Id.ToString("D").StartsWith(value, StringComparison.OrdinalIgnoreCase))];
        if (matches.Length == 0 && Directory.Exists(value))
            matches = [.. projects.Where(p => ProjectRegistry.SamePath(p.Root, ProjectRegistry.Canonicalize(value)))];
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new AtlasException("project-not-found", "No registered project matches. `atlas projects` lists them."),
            _ => throw new AtlasException("project-ambiguous", "More than one project matches. Use its identifier.")
        };
    }

    private const string Help = """
        AgentRunAtlas: local, read-only monitoring of coding agent sessions.

        Monitor
          atlas watch [path]        Approve a project and monitor it until Ctrl+C.
              --logs claude,codex     Approve agent logs to read (or `none`).
              --name NAME  --port N  --no-open  --yes
              --public-origin URL     Also accept this HTTPS name from a tunnel on this computer.
          atlas up [--detach]       Monitor every approved project.
          atlas open [--print]      Open the dashboard, or print a sign-in link.
          atlas status [--json]     Show the running host and its projects.
          atlas doctor [--json]     Check storage, sources and tools.
          atlas stop                Stop the running host.

        Projects
          atlas init [path]         Preview a starter PLAN.md; --apply writes it.
          atlas projects            List; also `add PATH`, `remove NAME [--purge]`, `logs NAME --logs LIST`.
          atlas config export|import FILE
          atlas autostart enable|disable|status [--apply]

        Integrations
          atlas hooks install|uninstall claude [path]   Preview; --apply writes.
          atlas emit --project NAME [FILE] [--stream]   Send one event, or one per line.
          atlas token --project NAME         Create a short ingestion token.
          atlas mcp [--project NAME]... [--hub]   Read-only MCP server on standard input and output.
          atlas panel [--project NAME] [--json] [--follow [--interval N] [--herdr]]

        Several computers
          atlas hub up [--listen IP:PORT --address HOST:PORT --allow-remote]
          atlas hub enroll|nodes|approve NODE|revoke NODE|forget PROJECT|open|status|stop
          atlas node join TICKET    Then share, unshare, status, rotate or leave.

        Analysis and evidence
          atlas insights changes|conflicts|timing [--project NAME] [--against BRANCH] [--json]
          atlas evidence list|verify [--commit SHA] [--task ID] [--json]
          atlas evidence add --subject TEXT [--kind check|review|claim | --file PATH] [--state STATE]
          atlas evidence sync --repo OWNER/NAME     Read checks and reviews from GitHub.
          atlas evidence gate [--commit SHA] [--task ID]
          atlas evidence policy [--check NAME]... [--artifact NAME]... [--no-review] [--reset]

        Coordination
          atlas tasks list|audit
          atlas tasks add ID --title TEXT --scope PATTERN...
          atlas tasks update|cancel ID --revision N
          atlas tasks claim ID --agent NAME [--minutes N]   Prints a lease token.
          atlas tasks renew|release|check-scope ID --lease TOKEN [PATH...]
          atlas tasks handoff ID --lease TOKEN --next TEXT [--receipt N]... [--blocker TEXT]...
          atlas tasks accept HANDOFF --agent NAME
          atlas actions list|allow KIND|disallow KIND
          atlas actions propose KIND --task ID --lease TOKEN --reason TEXT [--target T] [--set NAME=VALUE]
          atlas actions approve|deny|cancel|run PROPOSAL    Only a person can approve.

        Exit codes: 0 success, 1 failure, 2 usage, 3 no running host, 4 rejected.
        State is kept in ATLAS_HOME or the per-user state directory, never in a project.
        """;
}
