using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Api;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Claude;
using AgentRunAtlas.Runtime.LogReading;
using AgentRunAtlas.Security;
using AgentRunAtlas.Storage;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace AgentRunAtlas.Eventing.Tests;

public sealed class PipelineAcceptanceTests(ITestOutputHelper output) : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("ara-pipeline-").FullName;
    private string Root => OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
    private string Source => Directory.CreateDirectory(Path.Combine(Root, "source")).FullName;
    private string Db => Path.Combine(Root, "events.sqlite");
    private readonly SourceScope scope = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.CodexCli, new(Guid.NewGuid()));
    private readonly AtlasId session = new(Guid.NewGuid());
    private byte[] Record(long position, SourceScope? other = null)
    {
        var s = other ?? scope;
        var e = new AgentEvent(SchemaVersion.Current, new(new SessionKey(s.DeviceId, s.ProjectId, s.Provider, session), s.Generation, position),
            EventKind.SessionStarted, new(null, DateTimeOffset.UnixEpoch, SourceTimeKind.Unknown), new(EvidenceKind.Reported));
        return EventJson.Serialize(EventNormalizer.ToContract(e));
    }
    private static void Append(FileStream stream, byte[] row)
    { stream.Write(row); stream.WriteByte(10); }
    private async Task<LogCursor> Drain(string file, SqliteEventStore store, LogCursor cursor, IncrementalJsonlReader reader)
    {
        using var pin = new PinnedSourceRoot(Source);
        using var stream = pin.OpenRead(file);
        var committer = new NormalizedLogCommitter(store, scope);
        for (int i = 0; i < 10000; i++)
        {
            var batch = await reader.ReadBatchAsync(stream, scope.Generation, cursor);
            Assert.False(batch.RequiresNewGeneration);
            Assert.InRange(batch.BytesScanned, 0, 65536);
            if (batch.ProposedCursor == cursor)
                return cursor;
            await committer.CommitAsync(batch, CancellationToken.None);
            cursor = batch.ProposedCursor;
            Assert.Equal(cursor.Offset, store.GetCursor(scope));
            if (cursor.Offset == stream.Length)
                return cursor;
        }
        throw new InvalidOperationException("Reader failed to converge.");
    }

    [Fact]
    public async Task PhysicalFileToLiveFeedRetainsEveryByteRangeUnderMixedLoadAndRestart()
    {
        var foreign = new SourceScope(scope.DeviceId, new(Guid.NewGuid()), scope.Provider, scope.Generation);
        var file = Path.Combine(Source, "fixture.jsonl");
        const string marker = "SYNTHETIC-PRIVATE-PIPELINE-FIXTURE";
        var expected = new List<SourceRange>();
        long completeLength;
        using (var f = File.Create(file))
        {
            for (int i = 0; i < 2048; i++)
            {
                long start = f.Position;
                RangeKind kind;
                if (i % 17 == 0)
                { Append(f, "invalid-json"u8.ToArray()); kind = RangeKind.InvalidJson; }
                else if (i % 19 == 0)
                { Append(f, Record(start, foreign)); kind = RangeKind.RejectedMetadata; }
                else if (i % 23 == 0)
                { Append(f, Record(0)); kind = RangeKind.RejectedMetadata; }
                else
                {
                    var json = Encoding.UTF8.GetString(Record(start));
                    Append(f, Encoding.UTF8.GetBytes(json[..^1] + "," + JsonSerializer.Serialize("unknownField") + ":" + JsonSerializer.Serialize(marker) + "}"));
                    kind = RangeKind.Event;
                }
                expected.Add(new(start, f.Position, kind));
            }
            // One oversized row spans multiple reader batches, followed by a valid row.
            long oversized = f.Position;
            Append(f, Encoding.UTF8.GetBytes(new string('x', 150000)));
            expected.Add(new(oversized, f.Position, RangeKind.OversizedRecord));
            long last = f.Position;
            Append(f, Record(last));
            expected.Add(new(last, f.Position, RangeKind.Event));
            completeLength = f.Position;
            f.Write(Record(completeLength)); // incomplete last row, no LF
        }
        var store = new SqliteEventStore(Db);
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 4096, maxBatchBytes: 65536, maxRecords: 128, readBufferBytes: 4096));
        var timer = Stopwatch.StartNew();
        var cursor = await Drain("fixture.jsonl", store, new(scope.Generation), reader);
        Assert.Equal(completeLength, cursor.Offset);
        Assert.False(cursor.DiscardingOversizedRecord);
        // Resume from the durable checkpoint, not from an in-memory cursor.
        store = new SqliteEventStore(Db);
        var durable = store.GetCheckpoint(scope);
        using (var f = new FileStream(file, FileMode.Append, FileAccess.Write))
            f.WriteByte(10);
        expected.Add(new(completeLength, new FileInfo(file).Length, RangeKind.Event));
        cursor = await Drain("fixture.jsonl", store, new(scope.Generation, durable.Offset, durable.DiscardingOversizedRecord), reader);
        Assert.Equal(new FileInfo(file).Length, cursor.Offset);
        Assert.True(store.VerifyCoverage(scope));
        Assert.True(store.VerifySessionCounts(scope));
        Assert.Equal(expected.Count(x => x.Kind == RangeKind.Event), store.GetSessionEventCount(scope, session));
        Assert.Equal(0, store.GetCursor(foreign));

        var (grant, token) = ReadAccessGrant.Issue(scope, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        await using var host = await LocalFeedHost.StartAsync(store, scope, grant);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var client = new HttpClient { BaseAddress = host.Address };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var first = await client.GetFromJsonAsync<FeedPage>("/snapshot?limit=1", timeout.Token);
        Assert.NotNull(first);
        Assert.Equal(cursor.Offset, first.HighWatermark);
        var actual = new List<SourceRange>(first.Records.Select(x => new SourceRange(x.Start, x.End, x.Kind)));
        long offset = first.NextOffset;
        await using var connection = new HubConnectionBuilder().WithUrl(new Uri(host.Address, "/live"), o =>
        {
            o.Transports = HttpTransportType.LongPolling;
            o.AccessTokenProvider = () => Task.FromResult<string?>(token);
        }).Build();
        await connection.StartAsync(timeout.Token);
        await using var stream = connection.StreamAsync<FeedPage>("Subscribe", offset, timeout.Token).GetAsyncEnumerator(timeout.Token);
        while (offset < cursor.Offset)
        {
            Assert.True(await stream.MoveNextAsync());
            Assert.InRange(stream.Current.Records.Count, 1, CommittedFeed.MaxPage);
            foreach (var r in stream.Current.Records)
            {
                Assert.Equal(offset, r.Start);
                Assert.True(r.End > r.Start);
                if (r.Kind == RangeKind.Event)
                    Assert.Equal(scope.ProjectId.ToString(), r.Event!.Identity.Scope.ProjectId);
                else
                    Assert.Null(r.Event);
                actual.Add(new(r.Start, r.End, r.Kind));
                offset = r.End;
            }
            Assert.Equal(offset, stream.Current.NextOffset);
            await connection.InvokeAsync("Acknowledge", offset, timeout.Token);
        }
        // Oversized rows can legitimately produce several contiguous discard receipts.
        int at = 0;
        foreach (var item in expected)
        {
            Assert.Equal(item.Start, actual[at].Start);
            long end = item.Start;
            do
            {
                Assert.Equal(end, actual[at].Start);
                Assert.Equal(item.Kind, actual[at].Kind);
                end = actual[at++].End;
            } while (end < item.End);
            Assert.Equal(item.End, end);
        }
        Assert.Equal(actual.Count, at);
        foreach (var path in Directory.EnumerateFiles(Root, "events.sqlite*"))
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        output.WriteLine($"PIPELINE_METRIC bytes={cursor.Offset} inputRows={expected.Count} committedRanges={actual.Count} elapsedMs={timer.ElapsedMilliseconds} peakProcessBytes={Process.GetCurrentProcess().PeakWorkingSet64}");
    }

    [Fact]
    public async Task ActualSqliteFullThroughReaderCannotAdvanceOrPublishAndRecovers()
    {
        using (var f = File.Create(Path.Combine(Source, "quota.jsonl")))
            for (int i = 0; i < 256; i++)
                Append(f, Record(f.Position));
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 4096, maxBatchBytes: 65536, maxRecords: 128, readBufferBytes: 4096));
        var limited = new SqliteEventStore(Db, maxPages: 16);
        using var pin = new PinnedSourceRoot(Source);
        using var stream = pin.OpenRead("quota.jsonl");
        var start = new LogCursor(scope.Generation);
        var failure = await Assert.ThrowsAsync<SqliteException>(async () => await reader.ReadAndCommitAsync(stream, scope.Generation, start, new NormalizedLogCommitter(limited, scope)));
        Assert.Equal(13, failure.SqliteErrorCode);
        Assert.Equal(0, limited.GetCursor(scope));
        Assert.Empty(new CommittedFeed(limited, scope).Read(0).Records);
        var recovered = new SqliteEventStore(Db);
        var cursor = await Drain("quota.jsonl", recovered, start, reader);
        Assert.Equal(stream.Length, cursor.Offset);
        Assert.Equal(256, recovered.GetSessionEventCount(scope, session));
        Assert.True(recovered.VerifyCoverage(scope));
    }

    [Fact]
    public async Task RealClaudeTranscriptReplaysMultipleEffectsAndRecoversFromReaderGap()
    {
        var provider = Guid.NewGuid();
        var source = new AtlasId(Guid.NewGuid());
        var authorized = new SessionKey(scope.DeviceId, scope.ProjectId, AgentProvider.ClaudeCode, session);
        var db = Path.Combine(Root, "claude.sqlite");
        var key = new byte[32];
        byte[] Row(string type, Guid id, object content, object? toolUseResult = null) => JsonSerializer.SerializeToUtf8Bytes(new
        { type, uuid = id, sessionId = provider, cwd = Source, message = new { content }, toolUseResult, timestamp = "2026-01-01T00:00:00Z" });
        var first = Row("assistant", Guid.NewGuid(), new[] { new { type = "tool_use", id = "fixture-call", name = "TaskUpdate", input = new { taskId = "fixture-task" } } });
        var finish = Row("user", Guid.NewGuid(), new[] { new { type = "tool_result", tool_use_id = "fixture-call", content = "SYNTHETIC-PRIVATE-OUTPUT" } },
            new { task = new { id = "fixture-task", status = "completed" } });
        var file = Path.Combine(Source, "claude.jsonl");
        using (var f = File.Create(file))
        { Append(f, first); Append(f, finish); Append(f, finish); Append(f, "not-json"u8.ToArray()); Append(f, first); }
        using var pin = new PinnedSourceRoot(Source);
        using var stream = pin.OpenRead("claude.jsonl");
        var reader = new IncrementalJsonlReader();
        var batch = await reader.ReadBatchAsync(stream, source, new(source));
        Assert.Equal(4, batch.Records.Count);
        Assert.Single(batch.Problems);
        using (var journal = new ClaudeJournal(db, authorized, source, provider, Source, key))
        {
            var pump = new ClaudeLogPump(reader, journal);
            var committed = await pump.ReadAndPersistAsync(stream, source);
            Assert.Equal(stream.Length, committed.Offset);
            Assert.Equal(new ClaudeCheckpoint(stream.Length, false), journal.ReadCheckpoint());
        }
        using (var journal = new ClaudeJournal(db, authorized, source, provider, Source, key))
        {
            var a = batch.Records[0];
            var b = batch.Records[1];
            var duplicate = batch.Records[2];
            var later = batch.Records[3];
            Assert.Equal(stream.Length, journal.Cursor);
            Assert.Equal(ClaudeEffectKind.ToolStarted, Assert.Single(journal.Append(a.StartOffset, a.EndOffset, a.Utf8).Result!.Effects).Kind);
            Assert.Equal(new[] { ClaudeEffectKind.ToolCompleted, ClaudeEffectKind.TaskReported }, journal.Append(b.StartOffset, b.EndOffset, b.Utf8).Result!.Effects.Select(x => x.Kind));
            var replay = journal.Append(duplicate.StartOffset, duplicate.EndOffset, duplicate.Utf8);
            Assert.Equal(RowStatus.Duplicate, replay.Result!.Status);
            Assert.Empty(replay.Result.Effects);
            var gap = Assert.Single(batch.Problems);
            var receipt = journal.AppendGap(gap.StartOffset, gap.EndOffset, ClaudeGapKind.InvalidJson);
            Assert.Equal(JournalStatus.Replayed, receipt.Status);
            Assert.Equal(ClaudeEffectKind.SourceGap, Assert.Single(receipt.Result!.Effects).Kind);
            Assert.Equal(RowStatus.Duplicate, journal.Append(later.StartOffset, later.EndOffset, later.Utf8).Result!.Status);
            Assert.Equal(stream.Length, (await new ClaudeLogPump(reader, journal).ReadAndPersistAsync(stream, source)).Offset);
            await Assert.ThrowsAsync<SourceGenerationRequiredException>(async () => await new ClaudeLogPump(reader, journal).ReadAndPersistAsync(stream, new(Guid.NewGuid())));
            Assert.Equal(stream.Length, journal.Cursor);
        }
        long finalOffset = stream.Length;
        stream.Dispose();
        pin.Dispose();
        File.Delete(file);
        Assert.False(File.Exists(file));
        using (var journal = new ClaudeJournal(db, authorized, source, provider, Source, key))
        {
            var receipts = new List<ClaudeReceipt>();
            long cursor = 0;
            while (cursor < finalOffset)
            {
                var page = journal.ReadCommitted(cursor, 2, finalOffset);
                Assert.Equal(finalOffset, page.HighWatermark);
                Assert.True(page.NextOffset > cursor);
                receipts.AddRange(page.Records);
                cursor = page.NextOffset;
            }
            Assert.Equal(5, receipts.Count);
            Assert.Equal(new[]{ClaudeEffectKind.ToolStarted,ClaudeEffectKind.ToolCompleted,
                ClaudeEffectKind.TaskReported,ClaudeEffectKind.SourceGap}, receipts.SelectMany(x => x.Result.Effects).Select(x => x.Kind));
            Assert.Equal(4, receipts.SelectMany(x => x.Result.Effects).Select(x => x.Id).Distinct().Count());
            Assert.Equal(finalOffset, cursor);
        }
        Assert.DoesNotContain("SYNTHETIC-PRIVATE-OUTPUT", Encoding.UTF8.GetString(File.ReadAllBytes(db)));
    }
    [Fact]
    public async Task ClaudeOversizedPhysicalRowResumesAcrossRestartAndPartialAppend()
    {
        var provider = Guid.NewGuid();
        var generation = new AtlasId(Guid.NewGuid());
        var authorized = new SessionKey(scope.DeviceId, scope.ProjectId, AgentProvider.ClaudeCode, session);
        var db = Path.Combine(Root, "discard.sqlite");
        var key = new byte[32];
        ClaudeJournal Open() => new(db, authorized, generation, provider, Source, key);
        byte[] Row(string type, string call, object content) => JsonSerializer.SerializeToUtf8Bytes(new
        { type, uuid = Guid.NewGuid(), sessionId = provider, cwd = Source, message = new { content }, timestamp = "2026-01-01T00:00:00Z" });
        var start = Row("assistant", "old", new[] { new { type = "tool_use", id = "old", name = "Read", input = new { } } });
        var finish = Row("user", "old", new[] { new { type = "tool_result", tool_use_id = "old", content = "fixture" } });
        var fresh = Row("assistant", "new", new[] { new { type = "tool_use", id = "new", name = "Read", input = new { } } });
        var file = Path.Combine(Source, "oversized.jsonl");
        using (var f = File.Create(file))
        { Append(f, start); f.Write(Encoding.UTF8.GetBytes(new string('x', 25000))); }
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 4096, maxBatchBytes: 8192, maxRecords: 16, readBufferBytes: 1024));
        using (var j = Open())
        using (var pin = new PinnedSourceRoot(Source))
        using (var stream = pin.OpenRead("oversized.jsonl"))
        {
            var cursor = await new ClaudeLogPump(reader, j).ReadAndPersistAsync(stream, generation);
            Assert.True(cursor.DiscardingOversizedRecord);
            Assert.Equal(8192, cursor.Offset);
            var gap = j.AppendGap(start.Length + 1, 8192, ClaudeGapKind.OversizedRecord, true);
            Assert.Equal(JournalStatus.Replayed, gap.Status);
            Assert.Equal(new[] { ClaudeEffectKind.ToolUnknown, ClaudeEffectKind.SourceGap }, gap.Result!.Effects.Select(x => x.Kind));
        }
        using (var f = new FileStream(file, FileMode.Append, FileAccess.Write))
        { f.WriteByte(10); Append(f, finish); Append(f, fresh); }
        // Reopen the journal and actual native file for every batch.
        long finalOffset = new FileInfo(file).Length;
        for (int i = 0; i < 10; i++)
        {
            using var j = Open();
            using var pin = new PinnedSourceRoot(Source);
            using var stream = pin.OpenRead("oversized.jsonl");
            var cursor = await new ClaudeLogPump(reader, j).ReadAndPersistAsync(stream, generation);
            if (cursor.Offset == finalOffset)
                break;
        }
        using (var j = Open())
        {
            Assert.Equal(new ClaudeCheckpoint(finalOffset, false), j.ReadCheckpoint());
            long freshStart = finalOffset - fresh.Length - 1, finishStart = freshStart - finish.Length - 1;
            var prior = j.Append(finishStart, freshStart, finish);
            Assert.Equal(JournalStatus.Replayed, prior.Status);
            Assert.DoesNotContain(prior.Result!.Effects, e => e.Kind == ClaudeEffectKind.ToolCompleted);
            var current = j.Append(freshStart, finalOffset, fresh);
            Assert.Equal(JournalStatus.Replayed, current.Status);
            Assert.Equal(ClaudeEffectKind.ToolStarted, Assert.Single(current.Result!.Effects).Kind);
        }
    }
    public void Dispose() => Directory.Delete(temp, true);
}
