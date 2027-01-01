using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Claude;
using AgentRunAtlas.Providers.Codex;
using AgentRunAtlas.Runtime.LogReading;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Monitoring.Tests;

public sealed class ProviderMonitoringScenarios : IDisposable
{
    private readonly string directory;
    private readonly byte[] key = Enumerable.Repeat((byte)27, 32).ToArray();
    private readonly AtlasId device = new(Guid.NewGuid()), project = new(Guid.NewGuid());
    private readonly Guid providerSession = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private string Journal => Path.Combine(directory, "providers.sqlite");
    private string Database => Path.Combine(directory, "monitor.sqlite");
    public ProviderMonitoringScenarios()
    {
        directory = Directory.CreateTempSubdirectory("atlas-monitor-provider-").FullName;
        if (OperatingSystem.IsMacOS() && directory.StartsWith("/var/", StringComparison.Ordinal))
            directory = "/private" + directory;
    }
    private byte[] CodexRow(string type, object payload) => JsonSerializer.SerializeToUtf8Bytes(new { type, payload, timestamp = Now });
    private byte[] ClaudeRow(string type, object content, object? message = null) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        type,
        sessionId = providerSession,
        uuid = Guid.NewGuid(),
        cwd = directory,
        timestamp = Now,
        message = message ?? new { content }
    });
    private static void Write(string path, params byte[][] rows) => File.WriteAllBytes(path, rows.SelectMany(x => x.Concat(new byte[] { 10 })).ToArray());
    private static void Append(string path, params byte[][] rows)
    {
        using var file = new FileStream(path, FileMode.Append, FileAccess.Write);
        foreach (var row in rows)
        { file.Write(row); file.WriteByte(10); }
    }

    [Fact]
    public async Task Authorized_files_flow_through_journals_and_fair_scheduler_then_resume_without_original_files()
    {
        var codexRoot = Path.Combine(directory, "sessions");
        var date = Path.Combine(codexRoot, "2026", "12", "12");
        Directory.CreateDirectory(date);
        var codexPath = Path.Combine(date, "rollout-one.jsonl");
        Write(codexPath, CodexRow("session_meta", new { id = providerSession, cwd = directory }),
            CodexRow("event_msg", new { type = "task_started", turn_id = "turn-private" }),
            CodexRow("response_item", new { type = "function_call", call_id = "call-private", name = "exec_command", arguments = "PRIVATE_INPUT" }));
        var claudeRoot = Path.Combine(directory, "claude");
        var claudeFolder = Path.Combine(claudeRoot, "approved");
        Directory.CreateDirectory(claudeFolder);
        var claudePath = Path.Combine(claudeFolder, providerSession.ToString("D") + ".jsonl");
        Write(claudePath, ClaudeRow("user", "PRIVATE_PROMPT"),
            ClaudeRow("assistant", new[] { new { type = "tool_use", id = "call-private", name = "Bash", input = new { command = "PRIVATE_COMMAND" } } }));
        using var codexCatalog = new CodexSourceCatalog(codexRoot, directory, device, project, key);
        using var claudeCatalog = new ClaudeSourceCatalog(claudeRoot, ["approved"], device, project, key);
        var codexSource = Assert.Single(codexCatalog.Discover(new(2026, 12, 12), new(2026, 12, 12)).Sources);
        var claudeSource = Assert.Single(claudeCatalog.Discover().Sources);
        await AuthorizedSourcePump.CodexAsync(codexCatalog, codexSource.Generation, Journal);
        await AuthorizedSourcePump.ClaudeAsync(claudeCatalog, claudeSource.Id, Journal, directory, key);
        using var codex = codexCatalog.CreateJournal(codexSource.Generation, Journal);
        using var claude = claudeCatalog.CreateJournal(claudeSource.Id, Journal, directory, key);
        var feeds = new[] { CommittedProviderFeed.Codex(codex), CommittedProviderFeed.Claude(claude) };
        using (var store = new SessionMonitorStore(Database, key))
        {
            var scheduler = new MonitorScheduler(store, feeds);
            Assert.True(scheduler.Drain(Now, pageBudget: 1).BudgetReached);
            Assert.True(scheduler.Drain(Now, pageBudget: 1).BudgetReached);
            Assert.True(store.ReadPosition(feeds[0].Session, feeds[0].Id) > 0);
            Assert.True(store.ReadPosition(feeds[1].Session, feeds[1].Id) > 0);
            scheduler.Drain(Now);
            foreach (var feed in feeds)
                Assert.Equal(ObservationFreshness.Historical, store.Read(feed.Session, Now, TimeSpan.FromMinutes(1)).Freshness);
            var state = store.ReadState(claude.Session);
            var turn = Assert.Single(state.Work, x => x.Kind == MonitoredWorkKind.Turn);
            var tool = Assert.Single(state.Work, x => x.Kind == MonitoredWorkKind.Tool);
            Assert.True(turn.InferredIdentity);
            Assert.Equal(turn.Id, tool.TurnId);
        }
        Append(codexPath, CodexRow("event_msg", new { type = "exec_command_end", call_id = "call-private", exit_code = 7 }),
            CodexRow("event_msg", new { type = "task_complete", turn_id = "turn-private" }));
        Append(claudePath, ClaudeRow("assistant", "", new { content = "PRIVATE_OUTPUT", stop_reason = "end_turn" }));
        await AuthorizedSourcePump.CodexAsync(codexCatalog, codexSource.Generation, Journal);
        await AuthorizedSourcePump.ClaudeAsync(claudeCatalog, claudeSource.Id, Journal, directory, key);
        File.Delete(codexPath);
        File.Delete(claudePath);
        using (var store = new SessionMonitorStore(Database, key))
        {
            var scheduler = new MonitorScheduler(store, feeds);
            Assert.True(scheduler.Drain(Now.AddSeconds(10), historical: false).PagesCommitted > 0);
            Assert.Equal(0, scheduler.Drain(Now.AddSeconds(20), historical: false).PagesCommitted);
            var codexState = store.ReadState(codex.Session);
            var claudeState = store.ReadState(claude.Session);
            Assert.Equal(ObservedWorkStatus.Failed, Assert.Single(codexState.Work, x => x.Kind == MonitoredWorkKind.Tool).ReportedStatus);
            Assert.Equal(ObservedWorkStatus.Completed, Assert.Single(codexState.Work, x => x.Kind == MonitoredWorkKind.Turn).ReportedStatus);
            Assert.Equal(ObservedWorkStatus.Ended, Assert.Single(claudeState.Work, x => x.Kind == MonitoredWorkKind.Turn).ReportedStatus);
            Assert.Equal(ObservedWorkStatus.Unknown, Assert.Single(claudeState.Work, x => x.Kind == MonitoredWorkKind.Tool).ReportedStatus);
            Assert.NotEqual(ObservedSessionStatus.Ended, claudeState.ReportedStatus);
            Assert.NotEqual(codex.Session, claude.Session);
        }
        foreach (var path in Directory.EnumerateFiles(directory, "*.sqlite*"))
        {
            string bytes = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            Assert.DoesNotContain("PRIVATE_", bytes);
            Assert.DoesNotContain("call-private", bytes);
            Assert.DoesNotContain(directory, bytes);
        }
    }

    [Fact]
    public async Task Claude_malformed_gap_partial_append_and_truncation_keep_safe_cursors_and_uncertainty()
    {
        var root = Path.Combine(directory, "claude");
        var folder = Path.Combine(root, "approved");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, providerSession.ToString("D") + ".jsonl");
        Write(path, ClaudeRow("user", "PRIVATE_PROMPT"));
        using var catalog = new ClaudeSourceCatalog(root, ["approved"], device, project, key);
        var source = Assert.Single(catalog.Discover().Sources);
        await AuthorizedSourcePump.ClaudeAsync(catalog, source.Id, Journal, directory, key);
        using var journal = catalog.CreateJournal(source.Id, Journal, directory, key);
        using var store = new SessionMonitorStore(Database, key);
        var feed = CommittedProviderFeed.Claude(journal);
        var scheduler = new MonitorScheduler(store, [feed]);
        scheduler.Drain(Now, historical: false);
        Assert.Equal(ObservedSessionStatus.Active, store.ReadState(source.Session).ReportedStatus);
        Append(path, Encoding.UTF8.GetBytes("{malformed}"));
        var partial = ClaudeRow("user", "PRIVATE_UNICODE_سري");
        int split = partial.Length / 2;
        using (var file = new FileStream(path, FileMode.Append, FileAccess.Write))
            file.Write(partial.AsSpan(0, split));
        var read = await AuthorizedSourcePump.ClaudeAsync(catalog, source.Id, Journal, directory, key);
        Assert.True(read.HasPartialRecord);
        scheduler.Drain(Now.AddSeconds(1), historical: false);
        Assert.Equal(ObservedSessionStatus.Unknown, store.ReadState(source.Session).ReportedStatus);
        Assert.Null(store.ReadState(source.Session).CurrentTurn);
        Assert.All(store.ReadState(source.Session).Work, x => Assert.Equal(ObservedWorkStatus.Unknown, x.ReportedStatus));
        using (var file = new FileStream(path, FileMode.Append, FileAccess.Write))
        { file.Write(partial.AsSpan(split)); file.WriteByte(10); }
        await AuthorizedSourcePump.ClaudeAsync(catalog, source.Id, Journal, directory, key);
        scheduler.Drain(Now.AddSeconds(2), historical: false);
        Assert.Equal(ObservedSessionStatus.Active, store.ReadState(source.Session).ReportedStatus);
        long position = journal.Cursor;
        File.WriteAllBytes(path, []);
        await Assert.ThrowsAsync<SourceGenerationRequiredException>(() => AuthorizedSourcePump.ClaudeAsync(catalog, source.Id, Journal, directory, key));
        Assert.Equal(position, journal.Cursor);
        Assert.Equal(0, scheduler.Drain(Now.AddSeconds(3)).PagesCommitted);
    }
    public void Dispose() => Directory.Delete(directory, true);
}
