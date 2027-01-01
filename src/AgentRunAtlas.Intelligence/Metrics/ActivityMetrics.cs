using AgentRunAtlas.Domain;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Intelligence.Metrics;

/// <param name="Measured">Calls whose start and end both have a provider time.</param>
public sealed record ToolMetrics(string Tool, int Calls, int Completed, int Failed, int Open, int Measured, double TotalSeconds, double? MedianSeconds, double? P95Seconds);
public sealed record LongCall(string Session, string? Tool, DateTimeOffset StartedAt, double Seconds, bool Failed);
public sealed record IdleInterval(string Session, DateTimeOffset From, DateTimeOffset To, double Seconds);
/// <param name="ActiveSeconds">Time with at least one running call. Parallel calls count once.</param>
public sealed record SessionMetrics(string Session, int Calls, int Failed, int RetriesAfterFailure, int Turns, double? MedianTurnSeconds, DateTimeOffset? FirstAt, DateTimeOffset? LastAt,
    double ActiveSeconds, double IdleSeconds, double? SpanSeconds);
/// <summary>Counts of what the numbers leave out, so a reader can judge them.</summary>
public sealed record MetricsCoverage(int Events, int WithoutTime, int Unpaired, int ClockAnomalies, int SourceGaps, bool Truncated);
public sealed record MetricsReport(IReadOnlyList<ToolMetrics> Tools, IReadOnlyList<SessionMetrics> Sessions, IReadOnlyList<LongCall> Longest, IReadOnlyList<IdleInterval> LongestIdle, MetricsCoverage Coverage);

/// <summary>Timing that providers reported. Only provider times are used: the time at which Atlas saw an
/// event says nothing about how long work took. The report describes work and does not rate an agent.</summary>
public static class ActivityMetrics
{
    public static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(5), MaxCall = TimeSpan.FromHours(24);
    private const int MaxListed = 10;

    private sealed class Call
    {
        public string? Tool;
        public DateTimeOffset? Start, End;
        public bool Started, Ended, Failed;
        public long Order;
    }

