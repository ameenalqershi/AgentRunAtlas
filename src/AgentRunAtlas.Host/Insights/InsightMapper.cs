using AgentRunAtlas.Contracts;
using AgentRunAtlas.Coordination;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Intelligence.Changes;
using AgentRunAtlas.Intelligence.Conflicts;
using AgentRunAtlas.Intelligence.Metrics;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Verification;
using AgentRunAtlas.Verification.Checks;

namespace AgentRunAtlas.Host.Insights;

/// <summary>Analysis, evidence and coordination results to the public read contract.</summary>
public static class InsightMapper
{
    private const int MaxMetricEvents = 20_000;
    private static string Name<T>(T value) where T : struct, Enum => DashboardMapper.Name(value);

    public static ChangeAnalysisDto Unavailable(string state, string? head = null) => new(state, null, null, head, [], [], false, false);
    public static ChangeAnalysisDto Changes(ChangeAnalysisResult r, string against) => new("ready", against, r.Base, r.Head,
        [.. r.Files.Select(f => new FileAnalysisDto(Name(f.Kind), f.Path, f.OldPath, f.ComponentId, f.Analysis, [.. f.Symbols.Select(s => new SymbolChangeDto(Name(s.Kind), s.Symbol, s.SymbolKind, s.Partial, Span(s.Before), Span(s.After)))]))],
        [.. r.Impact.Select(i => new ImpactDto(i.Path, i.ComponentId, i.Names, i.AmbiguousNames))], r.FilesTruncated, r.ImpactComplete);
    private static SourceSpanDto? Span(SourceSpan? s) => s is null ? null : new(s.Commit, s.Path, s.Blob, s.StartLine, s.EndLine);

    public static ConflictReportDto Conflicts(ConflictReport r, Func<string, string> label) => new([.. r.Candidates.Select(c => new ConflictDto(Name(c.Kind), Name(c.Certainty), Name(c.Confidence), c.Files, c.FileCount,
        [.. c.Sessions.Select(s => new SessionRefDto(s, label(s)))], c.Branches, c.From, c.To, c.Reasons))], r.MissingEvidence, r.Truncated);

    /// <summary>Timing of the newest stored activity, up to a fixed number of events.</summary>
    public static MetricsDto Metrics(SessionMonitorStore store, SessionKey? session, long sequence)
    {
        var entries = new List<MonitorActivityEntry>();
        long after = session is null ? Math.Max(0, sequence - MaxMetricEvents) : 0;
        bool truncated;
        while (true)
        {
            var page = store.ReadActivity(after, 1024, session);
            truncated = page.Floor > 0 || session is null && sequence > MaxMetricEvents;
            entries.AddRange(page.Entries);
            if (page.Entries.Count < 1024)
                break;
            after = page.Next;
            if (entries.Count >= MaxMetricEvents)
            {
                truncated = true;
                break;
            }
        }
        var labels = entries.Select(e => e.Activity.Session).Distinct().ToDictionary(s => s.SessionId.ToString(), DashboardMapper.Label, StringComparer.Ordinal);
        SessionRefDto Ref(string id) => new(id, labels[id]);
        var r = ActivityMetrics.Compute(entries, truncated);
        return new([.. r.Tools.Select(t => new ToolMetricsDto(t.Tool, t.Calls, t.Completed, t.Failed, t.Open, t.Measured, t.TotalSeconds, t.MedianSeconds, t.P95Seconds))],
            [.. r.Sessions.Take(200).Select(s => new SessionMetricsDto(Ref(s.Session), s.Calls, s.Failed, s.RetriesAfterFailure, s.Turns, s.MedianTurnSeconds, s.FirstAt, s.LastAt, s.ActiveSeconds, s.IdleSeconds, s.SpanSeconds))],
            [.. r.Longest.Select(c => new LongCallDto(Ref(c.Session), c.Tool, c.StartedAt, c.Seconds, c.Failed))],
            new(r.Coverage.Events, r.Coverage.WithoutTime, r.Coverage.Unpaired, r.Coverage.ClockAnomalies, r.Coverage.SourceGaps, r.Coverage.Truncated));
    }

    public static EvidencePageDto Evidence(EvidenceLedger ledger, string? commit, string? task, long before, int limit)
    {
        var check = ledger.Verify();
        // A damaged ledger is reported, but its content is not presented as evidence.
        var items = check.Intact ? ledger.Read(commit, task, before, limit) : [];
        return new(check.Intact, check.Receipts, check.FirstBadSequence, [.. items.Select(Evidence)], items.Count == limit ? items[^1].Sequence : null);
    }
    public static EvidenceDto Evidence(EvidenceReceipt r) => new(r.Sequence, r.Id, r.RecordedAt, Name(r.Evidence.Kind), Name(r.Evidence.State), Name(r.Evidence.Provenance), r.Evidence.Commit, r.Evidence.Source,
        r.Evidence.Reference, r.Evidence.Subject, r.Evidence.TaskId, r.Evidence.Attempt, r.Evidence.Author, r.Evidence.ArtifactSha256, r.Evidence.OccurredAt, r.Evidence.Url);
    public static GateDto Gate(GateResult r) => new(Name(r.Outcome), r.Commit, r.TaskId, [.. r.Findings.Select(f => new GateFindingDto(f.Code, f.Subject, Name(f.Effect), f.Receipt))]);

    public static CoordinationDto Coordination(CoordinationStore store)
    {
        var audit = store.ReadAudit(100);
        return new([.. store.Tasks().Select(Task)], [.. store.Handoffs().Take(100).Select(Handoff)], [.. store.Proposals().Take(100).Select(Proposal)], store.AllowedActions(),
            [.. audit.Entries.Select(a => new AuditDto(a.Sequence, a.At, a.Event, a.Subject, a.Actor, a.Detail))], audit.Intact);
    }
    public static CoordinatedTaskDto Task(CoordinatedTask t) => new(t.Id, t.Title, t.Scope, Name(t.State), t.Revision, t.Lease is null ? null : new(t.Lease.Agent, t.Lease.AcquiredAt, t.Lease.ExpiresAt), t.UpdatedAt);
    public static TaskHandoffDto Handoff(Handoff h) => new(h.Id, h.TaskId, h.TaskRevision, Name(h.State), h.OfferedAt, h.Content.From, h.Content.Commit, h.Content.Receipts, h.Content.Blockers, h.Content.NextAction, h.AcceptedBy, h.AcceptedAt);
    public static ProposalDto Proposal(ActionProposal p) => new(p.Id, p.TaskId, Name(p.State), p.Agent, p.Request.Kind, p.Request.Target, p.Reason, p.Preview, p.ProposedAt, p.ApprovalExpiresAt, p.Result);
}
