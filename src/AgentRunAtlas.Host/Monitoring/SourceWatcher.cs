using System.Text.RegularExpressions;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Providers.Claude;
using AgentRunAtlas.Providers.Codex;
using AgentRunAtlas.Runtime.LogReading;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Host.Monitoring;

public enum SourceState { Watching, NotApproved, NotFound, Incomplete, Capacity, Rotated, Error }
public sealed record SourceHealth(ProviderLog Log, SourceState State, int Sessions, DateTimeOffset? CheckedAt, string? Detail = null);

/// <summary>Follows the approved logs of one provider for one project. Logs are opened read-only by
/// pinned identity. Each log has its own journal file, so deleting a session removes every byte
/// derived from it.</summary>
internal sealed partial class SourceWatcher(ProviderLog log, ProjectRegistration project, AtlasId device, byte[] ownerKey, string journals,
    SessionMonitorStore store, RuntimeOptions options, Func<SessionKey, bool> isRetired) : IDisposable
{
    private const int BatchesPerTurn = 8, CodexDays = 30;
    private sealed class Source(AtlasId id, SessionKey session)
    {
        public AtlasId Id { get; } = id;
        public SessionKey Session { get; } = session;
        public long Length { get; set; } = -1;
        public DateTimeOffset LastWrite { get; set; }
        public SourceState? Failure { get; set; }
        public DateTimeOffset RetryAt { get; set; }
    }

    private readonly Dictionary<AtlasId, Source> sources = [];
    private ClaudeSourceCatalog? claude;
    private CodexSourceCatalog? codex;
    private string claudeDirectories = "";
    private readonly Dictionary<string, (bool Inside, DateTime Written)> below = new(StringComparer.Ordinal);
    private DateTimeOffset nextDiscovery;
    private bool complete = true;
    private string? detail;

    public SourceHealth Health { get; private set; } = new(log, SourceState.NotFound, 0, null);

    /// <summary>Reads what is new. Calls <paramref name="committed"/> after each durable change.
    /// Returns true when more data is waiting.</summary>
    public async Task<bool> AdvanceAsync(Action<SessionKey> committed, CancellationToken cancellationToken)
    {
        var now = options.Clock.GetUtcNow();
        if (now >= nextDiscovery)
        {
            nextDiscovery = now + options.DiscoveryInterval;
            Discover(now);
        }
        bool more = false;
        // The most recent session first: it is the one that a person is looking at.
        foreach (var source in sources.Values.OrderByDescending(s => s.LastWrite).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Failure is not null && now < source.RetryAt || isRetired(source.Session))
                continue;
            try
            {
                more |= await PumpAsync(source, committed, cancellationToken);
                source.Failure = null;
            }
            catch (Exception ex) when (Classify(ex) is { } state)
            {
                source.Failure = state;
                source.RetryAt = now + TimeSpan.FromSeconds(30);
            }
        }
        var failure = sources.Values.Select(s => s.Failure).Where(f => f is not null).OrderByDescending(f => f).FirstOrDefault();
        Health = new(log, failure ?? (claude is null && codex is null ? SourceState.NotFound : complete ? SourceState.Watching : SourceState.Incomplete),
            sources.Values.Select(s => s.Session).Distinct().Count(), now, failure is null ? detail : Describe(failure.Value));
        return more;
    }

    /// <summary>Maps an expected failure to a state. Returns null for a defect, which must surface.</summary>
    internal static SourceState? Classify(Exception exception) => exception switch
    {
        SourceGenerationRequiredException => SourceState.Rotated,
        CodexCapacityException => SourceState.Capacity,
        InvalidOperationException => SourceState.Capacity,
        SqliteException or IOException or UnauthorizedAccessException => SourceState.Error,
        _ => null
    };
    private static string Describe(SourceState state) => state switch
    {
        SourceState.Rotated => "A log became shorter than its saved position. Delete that session's data to read it again.",
        SourceState.Capacity => "A session reached its storage bound. Newer events of that session are not shown.",
        _ => "A log or its journal could not be read. Atlas tries again every 30 seconds."
    };

    private async Task<bool> PumpAsync(Source source, Action<SessionKey> committed, CancellationToken cancellationToken)
    {
        DateTimeOffset written;
        long length;
        using (var stream = claude is not null ? claude.Open(source.Id) : codex!.OpenRead(source.Id))
        {
            length = stream.Length;
            written = new(File.GetLastWriteTimeUtc(stream.SafeFileHandle), TimeSpan.Zero);
        }
        if (length == source.Length)
            return false;
        source.LastWrite = written;
        if (written < options.Clock.GetUtcNow() - TimeSpan.FromDays(project.RetentionDays))
        {
            source.Length = length;
            return false;
        }
        var database = PrivateFiles.Reserve(JournalPath(source.Session));
        bool end = false;
        long position = 0;
        for (int batch = 0; batch < BatchesPerTurn && !end; batch++)
        {
            var result = claude is not null
                ? await AuthorizedSourcePump.ClaudeAsync(claude, source.Id, database, project.Root, ownerKey, cancellationToken)
                : await AuthorizedSourcePump.CodexAsync(codex!, source.Id, database, cancellationToken);
            end = result.ReachedSnapshotEnd;
            position = result.Position;
            // The last write of the log is when this host could first observe these records. Using it
            // keeps history from looking like current activity after a restart.
            var now = options.Clock.GetUtcNow();
            Drain(source, database, written < now ? written : now, committed, cancellationToken);
        }
        if (end)
            source.Length = length;
        return !end;
    }

    private void Drain(Source source, string database, DateTimeOffset observedAt, Action<SessionKey> committed, CancellationToken cancellationToken)
    {
        using IDisposable journal = claude is not null ? claude.CreateJournal(source.Id, database, project.Root, ownerKey) : codex!.CreateJournal(source.Id, database);
        var feed = journal is ClaudeJournal c ? CommittedProviderFeed.Claude(c) : CommittedProviderFeed.Codex((CodexJournal)journal);
        var scheduler = new MonitorScheduler(store, [feed]);
        MonitorDrain drained;
        int pages = 0;
        do
        {
            drained = scheduler.Drain(observedAt, 64, historical: false, cancellationToken);
            pages += drained.PagesCommitted;
        } while (drained.BudgetReached);
        if (pages != 0)
            committed(source.Session);
    }

    private void Discover(DateTimeOffset now)
    {
        detail = null;
        try
        {
            IEnumerable<(AtlasId Id, SessionKey Session)> found;
            if (log == ProviderLog.Claude)
            {
                if (!OpenClaude())
                {
                    detail = Directory.Exists(options.ResolveClaudeRoot()) ? "No Claude Code session was started in this project yet." : "Claude Code has no logs on this computer.";
                    sources.Clear();
                    return;
                }
                var discovery = claude!.Discover();
                complete = discovery.Complete;
                found = discovery.Sources.Select(s => (s.Id, s.Session));
            }
            else
            {
                var root = options.ResolveCodexRoot();
                if (!Directory.Exists(root))
                {
                    codex?.Dispose();
                    codex = null;
                    detail = "Codex CLI has no logs on this computer.";
                    sources.Clear();
                    return;
                }
                codex ??= new(ProjectRegistry.Canonicalize(root), project.Root, device, project.ProjectId, ownerKey);
                var today = DateOnly.FromDateTime(now.LocalDateTime);
                // Codex names directories by local date. One extra day covers a time zone change.
                var discovery = codex.Discover(today.AddDays(1 - CodexDays), today.AddDays(1), entryBudget: 10000, sourceBudget: 1024);
                complete = discovery.Complete;
                found = discovery.Sources.Select(s => (s.Generation, s.Session));
            }
            var current = found.ToDictionary(f => f.Id, f => f.Session);
            foreach (var gone in sources.Keys.Where(id => !current.ContainsKey(id)).ToArray())
                sources.Remove(gone);
            foreach (var (id, session) in current)
                sources.TryAdd(id, new(id, session));
            if (!complete)
                detail = "Some log files were skipped because they could not be opened or the scan reached its bound.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or AtlasException)
        {
            complete = false;
            detail = "The provider directory could not be read.";
        }
    }

    private bool OpenClaude()
    {
        var root = options.ResolveClaudeRoot();
        // Claude Code names a directory after the directory where the session started. Sessions that
        // started below the project belong to it as well.
        var name = ClaudeDirectoryName(project.Root);
        var directories = !Directory.Exists(root) ? [] : Directory.EnumerateDirectories(root).Select(Path.GetFileName)
            .Where(d => d == name || d!.StartsWith(name + "-", StringComparison.Ordinal) && Below(root, d)).Order(StringComparer.Ordinal).Take(128).ToArray();
        var fingerprint = string.Join('\n', directories);
        if (directories.Length == 0)
        {
            claude?.Dispose();
            claude = null;
            return false;
        }
        if (claude is null || fingerprint != claudeDirectories)
        {
            claude?.Dispose();
            claude = null;
            claude = new(ProjectRegistry.Canonicalize(root), directories!, device, project.ProjectId, ownerKey);
            claudeDirectories = fingerprint;
        }
        return true;
    }

    private bool Below(string root, string directory)
    {
        // Its own worktrees have an unambiguous name.
        if (directory.StartsWith(ClaudeDirectoryName(project.Root) + "--claude-worktrees-", StringComparison.Ordinal))
            return true;
        try
        {
            var written = Directory.GetLastWriteTimeUtc(Path.Combine(root, directory));
            if (below.TryGetValue(directory, out var known) && (known.Inside || known.Written == written))
                return known.Inside;
            var inside = ClaudeSourceCatalog.StartedInside(ProjectRegistry.Canonicalize(root), directory, project.Root);
            // A new session can still lack its first row, so an empty answer is asked again when it may have changed.
            if (inside || options.Clock.GetUtcNow() - written > TimeSpan.FromMinutes(1))
                below[directory] = (inside, written);
            return inside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AtlasException) { return false; }
    }

    internal static string ClaudeDirectoryName(string root) => NonAlphanumeric().Replace(root, "-");
    [GeneratedRegex("[^a-zA-Z0-9]")]
    private static partial Regex NonAlphanumeric();

    public string JournalPath(SessionKey session) => Path.Combine(journals, $"{log.ToString().ToLowerInvariant()}-{session.SessionId}.sqlite");

    /// <summary>Removes the private journal of a session. The provider's own log is never changed.</summary>
    public void Forget(SessionKey session)
    {
        foreach (var suffix in (string[])["", "-wal", "-shm", "-journal"])
            File.Delete(JournalPath(session) + suffix);
        foreach (var source in sources.Values.Where(s => s.Session == session))
            source.Length = -1;
    }

    public DateTimeOffset? LastWrite(SessionKey session) => sources.Values.Where(s => s.Session == session).Select(s => (DateTimeOffset?)s.LastWrite).Max();

    public void Dispose()
    {
        claude?.Dispose();
        codex?.Dispose();
    }
}
