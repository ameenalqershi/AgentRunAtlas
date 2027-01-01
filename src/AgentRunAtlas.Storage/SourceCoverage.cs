namespace AgentRunAtlas.Storage;

public enum RangeKind { Event = 1, EmptyRecord, InvalidJson, InvalidEncoding, OversizedRecord, IgnoredRecord, RejectedMetadata }
public sealed record SourceRange(long Start, long End, RangeKind Kind);
public sealed record SourceCheckpoint(long Offset, bool DiscardingOversizedRecord = false);
public sealed record SessionObservation(string Kind, DateTimeOffset OccurredAt, long Position, string Evidence);

public sealed record CommittedRange(SourceRange Range, AgentRunAtlas.Domain.AgentEvent? Event);
public sealed record CommittedPage(SourceCheckpoint HighWatermark, long NextOffset,
    IReadOnlyList<CommittedRange> Records);
