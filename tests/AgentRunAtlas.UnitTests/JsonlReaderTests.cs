using System.Text;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.LogReading;
using static AgentRunAtlas.UnitTests.DomainTests;

namespace AgentRunAtlas.UnitTests;

public sealed class JsonlReaderTests
{
    private static MemoryStream Source(string value)
    {
        var stream = new MemoryStream();
        stream.Write(Encoding.UTF8.GetBytes(value));
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public async Task Complete_records_preserve_byte_offsets_across_utf8_and_crlf()
    {
        using var source = Source("{\"text\":\"مرحبا\"}\r\n{\"n\":2}\n");
        var batch = await new IncrementalJsonlReader(new(readBufferBytes: 1)).ReadBatchAsync(source, Other, new(Other));
        Assert.Equal(2, batch.Records.Count);
        Assert.Empty(batch.Problems);
        Assert.Equal(0, batch.Records[0].StartOffset);
        Assert.Equal(batch.Records[0].EndOffset, batch.Records[1].StartOffset);
        Assert.Equal(source.Length, batch.ProposedCursor.Offset);
        Assert.Equal("{\"text\":\"مرحبا\"}", Encoding.UTF8.GetString(batch.Records[0].Utf8.Span));
        Assert.False(batch.HasPartialRecord);
        Assert.True(batch.ReachedSnapshotEnd);
    }

    [Fact]
    public async Task Partial_utf8_and_missing_newline_are_replayed_after_append()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"text\":\"é\"}\n");
        var split = Array.IndexOf(bytes, (byte)0xc3) + 1;
        using var source = new MemoryStream();
        source.Write(bytes.AsSpan(0, split));
        var reader = new IncrementalJsonlReader(new(readBufferBytes: 2));
        var cursor = new LogCursor(Other);
        var partial = await reader.ReadBatchAsync(source, Other, cursor);
        Assert.Empty(partial.Records);
        Assert.Empty(partial.Problems);
        Assert.Equal(cursor, partial.ProposedCursor);
        Assert.True(partial.HasPartialRecord);
        source.Position = source.Length;
        source.Write(bytes.AsSpan(split));
        var complete = await reader.ReadBatchAsync(source, Other, cursor);
        Assert.Single(complete.Records);
        Assert.Equal(bytes.Length, complete.ProposedCursor.Offset);
        Assert.False(complete.HasPartialRecord);
    }

    [Fact]
    public async Task Complete_json_without_newline_remains_pending()
    {
        using var source = Source("{}\n{\"n\":1}");
        var batch = await new IncrementalJsonlReader().ReadBatchAsync(source, Other, new(Other));
        Assert.Single(batch.Records);
        Assert.Equal(3, batch.ProposedCursor.Offset);
        Assert.True(batch.HasPartialRecord);
    }

    [Fact]
    public async Task Malformed_empty_duplicate_and_invalid_encoding_lines_have_content_free_receipts()
    {
        using var source = Source("\n{bad}\n{\"n\":1,\"n\":2}\n{\"secret\":\"");
        source.Position = source.Length;
        source.WriteByte(0xff);
        source.Write(Encoding.UTF8.GetBytes("\"}\n{\"n\":3}\n"));
        var batch = await new IncrementalJsonlReader().ReadBatchAsync(source, Other, new(Other));
        Assert.Single(batch.Records);
        Assert.Equal(new[] { LogProblemKind.EmptyRecord, LogProblemKind.InvalidJson, LogProblemKind.InvalidJson, LogProblemKind.InvalidEncoding },
            batch.Problems.Select(p => p.Kind));
        Assert.All(batch.Problems, p => Assert.True(p.EndOffset > p.StartOffset));
        Assert.Equal(source.Length, batch.ProposedCursor.Offset);
        Assert.DoesNotContain("secret", string.Join(' ', batch.Problems));
        Assert.DoesNotContain("n\":3", batch.Records[0].ToString());
    }

    [Fact]
    public async Task Record_limit_applies_to_rejected_records_too()
    {
        using var source = Source(new string('\n', 100));
        var batch = await new IncrementalJsonlReader(new(maxRecords: 3)).ReadBatchAsync(source, Other, new(Other));
        Assert.Equal(3, batch.Problems.Count);
        Assert.Equal(3, batch.ProposedCursor.Offset);
        Assert.False(batch.ReachedSnapshotEnd);
    }

    [Fact]
    public async Task Backpressure_does_not_skip_prefetched_records()
    {
        using var source = Source("{\"n\":1}\n{\"n\":2}\n{\"n\":3}\n");
        var reader = new IncrementalJsonlReader(new(maxRecords: 1));
        var cursor = new LogCursor(Other);
        for (var n = 1; n <= 3; n++)
        {
            var batch = await reader.ReadBatchAsync(source, Other, cursor);
            Assert.Equal($"{{\"n\":{n}}}", Encoding.UTF8.GetString(Assert.Single(batch.Records).Utf8.Span));
            Assert.Equal(cursor.Offset, batch.Records[0].StartOffset);
            cursor = batch.ProposedCursor;
        }
        Assert.Equal(source.Length, cursor.Offset);
    }

    [Fact]
    public async Task Byte_budget_rewinds_unfinished_record_and_makes_progress_on_next_batch()
    {
        using var source = Source("{\"n\":1}\n{\"n\":2}\n{\"n\":3}\n");
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 8, maxBatchBytes: 12, readBufferBytes: 3));
        var batch = await reader.ReadBatchAsync(source, Other, new(Other));
        Assert.Single(batch.Records);
        Assert.True(batch.HasPartialRecord);
        Assert.Equal(12, batch.BytesScanned);
        Assert.Equal(8, batch.ProposedCursor.Offset);
        var next = await reader.ReadBatchAsync(source, Other, batch.ProposedCursor);
        Assert.Single(next.Records);
        Assert.Equal(16, next.ProposedCursor.Offset);
    }

    [Fact]
    public async Task Oversized_record_is_discarded_across_bounded_batches_then_reader_recovers()
    {
        using var source = Source(new string('x', 100) + "\n{}\n");
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 8, maxBatchBytes: 16, readBufferBytes: 4));
        var cursor = new LogCursor(Other);
        var gaps = new List<LogReadProblem>();
        var records = new List<LogRecord>();
        var batches = 0;
        while (cursor.Offset < source.Length)
        {
            var batch = await reader.ReadBatchAsync(source, Other, cursor);
            Assert.InRange(batch.BytesScanned, 1, 16);
            Assert.True(batch.ProposedCursor.Offset > cursor.Offset);
            gaps.AddRange(batch.Problems);
            records.AddRange(batch.Records);
            cursor = batch.ProposedCursor;
            Assert.True(++batches < 20);
        }
        Assert.Single(records);
        Assert.Equal(101, records[0].StartOffset);
        Assert.All(gaps, gap => Assert.Equal(LogProblemKind.RecordTooLarge, gap.Kind));
        Assert.Equal(0, gaps[0].StartOffset);
        for (var i = 1; i < gaps.Count; i++)
            Assert.Equal(gaps[i - 1].EndOffset, gaps[i].StartOffset);
        Assert.Equal(101, gaps[^1].EndOffset);
        Assert.False(cursor.DiscardingOversizedRecord);
    }

    [Fact]
    public async Task Same_size_rotation_with_new_identity_starts_new_generation()
    {
        using var original = Source("{\"n\":1}\n");
        using var replacement = Source("{\"n\":2}\n");
        Assert.Equal(original.Length, replacement.Length);
        var reader = new IncrementalJsonlReader();
        var prior = await reader.ReadBatchAsync(original, Other, new(Other));
        var rotated = await reader.ReadBatchAsync(replacement, Session, prior.ProposedCursor);
        Assert.Equal(Session, rotated.ProposedCursor.Generation);
        Assert.Equal(LogProblemKind.SourceRotated, Assert.Single(rotated.Problems).Kind);
        Assert.Equal(0, Assert.Single(rotated.Records).StartOffset);
        Assert.NotEqual(new EventKey(Key(), Other, 0).DedupeKey, new EventKey(Key(), Session, 0).DedupeKey);
    }

    [Fact]
    public async Task Truncation_requires_a_new_identity_instead_of_reusing_old_positions()
    {
        using var source = Source("{}\n{}\n");
        var reader = new IncrementalJsonlReader();
        var read = await reader.ReadBatchAsync(source, Other, new(Other));
        source.SetLength(3);
        var truncated = await reader.ReadBatchAsync(source, Other, read.ProposedCursor);
        Assert.True(truncated.RequiresNewGeneration);
        Assert.Equal(read.ProposedCursor, truncated.ProposedCursor);
        Assert.Empty(truncated.Records);
        Assert.Equal(LogProblemKind.Truncated, Assert.Single(truncated.Problems).Kind);
        await Assert.ThrowsAsync<SourceGenerationRequiredException>(async () =>
            await reader.ReadAndCommitAsync(source, Other, read.ProposedCursor, new TestCommitter()));
        var restarted = await reader.ReadBatchAsync(source, Session, read.ProposedCursor);
        Assert.Single(restarted.Records);
    }

    [Fact]
    public async Task Cancellation_never_returns_or_commits_an_advanced_cursor()
    {
        using var source = Source("{}\n");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var committer = new TestCommitter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await new IncrementalJsonlReader().ReadAndCommitAsync(source, Other, new(Other), committer, cancellation.Token));
        Assert.Null(committer.Committed);
    }

    [Fact]
    public async Task Failed_commit_replays_records_and_successful_commit_resumes_after_them()
    {
        using var source = Source("{\"n\":1}\n{\"n\":2}\n");
        var cursor = new LogCursor(Other);
        var reader = new IncrementalJsonlReader(new(maxRecords: 1));
        var committer = new TestCommitter { Fail = true };
        await Assert.ThrowsAsync<IOException>(async () => await reader.ReadAndCommitAsync(source, Other, cursor, committer));
        Assert.Null(committer.Committed);
        Assert.Equal(0, cursor.Offset);
        var replay = await reader.ReadBatchAsync(source, Other, cursor);
        Assert.Equal(0, Assert.Single(replay.Records).StartOffset);
        committer.Fail = false;
        var committed = await reader.ReadAndCommitAsync(source, Other, cursor, committer);
        Assert.Equal(committer.Committed, committed);
        var resumed = await new IncrementalJsonlReader().ReadBatchAsync(source, Other, committed);
        Assert.Equal("{\"n\":2}", Encoding.UTF8.GetString(Assert.Single(resumed.Records).Utf8.Span));
    }

    [Fact]
    public async Task Cursor_is_not_returned_until_commit_completes()
    {
        using var source = Source("{}\n");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committer = new TestCommitter { Gate = gate.Task };
        var read = new IncrementalJsonlReader().ReadAndCommitAsync(source, Other, new(Other), committer).AsTask();
        Assert.False(read.IsCompleted);
        Assert.Null(committer.Committed);
        gate.SetResult();
        Assert.Equal(3, (await read).Offset);
    }

    [Fact]
    public void Limits_prevent_unbounded_configuration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonlReaderOptions(maxRecordBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonlReaderOptions(maxRecordBytes: 1024 * 1024 + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonlReaderOptions(maxRecordBytes: 16, maxBatchBytes: 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonlReaderOptions(maxRecords: int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonlReaderOptions(readBufferBytes: int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogCursor(Other, -1));
    }

    [Fact]
    public async Task Cancellation_during_read_and_during_commit_preserves_the_durable_cursor()
    {
        using var cancellation = new CancellationTokenSource();
        using var source = new ReadHookStream(Encoding.UTF8.GetBytes("{}\n{}\n"), _ => cancellation.Cancel());
        var committer = new TestCommitter();
        var cursor = new LogCursor(Other);
        var reader = new IncrementalJsonlReader(new(readBufferBytes: 1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.ReadAndCommitAsync(source, Other, cursor, committer, cancellation.Token));
        Assert.Null(committer.Committed);
        Assert.Equal(0, cursor.Offset);

        using var commitCancellation = new CancellationTokenSource();
        using var nextSource = Source("{}\n");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedCommitter = new TestCommitter { Gate = gate.Task };
        var task = reader.ReadAndCommitAsync(nextSource, Other, cursor, blockedCommitter, commitCancellation.Token).AsTask();
        commitCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Null(blockedCommitter.Committed);
        Assert.Single((await reader.ReadBatchAsync(nextSource, Other, cursor)).Records);
    }

    [Fact]
    public async Task Mid_read_truncation_discards_uncommitted_records_and_requires_new_generation()
    {
        using var source = new ReadHookStream(Encoding.UTF8.GetBytes("{}\n{}\n"), stream => stream.SetLength(2));
        var cursor = new LogCursor(Other);
        var batch = await new IncrementalJsonlReader(new(readBufferBytes: 3)).ReadBatchAsync(source, Other, cursor);
        Assert.True(batch.RequiresNewGeneration);
        Assert.Equal(cursor, batch.ProposedCursor);
        Assert.Empty(batch.Records);
        Assert.Equal(LogProblemKind.SourceChangedDuringRead, Assert.Single(batch.Problems).Kind);
    }

    [Fact]
    public async Task Unexpected_early_eof_is_a_source_change_instead_of_a_poll_loop()
    {
        using var source = new EarlyEndStream(Encoding.UTF8.GetBytes("{}\n"));
        var cursor = new LogCursor(Other);
        var batch = await new IncrementalJsonlReader().ReadBatchAsync(source, Other, cursor);
        Assert.True(batch.RequiresNewGeneration);
        Assert.Equal(cursor, batch.ProposedCursor);
        Assert.Empty(batch.Records);
    }

    [Fact]
    public async Task Appends_during_read_are_deferred_to_the_next_snapshot_without_loss()
    {
        using var source = new ReadHookStream(Encoding.UTF8.GetBytes("{}\n"), stream =>
        {
            var position = stream.Position;
            stream.Position = stream.Length;
            stream.Write(Encoding.UTF8.GetBytes("{\"n\":2}\n"));
            stream.Position = position;
        });
        var reader = new IncrementalJsonlReader();
        var first = await reader.ReadBatchAsync(source, Other, new(Other));
        Assert.Single(first.Records);
        Assert.Equal(3, first.ProposedCursor.Offset);
        var second = await reader.ReadBatchAsync(source, Other, first.ProposedCursor);
        Assert.Equal("{\"n\":2}", Encoding.UTF8.GetString(Assert.Single(second.Records).Utf8.Span));
    }

    [Fact]
    public async Task Dense_records_cross_many_batches_without_duplicates_or_missing_offsets()
    {
        const int count = 10_000;
        using var source = Source(string.Concat(Enumerable.Range(0, count).Select(n => $"{{\"n\":{n}}}\n")));
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 32, maxBatchBytes: 127, maxRecords: 7, readBufferBytes: 13));
        var cursor = new LogCursor(Other);
        var expected = 0;
        long previousEnd = 0;
        while (cursor.Offset < source.Length)
        {
            var batch = await reader.ReadBatchAsync(source, Other, cursor);
            Assert.Empty(batch.Problems);
            Assert.InRange(batch.Records.Count, 1, 7);
            foreach (var record in batch.Records)
            {
                Assert.Equal(previousEnd, record.StartOffset);
                Assert.Equal($"{{\"n\":{expected++}}}", Encoding.UTF8.GetString(record.Utf8.Span));
                previousEnd = record.EndOffset;
            }
            Assert.True(batch.ProposedCursor.Offset > cursor.Offset);
            cursor = batch.ProposedCursor;
        }
        Assert.Equal(count, expected);
        Assert.Equal(source.Length, previousEnd);
    }

    [Fact]
    public async Task File_replacement_at_the_same_path_and_size_uses_the_new_generation()
    {
        var directory = Directory.CreateTempSubdirectory("agentrunatlas-rotation-");
        try
        {
            var path = Path.Combine(directory.FullName, "source.jsonl");
            var replacement = Path.Combine(directory.FullName, "replacement.jsonl");
            await File.WriteAllTextAsync(path, "{\"n\":1}\n", new UTF8Encoding(false));
            var reader = new IncrementalJsonlReader();
            LogCursor cursor;
            await using (var stream = File.OpenRead(path))
                cursor = (await reader.ReadBatchAsync(stream, Other, new(Other))).ProposedCursor;
            await File.WriteAllTextAsync(replacement, "{\"n\":2}\n", new UTF8Encoding(false));
            Assert.Equal(new FileInfo(path).Length, new FileInfo(replacement).Length);
            File.Move(replacement, path, overwrite: true);
            await using var next = File.OpenRead(path);
            var batch = await reader.ReadBatchAsync(next, Session, cursor);
            Assert.Equal(Session, batch.ProposedCursor.Generation);
            Assert.Equal("{\"n\":2}", Encoding.UTF8.GetString(Assert.Single(batch.Records).Utf8.Span));
            Assert.Equal(LogProblemKind.SourceRotated, Assert.Single(batch.Problems).Kind);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("{}\n", 2, true)]
    [InlineData("{}\r\n", 3, true)]
    [InlineData("{}\r\n", 2, false)]
    public async Task Exact_record_limit_is_deterministic(string text, int limit, bool accepted)
    {
        using var source = Source(text);
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: limit, maxBatchBytes: 16, readBufferBytes: 1));
        var batch = await reader.ReadBatchAsync(source, Other, new(Other));
        Assert.Equal(accepted ? 1 : 0, batch.Records.Count);
        Assert.Equal(text.Length, batch.ProposedCursor.Offset);
        if (!accepted)
            Assert.Equal(LogProblemKind.RecordTooLarge, Assert.Single(batch.Problems).Kind);
    }

    private sealed class ReadHookStream : MemoryStream
    {
        private readonly Action<ReadHookStream> afterFirstRead;
        private bool invoked;

        public ReadHookStream(byte[] content, Action<ReadHookStream> afterFirstRead)
        {
            Write(content);
            Position = 0;
            this.afterFirstRead = afterFirstRead;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer, cancellationToken);
            if (!invoked)
            {
                invoked = true;
                afterFirstRead(this);
            }
            return count;
        }
    }

    private sealed class EarlyEndStream(byte[] content) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(0);
    }

    private sealed class TestCommitter : ILogBatchCommitter
    {
        public bool Fail { get; set; }
        public Task? Gate { get; init; }
        public LogCursor? Committed { get; private set; }

        public async ValueTask CommitAsync(LogReadBatch batch, CancellationToken cancellationToken)
        {
            if (Gate is not null)
                await Gate.WaitAsync(cancellationToken);
            if (Fail)
                throw new IOException("Synthetic commit failure.");
            cancellationToken.ThrowIfCancellationRequested();
            Committed = batch.ProposedCursor;
        }
    }
}
