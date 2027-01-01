namespace AgentRunAtlas.Hub.Health;

/// <param name="ContactAt">Last signed contact since this hub process started.</param>
/// <param name="Problems">Reasons that are already known, such as a refused project.</param>
public sealed record NodeSignals(DateTimeOffset HubStartedAt, DateTimeOffset? ContactAt, DateTimeOffset? LastSeenAt, double? ClockSkewSeconds, long Lag, int Gaps, IReadOnlyList<string> Problems);

/// <summary>Node state from signed contact only. A hub that has just started does not know yet, and
/// says so; quiet sessions on a connected node are never a reason to call the node unhealthy.</summary>
public static class NodeHealth
{
    public static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(45);
    public const long LagLimit = 1000;
    public const double SkewLimit = 30;

    public static (string State, IReadOnlyList<string> Reasons) Evaluate(NodeSignals signals, DateTimeOffset now)
    {
        var contact = signals.ContactAt;
        if (contact is null && now - signals.HubStartedAt < OfflineAfter)
            return ("unknown", ["No signed contact since the hub started"]);
        if (contact is null || now - contact > OfflineAfter)
            return ("offline", [contact is null && signals.LastSeenAt is null ? "No signed contact yet" : $"No signed contact for more than {OfflineAfter.TotalSeconds:0} seconds"]);
        var reasons = new List<string>(signals.Problems);
        if (signals.Lag > LagLimit)
            reasons.Add($"{signals.Lag} events are not synchronized yet");
        if (signals.Gaps > 0)
            reasons.Add("Some events were deleted on the node before the hub received them");
        if (signals.ClockSkewSeconds is { } skew && Math.Abs(skew) > SkewLimit)
            reasons.Add("The node's clock differs from the hub's clock");
        return reasons.Count == 0 ? ("online", []) : ("degraded", reasons);
    }
}
