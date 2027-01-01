using System.Security.Cryptography;
using System.Text;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Claude;
using AgentRunAtlas.Providers.Codex;
using AgentRunAtlas.Providers.Generic;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Monitoring;

/// <summary>Trusted composition over already committed, authenticated provider metadata.
/// The caller owns journal lifetime and source authorization.</summary>
public abstract class CommittedProviderFeed
{
    public abstract SessionKey Session { get; }
    public abstract AtlasId Id { get; }
    public abstract MonitorPage? Read(long after);
    protected static AtlasId Identity(string binding) => new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(binding)).AsSpan(0, 16)));

    public static CommittedProviderFeed Codex(CodexJournal journal) => new CodexFeed(journal);
    public static CommittedProviderFeed Claude(ClaudeJournal journal) => new ClaudeFeed(journal);
    public static CommittedProviderFeed Generic(IngressJournal journal, SessionKey session) => new IngressFeed(journal, session);

    private sealed class CodexFeed(CodexJournal journal) : CommittedProviderFeed
    {
        public override SessionKey Session => journal.Session;
        public override AtlasId Id { get; } = Identity("codex|" + journal.ReceiptSourceBinding);
        public override MonitorPage? Read(long after)
        {
            var page = journal.ReadEffects(after);
            if (page.NextSequence == after)
                return null;
            var effects = page.Effects.Select(row => Map(row.Effect)).ToArray();
            return new(Session, Id, after, page.NextSequence, effects);
        }
        private MonitorEvent Map(CodexEffect e) => new(e.Id, e.Kind switch
        {
            CodexEffectKind.SessionStarted => MonitorSignal.SessionObserved,
            CodexEffectKind.ContextUpdated => MonitorSignal.ContextObserved,
            CodexEffectKind.TurnStarted => MonitorSignal.TurnStarted,
            CodexEffectKind.TurnCompleted => MonitorSignal.TurnCompleted,
            CodexEffectKind.TurnFailed => MonitorSignal.TurnFailed,
            CodexEffectKind.TurnInterrupted => MonitorSignal.TurnInterrupted,
            CodexEffectKind.ToolStarted or CodexEffectKind.PatchStarted => MonitorSignal.ToolStarted,
            CodexEffectKind.ToolCompleted or CodexEffectKind.PatchCompleted => MonitorSignal.ToolCompleted,
            CodexEffectKind.ToolFailed or CodexEffectKind.PatchFailed => MonitorSignal.ToolFailed,
            CodexEffectKind.ToolOutcomeUnknown => MonitorSignal.ToolUnknown,
            CodexEffectKind.ScopeUnavailable => MonitorSignal.ScopeLost,
            CodexEffectKind.SourceGap => MonitorSignal.SourceGap,
            _ => MonitorSignal.Unknown
        }, e.At, TurnId: e.TurnId, CallId: e.CallId,
            Parent: Link(e.ParentSessionId), ForkedFrom: Link(e.ForkedFromSessionId), Tool: e.Tool, Paths: e.Paths);
        private SessionKey? Link(AtlasId? id) => id is null ? null : new(Session.DeviceId, Session.ProjectId, Session.Provider, id);
    }

    private sealed class IngressFeed(IngressJournal journal, SessionKey session) : CommittedProviderFeed
    {
        public override SessionKey Session => session;
        public override AtlasId Id { get; } = Identity("ingress|" + journal.SourceBinding);
        public override MonitorPage? Read(long after)
        {
            var page = journal.ReadCommitted(session, after);
            return page.Next == after ? null : new(Session, Id, after, page.Next, page.Events);
        }
    }

    private sealed class ClaudeFeed(ClaudeJournal journal) : CommittedProviderFeed
    {
        public override SessionKey Session => journal.Session;
        public override AtlasId Id { get; } = Identity("claude|" + journal.ReceiptSourceBinding);
        public override MonitorPage? Read(long after)
        {
            // A receipt may contain several effects. Consume whole receipts only, up to one page.
            var page = journal.ReadCommitted(after, limit: 512);
            if (page.NextOffset == after)
                return null;
            var events = new List<MonitorEvent>();
            long next = after;
            foreach (var receipt in page.Records)
            {
                var mapped = receipt.Result.Effects.Select(Map).ToList();
                if (receipt.Result.Status == RowStatus.Rejected && !mapped.Any(e => e.Signal is MonitorSignal.SourceGap or MonitorSignal.ScopeLost))
                    mapped.Add(new(Identity(FormattableString.Invariant($"{Id}|gap|{receipt.Start}|{receipt.End}")), MonitorSignal.SourceGap));
                if (next != after && events.Count + mapped.Count > SessionMonitorStore.MaxEventsPerPage)
                    break;
                events.AddRange(mapped);
                next = receipt.End;
            }
            return new(Session, Id, after, next, events);
        }
        private static MonitorEvent Map(ClaudeEffect e) => new(e.Id, e.Kind switch
        {
            ClaudeEffectKind.TurnStarted => MonitorSignal.TurnStarted,
            ClaudeEffectKind.TurnEnded => MonitorSignal.TurnStopped,
            ClaudeEffectKind.Interrupted => MonitorSignal.TurnInterrupted,
            ClaudeEffectKind.AuthenticationFailed => MonitorSignal.TurnFailed,
            ClaudeEffectKind.ToolStarted => MonitorSignal.ToolStarted,
            ClaudeEffectKind.ToolCompleted => MonitorSignal.ToolCompleted,
            ClaudeEffectKind.ToolFailed => MonitorSignal.ToolFailed,
            ClaudeEffectKind.ToolAbandoned or ClaudeEffectKind.ToolUnknown => MonitorSignal.ToolUnknown,
            ClaudeEffectKind.SubagentStarted => MonitorSignal.SubagentStarted,
            ClaudeEffectKind.SubagentDetached => MonitorSignal.SubagentDetached,
            ClaudeEffectKind.SubagentEnded => MonitorSignal.SubagentEnded,
            ClaudeEffectKind.SubagentUnknown => MonitorSignal.SubagentUnknown,
            ClaudeEffectKind.ScopeUnavailable => MonitorSignal.ScopeLost,
            ClaudeEffectKind.SourceGap => MonitorSignal.SourceGap,
            ClaudeEffectKind.TaskSnapshot => MonitorSignal.TaskSnapshot,
            ClaudeEffectKind.TaskReported => MonitorSignal.TaskReported,
            _ => MonitorSignal.Unknown
        }, e.At, TurnId: e.Kind == ClaudeEffectKind.TurnStarted ? e.Id : null, CallId: e.CallId, InferredTurn: true, Tool: e.Tool, Paths: e.Paths,
            TaskId: e.TaskId, TaskStatus: e.TaskStatus is { } status ? (ReportedTaskStatus)(int)status : null);
    }
}

