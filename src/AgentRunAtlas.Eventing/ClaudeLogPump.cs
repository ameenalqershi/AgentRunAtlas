using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Claude;
using AgentRunAtlas.Runtime.LogReading;

namespace AgentRunAtlas.Eventing;

/// <summary>
/// Authorized, exclusively leased source reader to provider-local journal.
/// Each range commits independently; restart reloads the authenticated checkpoint.
/// Not ILogBatchCommitter: it does not promise atomicity across the whole batch.
/// Does not publish effects or authorize the source; caller owns those boundaries.
/// </summary>
public sealed class ClaudeLogPump(IncrementalJsonlReader reader, ClaudeJournal journal)
{
    public async ValueTask<LogCursor> ReadAndPersistAsync(Stream authorizedStream, AtlasId generation,
        CancellationToken cancellationToken = default)
    {
        if (generation != journal.Generation)
            throw new SourceGenerationRequiredException();
        var checkpoint = journal.ReadCheckpoint();
        var cursor = new LogCursor(generation, checkpoint.Offset, checkpoint.DiscardingOversizedRecord);
        var batch = await reader.ReadBatchAsync(authorizedStream, generation, cursor, cancellationToken);
        if (batch.RequiresNewGeneration || batch.ProposedCursor.Generation != generation)
            throw new SourceGenerationRequiredException();

        var items = new List<(long Start, long End, LogRecord? Row, ClaudeGapKind? Gap)>();
        foreach (var row in batch.Records)
            items.Add((row.StartOffset, row.EndOffset, row, null));
        foreach (var problem in batch.Problems)
        {
            var kind = problem.Kind switch
            {
                LogProblemKind.EmptyRecord => ClaudeGapKind.EmptyRecord,
                LogProblemKind.InvalidJson => ClaudeGapKind.InvalidJson,
                LogProblemKind.InvalidEncoding => ClaudeGapKind.InvalidEncoding,
                LogProblemKind.RecordTooLarge => ClaudeGapKind.OversizedRecord,
                _ => throw new SourceGenerationRequiredException()
            };
            items.Add((problem.StartOffset, problem.EndOffset, null, kind));
        }
        items.Sort((a, b) => a.Start.CompareTo(b.Start));
        // Validate the whole range layout before committing any of it.
        long expected = cursor.Offset;
        foreach (var item in items)
        {
            if (item.Start != expected || item.End <= item.Start || item.End > batch.ProposedCursor.Offset)
                throw new InvalidDataException("Non-contiguous Claude reader batch.");
            expected = item.End;
        }
        if (expected != batch.ProposedCursor.Offset)
            throw new InvalidDataException("Incomplete Claude reader coverage.");
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool discarding = item.End == batch.ProposedCursor.Offset && batch.ProposedCursor.DiscardingOversizedRecord;
            var result = item.Row is { } row
                ? journal.Append(row.StartOffset, row.EndOffset, row.Utf8)
                : journal.AppendGap(item.Start, item.End, item.Gap!.Value, discarding);
            // Replayed receipts must not be emitted as new effects; this pump never emits.
            if (result.Status is not (JournalStatus.Committed or JournalStatus.Replayed) ||
                result.Cursor != item.End || journal.ReadCheckpoint() != new ClaudeCheckpoint(item.End, discarding))
                throw new InvalidOperationException("Claude journal stopped; reload its durable checkpoint.");
        }
        if (journal.ReadCheckpoint() != new ClaudeCheckpoint(batch.ProposedCursor.Offset, batch.ProposedCursor.DiscardingOversizedRecord))
            throw new InvalidOperationException("Claude journal changed; reload its durable checkpoint.");
        return batch.ProposedCursor;
    }
}
