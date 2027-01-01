using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Claude;
using AgentRunAtlas.Providers.Codex;
using AgentRunAtlas.Runtime.LogReading;

namespace AgentRunAtlas.Monitoring;

public sealed record SourcePumpResult(long Position, bool ReachedSnapshotEnd, bool HasPartialRecord);

/// <summary>One bounded reader batch from a source already authorized by its catalog.
/// Callers control source order and cadence. Each open rechecks native identity.</summary>
public static class AuthorizedSourcePump
{
    private static JsonlReaderOptions Options(int maxRecordBytes) =>
        new(maxRecordBytes, maxBatchBytes: 4 * 1024 * 1024, maxRecords: 1024, readBufferBytes: 64 * 1024);

    public static async Task<SourcePumpResult> CodexAsync(CodexSourceCatalog catalog, AtlasId generation,
        string privateJournalDatabase, CancellationToken cancellationToken = default)
    {
        using var journal = catalog.CreateJournal(generation, privateJournalDatabase);
        using var input = catalog.OpenRead(generation);
        var batch = await new IncrementalJsonlReader(Options(CodexAdapter.MaxRowBytes)).ReadBatchAsync(input, generation,
            journal.ReadCursor(generation), cancellationToken);
        await journal.CommitAsync(batch, cancellationToken);
        return new(journal.ReadCursor(generation).Offset, batch.ReachedSnapshotEnd, batch.HasPartialRecord);
    }

    public static async Task<SourcePumpResult> ClaudeAsync(ClaudeSourceCatalog catalog, AtlasId generation,
        string privateJournalDatabase, string approvedWorkingRoot, ReadOnlyMemory<byte> ownerKey,
        CancellationToken cancellationToken = default)
    {
        using var journal = catalog.CreateJournal(generation, privateJournalDatabase, approvedWorkingRoot, ownerKey.Span);
        using var input = catalog.Open(generation);
        var cursor = journal.ReadCheckpoint();
        var batch = await new IncrementalJsonlReader(Options(ClaudeAdapter.MaxRowBytes))
            .ReadBatchAsync(input, generation, new(generation, cursor.Offset, cursor.DiscardingOversizedRecord), cancellationToken);
        if (batch.RequiresNewGeneration)
            throw new SourceGenerationRequiredException();
        var ranges = batch.Records.Select(r => (r.StartOffset, Record: (LogRecord?)r, Problem: (LogReadProblem?)null)).Concat(
            batch.Problems.Where(p => p.EndOffset > p.StartOffset).Select(p => (p.StartOffset, Record: (LogRecord?)null, Problem: (LogReadProblem?)p)))
            .OrderBy(x => x.StartOffset);
        var entries = ranges.Select(range => range.Record is { } row
            ? new ClaudeJournalEntry(row.StartOffset, row.EndOffset, row.Utf8)
            : new ClaudeJournalEntry(range.Problem!.StartOffset, range.Problem.EndOffset, default, range.Problem.Kind switch
            {
                LogProblemKind.EmptyRecord => ClaudeGapKind.EmptyRecord,
                LogProblemKind.InvalidJson => ClaudeGapKind.InvalidJson,
                LogProblemKind.InvalidEncoding => ClaudeGapKind.InvalidEncoding,
                LogProblemKind.RecordTooLarge => ClaudeGapKind.OversizedRecord,
                _ => throw new SourceGenerationRequiredException()
            }, range.Problem.EndOffset == batch.ProposedCursor.Offset && batch.ProposedCursor.DiscardingOversizedRecord)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        if (entries.Length != 0 && journal.AppendBatch(entries).Status is not (JournalStatus.Committed or JournalStatus.Replayed))
            throw new InvalidOperationException("Claude journal could not commit the reader receipt.");
        // The batch commits atomically, so a failure resumes at the last durable receipt. Never publish the reader's proposed position speculatively.
        return new(journal.Cursor, batch.ReachedSnapshotEnd, batch.HasPartialRecord);
    }
}
