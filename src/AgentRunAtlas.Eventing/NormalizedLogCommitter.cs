using AgentRunAtlas.Application;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.LogReading;
using AgentRunAtlas.Storage;

namespace AgentRunAtlas.Eventing;

/// <summary>Bridge for already normalized metadata-only JSONL. Provider mapping and authorized
/// source generation management are intentionally separate. No raw record data is persisted.</summary>
public sealed class NormalizedLogCommitter(SqliteEventStore store, SourceScope authorizedSource) : ILogBatchCommitter
{
    public ValueTask CommitAsync(LogReadBatch batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.RequiresNewGeneration || batch.ProposedCursor.Generation != authorizedSource.Generation)
            throw new SourceGenerationRequiredException();
        var rotated = batch.PreviousCursor.Generation != authorizedSource.Generation;
        var expected = rotated ? new SourceCheckpoint(0) : new(batch.PreviousCursor.Offset, batch.PreviousCursor.DiscardingOversizedRecord);
        var next = new SourceCheckpoint(batch.ProposedCursor.Offset, batch.ProposedCursor.DiscardingOversizedRecord);
        var ranges = new List<SourceRange>();
        var events = new List<AgentEvent>();
        foreach (var record in batch.Records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = EventNormalizer.Read(record.Utf8);
            if (result.Event is { } value && result.Accepted)
            {
                // Source record position must be established by the trusted adapter, not overwritten silently.
                if (value.Key.Position != record.StartOffset || value.Key.SourceId != authorizedSource.Generation ||
                   value.Key.Session.DeviceId != authorizedSource.DeviceId || value.Key.Session.ProjectId != authorizedSource.ProjectId ||
                   value.Key.Session.Provider != authorizedSource.Provider)
                    ranges.Add(new(record.StartOffset, record.EndOffset, RangeKind.RejectedMetadata));
                else
                {
                    events.Add(value);
                    ranges.Add(new(record.StartOffset, record.EndOffset, RangeKind.Event));
                }
            }
            else
                ranges.Add(new(record.StartOffset, record.EndOffset, RangeKind.RejectedMetadata));
        }
        foreach (var problem in batch.Problems)
        {
            if (problem.Kind == LogProblemKind.SourceRotated && rotated && problem.StartOffset == problem.EndOffset)
                continue;
            var kind = problem.Kind switch
            {
                LogProblemKind.EmptyRecord => RangeKind.EmptyRecord,
                LogProblemKind.InvalidJson => RangeKind.InvalidJson,
                LogProblemKind.InvalidEncoding => RangeKind.InvalidEncoding,
                LogProblemKind.RecordTooLarge => RangeKind.OversizedRecord,
                _ => throw new SourceGenerationRequiredException()
            };
            ranges.Add(new(problem.StartOffset, problem.EndOffset, kind));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (expected == next && ranges.Count == 0 && events.Count == 0)
        {
            if (store.GetCheckpoint(authorizedSource) != next)
                throw new InvalidOperationException("Reload the durable source cursor.");
            return ValueTask.CompletedTask;
        }
        var resultCommit = store.Commit(authorizedSource, expected, next, events.OrderBy(x => x.Key.Position).ToArray(), ranges.OrderBy(x => x.Start).ToArray());
        if (resultCommit.Status is not (CommitStatus.Committed or CommitStatus.Replayed) ||
            resultCommit.PersistedCursor != next.Offset || resultCommit.DiscardingOversizedRecord != next.DiscardingOversizedRecord)
            throw new InvalidOperationException("Durable cursor conflict; reload the checkpoint.");
        return ValueTask.CompletedTask;
    }
}
