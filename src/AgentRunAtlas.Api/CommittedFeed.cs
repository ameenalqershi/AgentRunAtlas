using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Storage;

namespace AgentRunAtlas.Api;

public sealed record FeedRecord(long Start, long End, RangeKind Kind, AgentEventDto? Event);
public sealed record FeedPage(long HighWatermark, long NextOffset, IReadOnlyList<FeedRecord> Records);

/// <summary>One authorized source generation; byte offsets are contiguous sequence boundaries,
/// including rejected records. A snapshot can be paged at a fixed, committed watermark.</summary>
public sealed class CommittedFeed(SqliteEventStore store, SourceScope scope)
{
    public const int MaxPage = 64;
    public FeedPage Read(long offset, int limit = 32, long? through = null)
    {
        if (offset < 0 || limit is < 1 or > MaxPage || through < offset)
            throw new ArgumentException("Invalid feed range.");
        var page = store.ReadCommittedPage(scope, offset, limit);
        var target = through ?? page.HighWatermark.Offset;
        if (target > page.HighWatermark.Offset)
            throw new ArgumentException("Watermark is not committed.");
        var result = new List<FeedRecord>();
        var next = offset;
        foreach (var record in page.Records)
        {
            if (record.Range.Start >= target)
                break;
            if (record.Range.End > target)
                throw new ArgumentException("Watermark is not a record boundary.");
            result.Add(new(record.Range.Start, record.Range.End, record.Range.Kind,
                record.Event is { } e ? EventNormalizer.ToContract(e) : null));
            next = record.Range.End;
        }
        return new(target, next, result.AsReadOnly());
    }
}