    public static MetricsReport Compute(IEnumerable<MonitorActivityEntry> entries, bool truncated = false)
    {
        int events = 0, untimed = 0, unpaired = 0, anomalies = 0, gaps = 0;
        var tools = new Dictionary<string, List<Call>>(StringComparer.Ordinal);
        var sessions = new List<SessionMetrics>();
        var longest = new List<LongCall>();
        var idles = new List<IdleInterval>();
        foreach (var group in entries.GroupBy(e => e.Activity.Session))
        {
            var id = group.Key.SessionId.ToString();
            var calls = new Dictionary<AtlasId, Call>();
            var turns = new Dictionary<AtlasId, (DateTimeOffset? Start, DateTimeOffset? End)>();
            var times = new List<DateTimeOffset>();
            foreach (var entry in group.OrderBy(e => e.Sequence))
            {
                events++;
                var e = entry.Activity.Event;
                if (e.SourceAt is { } at)
                    times.Add(at);
                else
                    untimed++;
                if (e.Signal is MonitorSignal.SourceGap or MonitorSignal.ScopeLost)
                    gaps++;
                if (e.CallId is { } callId && e.Signal is MonitorSignal.ToolStarted or MonitorSignal.ToolCompleted or MonitorSignal.ToolFailed or MonitorSignal.ToolUnknown)
                {
                    if (!calls.TryGetValue(callId, out var call))
                        calls[callId] = call = new() { Order = entry.Sequence };
                    call.Tool ??= e.Tool;
                    if (e.Signal == MonitorSignal.ToolStarted)
                    {
                        call.Started = true;
                        call.Start ??= e.SourceAt;
                    }
                    else if (e.Signal != MonitorSignal.ToolUnknown)
                    {
                        call.Ended = true;
                        call.End ??= e.SourceAt;
                        call.Failed |= e.Signal == MonitorSignal.ToolFailed;
                    }
                }
                if (e.TurnId is { } turnId && e.Signal is MonitorSignal.TurnStarted or MonitorSignal.TurnCompleted or MonitorSignal.TurnFailed or MonitorSignal.TurnInterrupted or MonitorSignal.TurnStopped)
                {
                    var turn = turns.GetValueOrDefault(turnId);
                    turns[turnId] = e.Signal == MonitorSignal.TurnStarted ? turn with { Start = turn.Start ?? e.SourceAt } : turn with { End = turn.End ?? e.SourceAt };
                }
            }

            var intervals = new List<(DateTimeOffset From, DateTimeOffset To)>();
            int retries = 0;
            string? failed = null;
            foreach (var call in calls.Values.OrderBy(c => c.Order))
            {
                if (!call.Started || !call.Ended)
                    unpaired++;
                if (failed is not null && call.Tool == failed)
                    retries++;
                failed = call.Failed ? call.Tool : null;
                var name = call.Tool ?? "unknown";
                if (!tools.TryGetValue(name, out var list))
                    tools[name] = list = [];
                list.Add(call);
                if (Duration(call.Start, call.End) is not { } duration)
                {
                    if (call is { Start: not null, End: not null })
                    {
                        anomalies++;
                        call.Start = call.End = null;
                    }
                    continue;
                }
                intervals.Add((call.Start!.Value, call.End!.Value));
                longest.Add(new(id, call.Tool, call.Start.Value, duration.TotalSeconds, call.Failed));
            }
            // Idle time lies between events and outside running calls. An open call is not idle time.
            var marks = Merge([.. times.Select(t => (t, t)), .. intervals]);
            double idle = 0;
            for (int i = 1; i < marks.Count; i++)
                if (marks[i].From - marks[i - 1].To is var quiet && quiet >= IdleAfter)
                {
                    idle += quiet.TotalSeconds;
                    idles.Add(new(id, marks[i - 1].To, marks[i].From, quiet.TotalSeconds));
                }
            var turnSeconds = turns.Values.Select(t => Duration(t.Start, t.End)?.TotalSeconds).OfType<double>().Order().ToArray();
            sessions.Add(new(id, calls.Count, calls.Values.Count(c => c.Failed), retries, turns.Count, Percentile(turnSeconds, 0.5), times.Count == 0 ? null : times.Min(), times.Count == 0 ? null : times.Max(),
                Merge(intervals).Sum(i => (i.To - i.From).TotalSeconds), idle, times.Count == 0 ? null : (times.Max() - times.Min()).TotalSeconds));
        }
        var byTool = tools.Select(t =>
        {
            var seconds = t.Value.Select(c => Duration(c.Start, c.End)?.TotalSeconds).OfType<double>().Order().ToArray();
            return new ToolMetrics(t.Key, t.Value.Count, t.Value.Count(c => c.Ended && !c.Failed), t.Value.Count(c => c.Failed), t.Value.Count(c => !c.Ended), seconds.Length, seconds.Sum(), Percentile(seconds, 0.5), Percentile(seconds, 0.95));
        }).OrderByDescending(t => t.TotalSeconds).ThenByDescending(t => t.Calls).ThenBy(t => t.Tool, StringComparer.Ordinal).ToArray();
        return new(byTool, [.. sessions.OrderByDescending(s => s.LastAt)], [.. longest.OrderByDescending(c => c.Seconds).Take(MaxListed)], [.. idles.OrderByDescending(i => i.Seconds).Take(MaxListed)],
            new(events, untimed, unpaired, anomalies, gaps, truncated));
    }

    /// <summary>Null when a time is missing or the pair is impossible, for example after a clock change.</summary>
    private static TimeSpan? Duration(DateTimeOffset? from, DateTimeOffset? to) => from is { } a && to is { } b && b >= a && b - a <= MaxCall ? b - a : null;
    private static double? Percentile(double[] sorted, double rank) => sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(rank * sorted.Length) - 1];
    private static List<(DateTimeOffset From, DateTimeOffset To)> Merge(List<(DateTimeOffset From, DateTimeOffset To)> intervals)
    {
        var merged = new List<(DateTimeOffset From, DateTimeOffset To)>();
        foreach (var interval in intervals.OrderBy(i => i.From))
            if (merged.Count != 0 && interval.From <= merged[^1].To)
                merged[^1] = (merged[^1].From, interval.To > merged[^1].To ? interval.To : merged[^1].To);
            else
                merged.Add(interval);
        return merged;
    }
}
