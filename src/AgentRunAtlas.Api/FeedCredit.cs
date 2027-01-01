
namespace AgentRunAtlas.Api;

/// <summary>At most one unacknowledged page per connection. Acknowledgement is
/// flow control, not evidence of durable client persistence.</summary>
internal sealed class FeedCredit
{
    private readonly object gate = new();
    private long? pending;
    private TaskCompletionSource? signal;
    internal Task Offer(long offset)
    {
        lock (gate)
        {
            if (pending.HasValue)
                throw new InvalidOperationException("Credit exhausted.");
            pending = offset;
            signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return signal.Task;
        }
    }
    internal bool Acknowledge(long offset)
    {
        lock (gate)
        {
            if (pending != offset || signal is null)
                return false;
            pending = null;
            signal.TrySetResult();
            signal = null;
            return true;
        }
    }
}
