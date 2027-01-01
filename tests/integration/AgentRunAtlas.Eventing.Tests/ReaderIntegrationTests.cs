using System.Text;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.LogReading;
using AgentRunAtlas.Security;
using AgentRunAtlas.Storage;

namespace AgentRunAtlas.Eventing.Tests;

public sealed class ReaderIntegrationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-reader-").FullName;
    private readonly SourceScope scope = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.CodexCli, new(Guid.NewGuid()));
    private readonly AtlasId session = new(Guid.NewGuid());
    private byte[] Record(long position)
    {
        var value = new AgentEvent(SchemaVersion.Current, new(new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, session), scope.Generation, position),
            EventKind.SessionStarted, new(null, DateTimeOffset.UnixEpoch, SourceTimeKind.Unknown), new(EvidenceKind.Observed));
        return EventJson.Serialize(EventNormalizer.ToContract(value));
    }
    private SqliteEventStore Store() => new(Path.Combine(root, "db.sqlite"));

    [Fact]
    public async Task RealReaderCommitsRejectedAndAcceptedRangesAndLeavesPartial()
    {
        var prefix = Encoding.UTF8.GetBytes("bad\n{}\n");
        var record = Record(prefix.Length);
        var bytes = prefix.Concat(record).Concat(new byte[] { 10, 123 }).ToArray();
        using var stream = new MemoryStream(bytes);
        var reader = new IncrementalJsonlReader();
        var store = Store();
        var committer = new NormalizedLogCommitter(store, scope);
        var cursor = await reader.ReadAndCommitAsync(stream, scope.Generation, new(scope.Generation), committer);
        Assert.Equal(bytes.Length - 1, cursor.Offset);
        Assert.Equal(cursor.Offset, Store().GetCursor(scope));
        Assert.Equal(1, store.GetSessionEventCount(scope, session));
        Assert.Equal(new[] { RangeKind.InvalidJson, RangeKind.RejectedMetadata, RangeKind.Event }, store.GetRanges(scope, 0, 10).Select(x => x.Kind));
        Assert.Equal(cursor, await reader.ReadAndCommitAsync(stream, scope.Generation, new(scope.Generation), committer));
        Assert.Equal(1, Store().GetSessionEventCount(scope, session));
    }

    [Fact]
    public async Task OversizedContinuationRecoversAcrossReopen()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 90) + "\n{}\n"));
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 16, maxBatchBytes: 32, maxRecords: 8, readBufferBytes: 8));
        var cursor = new LogCursor(scope.Generation);
        for (var i = 0; i < 5 && cursor.Offset < stream.Length; i++)
        {
            var store = Store();
            var durable = store.GetCheckpoint(scope);
            Assert.Equal(cursor.Offset, durable.Offset);
            Assert.Equal(cursor.DiscardingOversizedRecord, durable.DiscardingOversizedRecord);
            cursor = await reader.ReadAndCommitAsync(stream, scope.Generation, cursor, new NormalizedLogCommitter(store, scope));
        }
        Assert.Equal(stream.Length, cursor.Offset);
        Assert.False(cursor.DiscardingOversizedRecord);
        Assert.Equal(stream.Length, Store().GetRanges(scope, 0, 20).Sum(x => x.End - x.Start));
    }

    [Fact]
    public async Task UnauthorizedGenerationRejectedWithoutAdvance()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{}\n"));
        var reader = new IncrementalJsonlReader();
        var other = new AtlasId(Guid.NewGuid());
        var store = Store();
        await Assert.ThrowsAsync<SourceGenerationRequiredException>(async () => await reader.ReadAndCommitAsync(stream, other, new(other), new NormalizedLogCommitter(store, scope)));
        Assert.Equal(0, store.GetCursor(scope));
    }

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task StaleReplayCannotRegressReaderCursor()
    {
        var reader = new IncrementalJsonlReader();
        var store = Store();
        var committer = new NormalizedLogCommitter(store, scope);
        var first = Record(0).Concat(new byte[] { 10 }).ToArray();
        using var stream = new MemoryStream();
        await stream.WriteAsync(first);
        var cursor = await reader.ReadAndCommitAsync(stream, scope.Generation, new(scope.Generation), committer);
        Assert.Equal(first.Length, cursor.Offset);
        await stream.WriteAsync(Record(cursor.Offset));
        await stream.WriteAsync(new byte[] { 10 });
        var advanced = await reader.ReadAndCommitAsync(stream, scope.Generation, cursor, committer);
        using var stale = new MemoryStream(first);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reader.ReadAndCommitAsync(stale, scope.Generation, new(scope.Generation), committer));
        Assert.Equal(advanced.Offset, store.GetCursor(scope));
        Assert.Equal(2, store.GetSessionEventCount(scope, session));
    }

    [Fact]
    public async Task RotationKeepsOldAndNewGenerationsSeparate()
    {
        var reader = new IncrementalJsonlReader();
        var store = Store();
        using var old = new MemoryStream(Record(0).Concat(new byte[] { 10 }).ToArray());
        var cursor = await reader.ReadAndCommitAsync(old, scope.Generation, new(scope.Generation), new NormalizedLogCommitter(store, scope));
        var rotated = new SourceScope(scope.DeviceId, scope.ProjectId, scope.Provider, new(Guid.NewGuid()));
        using var next = new MemoryStream(Encoding.UTF8.GetBytes("{}\n"));
        var replacement = await reader.ReadAndCommitAsync(next, rotated.Generation, cursor, new NormalizedLogCommitter(store, rotated));
        Assert.Equal(rotated.Generation, replacement.Generation);
        Assert.Equal(3, replacement.Offset);
        Assert.Equal(cursor.Offset, store.GetCursor(scope));
        Assert.Equal(3, store.GetCursor(rotated));
        Assert.Equal(RangeKind.RejectedMetadata, Assert.Single(store.GetRanges(rotated, 0, 10)).Kind);
    }

    [Fact]
    public async Task CancellationNeverAdvancesDurableCheckpoint()
    {
        using var stream = new MemoryStream(Record(0).Concat(new byte[] { 10 }).ToArray());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var store = Store();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new IncrementalJsonlReader()
            .ReadAndCommitAsync(stream, scope.Generation, new(scope.Generation), new NormalizedLogCommitter(store, scope), cancellation.Token));
        Assert.Equal(0, store.GetCursor(scope));
        Assert.Empty(store.GetRanges(scope, 0, 10));
    }

    [Fact]
    public async Task NativeFileThroughReaderAndStoreNeverPersistsRawSecrets()
    {
        const string marker = "SYNTHETIC-PRIVATE-MARKER-ONLY-FOR-TEST";
        var canonical = OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + root : root;
        var sourceRoot = Path.Combine(canonical, "source");
        Directory.CreateDirectory(sourceRoot);
        var json = Encoding.UTF8.GetString(Record(0));
        var line = json[..^1] + ",\"rawPrompt\":\"" + marker + "\"}\n";
        File.WriteAllText(Path.Combine(sourceRoot, "normalized.jsonl"), line, new UTF8Encoding(false));
        using (var pinned = new PinnedSourceRoot(sourceRoot))
        using (var stream = pinned.OpenRead("normalized.jsonl"))
        {
            var store = Store();
            var reader = new IncrementalJsonlReader();
            var cursor = await reader.ReadAndCommitAsync(stream, scope.Generation, new(scope.Generation), new NormalizedLogCommitter(store, scope));
            Assert.Equal(Encoding.UTF8.GetByteCount(line), cursor.Offset);
            Assert.True(store.VerifyCoverage(scope));
            var entry = Assert.Single(store.ReadCommittedPage(scope, 0, 10).Records);
            Assert.NotNull(entry.Event);
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(EventJson.Serialize(EventNormalizer.ToContract(entry.Event!))));
        }
        foreach (var path in Directory.EnumerateFiles(root, "db.sqlite*"))
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        Assert.Equal(1, Store().GetSessionEventCount(scope, session));
    }
}
