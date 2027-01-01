using System.Buffers;
using System.Text.Json;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Runtime.LogReading;

/// <summary>
/// Reads an already-authorized, exclusively leased, seekable source snapshot.
/// The caller supplies a stable generation from filesystem/provider identity, never just file size.
/// </summary>
public sealed class IncrementalJsonlReader(JsonlReaderOptions? options = null)
{
    private readonly JsonlReaderOptions options = options ?? new();

    public async ValueTask<LogReadBatch> ReadBatchAsync(Stream stream, AtlasId generation, LogCursor cursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(cursor);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("A readable, seekable stream is required.", nameof(stream));
        cancellationToken.ThrowIfCancellationRequested();
        var snapshotLength = stream.Length;
        var active = cursor.Generation == generation ? cursor : new LogCursor(generation);
        var problems = new List<LogReadProblem>();
        var records = new List<LogRecord>();
        if (active != cursor)
            problems.Add(new(LogProblemKind.SourceRotated, cursor.Offset, cursor.Offset));
        if (active.Offset > snapshotLength)
            return new(cursor, cursor, [], [new(LogProblemKind.Truncated, snapshotLength, active.Offset)],
                0, false, true, requiresNewGeneration: true);

        stream.Seek(active.Offset, SeekOrigin.Begin);
        using var buffers = new ReadBuffers(options);
        var readBuffer = buffers.Read;
        var lineBuffer = buffers.Line;
        var position = active.Offset;
        var safeOffset = active.Offset;
        var lineStart = active.Offset;
        var gapStart = active.Offset;
        var discarding = active.DiscardingOversizedRecord;
        var lineLength = 0;
        var handledLines = 0;
        while (position < snapshotLength && position - active.Offset < options.MaxBatchBytes
            && handledLines < options.MaxRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = Math.Min(snapshotLength - position, options.MaxBatchBytes - (position - active.Offset));
            var count = await stream.ReadAsync(readBuffer.AsMemory(0, (int)Math.Min(options.ReadBufferBytes, remaining)), cancellationToken);
            if (count == 0)
                return new(cursor, cursor, [], [new(LogProblemKind.SourceChangedDuringRead, active.Offset, position)],
                    (int)(position - active.Offset), false, true, requiresNewGeneration: true);
            for (var i = 0; i < count && handledLines < options.MaxRecords; i++)
            {
                var value = readBuffer[i];
                position++;
                if (discarding)
                {
                    if (value != (byte)'\n')
                        continue;
                    problems.Add(new(LogProblemKind.RecordTooLarge, gapStart, position));
                    discarding = false;
                    lineStart = safeOffset = position;
                    handledLines++;
                }
                else if (value == (byte)'\n')
                {
                    var payloadLength = lineLength > 0 && lineBuffer[lineLength - 1] == (byte)'\r' ? lineLength - 1 : lineLength;
                    var problem = ValidateRecord(lineBuffer.AsSpan(0, payloadLength));
                    if (problem is { } kind)
                        problems.Add(new(kind, lineStart, position));
                    else
                        records.Add(new LogRecord(lineStart, position, lineBuffer.AsSpan(0, payloadLength).ToArray()));
                    lineLength = 0;
                    lineStart = safeOffset = position;
                    handledLines++;
                }
                else if (lineLength < options.MaxRecordBytes)
                {
                    lineBuffer[lineLength++] = value;
                }
                else
                {
                    discarding = true;
                    gapStart = lineStart;
                    lineLength = 0;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (stream.Length < snapshotLength)
            return new(cursor, cursor, [], [new(LogProblemKind.SourceChangedDuringRead, active.Offset, position)],
                (int)(position - active.Offset), false, true, requiresNewGeneration: true);
        if (discarding && position > gapStart)
        {
            problems.Add(new(LogProblemKind.RecordTooLarge, gapStart, position));
            safeOffset = position;
        }

        return new(cursor, new LogCursor(generation, safeOffset, discarding), records, problems,
            (int)(position - active.Offset), discarding || lineLength > 0, position >= snapshotLength);
    }

    public async ValueTask<LogCursor> ReadAndCommitAsync(Stream stream, AtlasId generation, LogCursor cursor,
        ILogBatchCommitter committer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(committer);
        var batch = await ReadBatchAsync(stream, generation, cursor, cancellationToken);
        if (batch.RequiresNewGeneration)
            throw new SourceGenerationRequiredException();
        if (batch.ProposedCursor == cursor && batch.Problems.Count == 0)
            return cursor;
        await committer.CommitAsync(batch, cancellationToken);
        return batch.ProposedCursor;
    }

    private static LogProblemKind? ValidateRecord(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
            return LogProblemKind.EmptyRecord;
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = 32 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return LogProblemKind.InvalidJson;
            var propertyNames = new Stack<HashSet<string>>();
            propertyNames.Push(new(StringComparer.Ordinal));
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        propertyNames.Push(new(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        propertyNames.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (!propertyNames.Peek().Add(reader.GetString()!))
                            return LogProblemKind.InvalidJson;
                        break;
                    case JsonTokenType.String:
                        _ = reader.GetString();
                        break;
                }
            }
            return null;
        }
        catch (JsonException) { return LogProblemKind.InvalidJson; }
        catch (InvalidOperationException) { return LogProblemKind.InvalidEncoding; }
    }

    private sealed class ReadBuffers(JsonlReaderOptions options) : IDisposable
    {
        public byte[] Read { get; } = ArrayPool<byte>.Shared.Rent(options.ReadBufferBytes);
        public byte[] Line { get; } = ArrayPool<byte>.Shared.Rent(options.MaxRecordBytes);

        public void Dispose()
        {
            // Source payloads must not be visible to the next pool borrower, even after cancellation.
            ArrayPool<byte>.Shared.Return(Read, clearArray: true);
            ArrayPool<byte>.Shared.Return(Line, clearArray: true);
        }
    }
}
