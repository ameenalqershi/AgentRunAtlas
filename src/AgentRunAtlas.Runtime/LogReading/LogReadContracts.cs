using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Runtime.LogReading;

public sealed record LogCursor
{
    public AtlasId Generation { get; }
    public long Offset { get; }
    public bool DiscardingOversizedRecord { get; }

    public LogCursor(AtlasId generation, long offset = 0, bool discardingOversizedRecord = false)
    {
        ArgumentNullException.ThrowIfNull(generation);
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (offset == 0 && discardingOversizedRecord)
            throw new ArgumentException("A discard cursor must follow consumed bytes.");
        (Generation, Offset, DiscardingOversizedRecord) = (generation, offset, discardingOversizedRecord);
    }
}

public sealed record JsonlReaderOptions
{
    public int MaxRecordBytes { get; }
    public int MaxBatchBytes { get; }
    public int MaxRecords { get; }
    public int ReadBufferBytes { get; }

    public JsonlReaderOptions(int maxRecordBytes = 64 * 1024, int maxBatchBytes = 1024 * 1024,
        int maxRecords = 256, int readBufferBytes = 16 * 1024)
    {
        if (maxRecordBytes is < 1 or > 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxRecordBytes));
        if (maxBatchBytes <= maxRecordBytes || maxBatchBytes > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxBatchBytes));
        if (maxRecords is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(maxRecords));
        if (readBufferBytes is < 1 or > 64 * 1024 || readBufferBytes > maxBatchBytes)
            throw new ArgumentOutOfRangeException(nameof(readBufferBytes));
        (MaxRecordBytes, MaxBatchBytes, MaxRecords, ReadBufferBytes) =
            (maxRecordBytes, maxBatchBytes, maxRecords, readBufferBytes);
    }
}

public enum LogProblemKind { EmptyRecord, InvalidJson, InvalidEncoding, RecordTooLarge, SourceRotated, Truncated, SourceChangedDuringRead }

/// <summary>Content-free receipt for a rejected byte range or a source identity change.</summary>
public sealed record LogReadProblem(LogProblemKind Kind, long StartOffset, long EndOffset);

public sealed class LogRecord
{
    public long StartOffset { get; }
    public long EndOffset { get; }
    /// <summary>Transient adapter input, excluding LF/CRLF. Never persist or log this raw value.</summary>
    public ReadOnlyMemory<byte> Utf8 { get; }

    internal LogRecord(long startOffset, long endOffset, byte[] utf8) =>
        (StartOffset, EndOffset, Utf8) = (startOffset, endOffset, utf8);

    public override string ToString() => $"LogRecord({StartOffset}..{EndOffset}, {Utf8.Length} bytes)";
}

public sealed class LogReadBatch
{
    public LogCursor PreviousCursor { get; }
    public LogCursor ProposedCursor { get; }
    public IReadOnlyList<LogRecord> Records { get; }
    public IReadOnlyList<LogReadProblem> Problems { get; }
    public int BytesScanned { get; }
    public bool HasPartialRecord { get; }
    public bool ReachedSnapshotEnd { get; }
    public bool RequiresNewGeneration { get; }

    internal LogReadBatch(LogCursor previous, LogCursor proposed, List<LogRecord> records,
        List<LogReadProblem> problems, int bytesScanned, bool hasPartialRecord,
        bool reachedSnapshotEnd, bool requiresNewGeneration = false)
    {
        (PreviousCursor, ProposedCursor, BytesScanned, HasPartialRecord, ReachedSnapshotEnd, RequiresNewGeneration) =
            (previous, proposed, bytesScanned, hasPartialRecord, reachedSnapshotEnd, requiresNewGeneration);
        Records = records.AsReadOnly();
        Problems = problems.AsReadOnly();
    }
}

/// <summary>
/// Normalize records, then atomically persist events, gap receipts and ProposedCursor.
/// Completion means durable success. Do not store raw LogRecord bytes. Implemented by EVT-01.
/// </summary>
public interface ILogBatchCommitter
{
    ValueTask CommitAsync(LogReadBatch batch, CancellationToken cancellationToken);
}

public sealed class SourceGenerationRequiredException : InvalidOperationException
{
    public SourceGenerationRequiredException() : base("The source changed; obtain a new generation before resuming.") { }
}
