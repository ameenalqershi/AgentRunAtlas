namespace AgentRunAtlas.Planning;

/// <summary>Bounded periodic reconciliation with cancellation and single admission.
/// Consumers receive explicit missing/invalid views; failed delivery is not silently ignored.</summary>
public sealed class PlanRefreshLoop(PlanMonitor monitor, TimeProvider? clock = null)
{
    private int running;
    public async Task RunAsync(Func<PlanView, CancellationToken, ValueTask> publish, TimeSpan interval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (interval < TimeSpan.FromMilliseconds(100) || interval > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(interval));
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("Refresh already running.");
        var time = clock ?? TimeProvider.System;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await publish(monitor.Refresh(time.GetUtcNow()), cancellationToken);
                await Task.Delay(interval, time, cancellationToken);
            }
        }
        finally { Volatile.Write(ref running, 0); }
    }
}
