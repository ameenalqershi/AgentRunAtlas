using AgentRunAtlas.Domain;
using AgentRunAtlas.Intelligence.Metrics;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Runtime.Monitoring;
using Xunit;

namespace AgentRunAtlas.Intelligence.Tests;

public sealed class MetricsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly SessionKey Session = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.ClaudeCode, new(Guid.NewGuid()));
    private readonly Dictionary<string, AtlasId> calls = [];
    private readonly List<MonitorActivityEntry> entries = [];
    private void Add(MonitorSignal signal, double? second, string? call = null, string? tool = null, AtlasId? turn = null) => entries.Add(new(entries.Count + 1,
        new(Session, new(Guid.NewGuid()), new(new(Guid.NewGuid()), signal, second is { } s ? Start.AddSeconds(s) : null, TurnId: turn, CallId: call is null ? null : Id(call), Tool: tool), Start.AddDays(9), false)));
    private AtlasId Id(string call) => calls.TryGetValue(call, out var id) ? id : calls[call] = new(Guid.NewGuid());
    private MetricsReport Report() => ActivityMetrics.Compute(entries);

    [Fact]
    public void DurationsComeFromProviderTimesAndParallelWorkCountsOnce()
    {
        Add(MonitorSignal.ToolStarted, 0, "a", "Bash");
        Add(MonitorSignal.ToolStarted, 5, "b", "Read");
        Add(MonitorSignal.ToolCompleted, 10, "a");
        Add(MonitorSignal.ToolCompleted, 12, "b");
        var report = Report();
        Assert.Equal(10, report.Tools.Single(t => t.Tool == "Bash").MedianSeconds);
        Assert.Equal((12d, 0d, 12d), (report.Sessions[0].ActiveSeconds, report.Sessions[0].IdleSeconds, report.Sessions[0].SpanSeconds!.Value));
        Assert.Equal("Bash", report.Longest[0].Tool);
        // Totals agree between the two views.
        Assert.Equal(report.Tools.Sum(t => t.Calls), report.Sessions.Sum(s => s.Calls));
    }

    [Fact]
    public void MissingAndImpossibleTimesAreCountedAndNeverGuessed()
    {
        Add(MonitorSignal.ToolStarted, null, "a", "Bash");
        Add(MonitorSignal.ToolCompleted, 10, "a");
        Add(MonitorSignal.ToolStarted, 20, "back", "Bash");
        Add(MonitorSignal.ToolCompleted, 15, "back");
        Add(MonitorSignal.ToolStarted, 30, "open", "Bash");
        Add(MonitorSignal.SourceGap, 31);
        var report = Report();
        var bash = Assert.Single(report.Tools);
        Assert.Equal((3, 2, 1, 0), (bash.Calls, bash.Completed, bash.Open, bash.Measured));
        Assert.Null(bash.MedianSeconds);
        Assert.Equal(new MetricsCoverage(6, 1, 1, 1, 1, false), report.Coverage);
    }

    [Fact]
    public void EventsOutOfOrderGiveTheSameTiming()
    {
        Add(MonitorSignal.ToolCompleted, 9, "a");
        Add(MonitorSignal.ToolStarted, 3, "a", "Edit");
        Assert.Equal(6, Assert.Single(Report().Tools).MedianSeconds);
    }

    [Fact]
    public void IdleTimeExcludesARunningCallAndRetriesFollowAFailureOfTheSameTool()
    {
        var turn = new AtlasId(Guid.NewGuid());
        Add(MonitorSignal.TurnStarted, 0, turn: turn);
        Add(MonitorSignal.ToolStarted, 0, "a", "Bash");
        Add(MonitorSignal.ToolFailed, 900, "a");
        Add(MonitorSignal.ToolStarted, 901, "b", "Bash");
        Add(MonitorSignal.ToolCompleted, 902, "b");
        Add(MonitorSignal.ToolStarted, 1502, "c", "Bash");
        Add(MonitorSignal.ToolCompleted, 1503, "c");
        Add(MonitorSignal.TurnCompleted, 1504, turn: turn);
        var session = Assert.Single(Report().Sessions);
        Assert.Equal((1, 1, 1504d, 600d), (session.Failed, session.RetriesAfterFailure, session.MedianTurnSeconds!.Value, session.IdleSeconds));
        Assert.Equal(600, Assert.Single(Report().LongestIdle).Seconds);
    }

    [Fact]
    public void EmptyInputHasNoNumbers() => Assert.Equal((0, 0), (ActivityMetrics.Compute([]).Tools.Count, ActivityMetrics.Compute([]).Coverage.Events));
}