public sealed record MonitorDrain(int PagesCommitted, bool BudgetReached);

/// <summary>Fair, bounded consumption of explicitly supplied journals. No background
/// thread or discovery of ambient user files. Hosts control cadence and cancellation.</summary>
public sealed class MonitorScheduler
{
    private readonly SessionMonitorStore store;
    private readonly CommittedProviderFeed[] feeds;
    private int next;
    private readonly object gate = new();
    public MonitorScheduler(SessionMonitorStore store, IEnumerable<CommittedProviderFeed> authorizedFeeds)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(authorizedFeeds);
        this.store = store;
        feeds = authorizedFeeds.Take(129).ToArray();
        if (feeds.Length is < 1 or > 128 || feeds.Any(f => f is null) ||
            feeds.Select(f => (f.Session, f.Id)).Distinct().Count() != feeds.Length)
            throw new ArgumentException("Supply between 1 and 128 unique authorized feeds.");
    }

    public MonitorDrain Drain(DateTimeOffset observedAt, int pageBudget = 32, bool historical = true,
        CancellationToken cancellationToken = default)
    {
        if (pageBudget is < 1 or > 1024 || observedAt == default)
            throw new ArgumentOutOfRangeException(nameof(pageBudget));
        lock (gate)
        {
            int committed = 0, idle = 0;
            while (committed < pageBudget && idle < feeds.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var feed = feeds[next];
                next = (next + 1) % feeds.Length;
                var page = feed.Read(store.ReadPosition(feed.Session, feed.Id));
                if (page is null)
                { idle++; continue; }
                if (page.Session != feed.Session || page.Feed != feed.Id)
                    throw new InvalidDataException("Provider feed scope changed.");
                store.Apply(page, observedAt, historical, cancellationToken);
                committed++;
                idle = 0;
            }
            return new(committed, committed == pageBudget);
        }
    }
}
