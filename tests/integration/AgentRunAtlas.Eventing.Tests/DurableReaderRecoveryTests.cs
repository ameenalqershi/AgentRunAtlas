using System.Diagnostics;
using System.Text;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.LogReading;
using AgentRunAtlas.Security;
using AgentRunAtlas.Storage;
using Microsoft.Data.Sqlite;
using static AgentRunAtlas.Eventing.Tests.RecoveryFixture;

namespace AgentRunAtlas.Eventing.Tests;

public sealed class DurableReaderRecoveryTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ara-durable-reader-");
    private string Database => Path.Combine(directory.FullName, "events.sqlite");
    private string Source => Path.Combine(directory.FullName, "source.jsonl");

    [Theory]
    [InlineData("before", false)]
    [InlineData("after", true)]
    public async Task Process_termination_before_or_after_reader_commit_recovers_without_loss_or_duplicates(string phase, bool persisted)
    {
        var record = Record(0);
        await using (var stream = File.Create(Source))
            await AppendAsync(stream, record);
        await TerminateReaderAsync(phase);

        var reopened = new SqliteEventStore(Database);
        Assert.Equal(persisted ? record.Length + 1 : 0, reopened.GetCursor(Scope));
        Assert.Equal(persisted ? 1 : 0, reopened.GetSessionEventCount(Scope, Session));
        var reader = new IncrementalJsonlReader();
        // Replay from the old cursor models a lost commit acknowledgement in the "after" case.
        await using (var source = File.OpenRead(Source))
        {
            var cursor = await reader.ReadAndCommitAsync(source, Scope.Generation, new(Scope.Generation),
                new NormalizedLogCommitter(reopened, Scope));
            Assert.Equal(record.Length + 1, cursor.Offset);
        }
        Assert.Equal(1, reopened.GetSessionEventCount(Scope, Session));
        Assert.Single(reopened.GetRanges(Scope, 0, 10));

        await using (var append = new FileStream(Source, FileMode.Open, FileAccess.ReadWrite))
            await AppendAsync(append, Record(append.Length, EventKind.SessionIdle));
        var afterRestart = new SqliteEventStore(Database);
        var checkpoint = afterRestart.GetCheckpoint(Scope);
        await using (var source = File.OpenRead(Source))
        {
            var cursor = await reader.ReadAndCommitAsync(source, Scope.Generation,
                new(Scope.Generation, checkpoint.Offset, checkpoint.DiscardingOversizedRecord),
                new NormalizedLogCommitter(afterRestart, Scope));
            Assert.Equal(source.Length, cursor.Offset);
        }
        Assert.Equal(2, afterRestart.GetSessionEventCount(Scope, Session));
        Assert.True(afterRestart.VerifyCoverage(Scope));
        Assert.Equal(2, afterRestart.ReadCommittedPage(Scope, 0, 10).Records.Count);
    }

    [Fact]
    public async Task Real_sqlite_full_rolls_back_reader_batch_and_retry_persists_every_record_once()
    {
        var limited = new SqliteEventStore(Database, maxPages: 32);
        var reader = new IncrementalJsonlReader(new(maxRecordBytes: 2048, maxBatchBytes: 2 * 1024 * 1024,
            maxRecords: 1024, readBufferBytes: 4096));
        await using (var create = File.Create(Source))
            await AppendAsync(create, Record(0));
        LogCursor initial;
        await using (var first = File.OpenRead(Source))
            initial = await reader.ReadAndCommitAsync(first, Scope.Generation, new(Scope.Generation), new NormalizedLogCommitter(limited, Scope));
        await using (var append = new FileStream(Source, FileMode.Open, FileAccess.ReadWrite))
            for (var i = 0; i < 1024; i++)
                await AppendAsync(append, Record(append.Length, EventKind.SessionIdle));

        await using (var source = File.OpenRead(Source))
        {
            var failure = await Assert.ThrowsAsync<SqliteException>(async () =>
                await reader.ReadAndCommitAsync(source, Scope.Generation, initial, new NormalizedLogCommitter(limited, Scope)));
            Assert.Equal(13, failure.SqliteErrorCode); // Actual SQLITE_FULL from max_page_count.
        }
        var recovered = new SqliteEventStore(Database);
        Assert.Equal(initial.Offset, recovered.GetCheckpoint(Scope).Offset);
        Assert.Equal(1, recovered.GetSessionEventCount(Scope, Session));
        Assert.Single(recovered.GetRanges(Scope, 0, 4096));
        await using (var source = File.OpenRead(Source))
        {
            var cursor = await reader.ReadAndCommitAsync(source, Scope.Generation, initial, new NormalizedLogCommitter(recovered, Scope));
            Assert.Equal(source.Length, cursor.Offset);
            Assert.Equal(cursor.Offset, new SqliteEventStore(Database).GetCursor(Scope));
        }
        Assert.Equal(1025, recovered.GetSessionEventCount(Scope, Session));
        Assert.Equal(1025, recovered.GetRanges(Scope, 0, 4096).Count);
        Assert.True(recovered.VerifyCoverage(Scope));
    }

    [Fact]
    public async Task Native_same_size_replacement_keeps_both_generations_and_their_checkpoints()
    {
        var root = directory.FullName;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal))
            root = "/private" + root;
        var sourceDirectory = Path.Combine(root, "authorized");
        Directory.CreateDirectory(sourceDirectory);
        var path = Path.Combine(sourceDirectory, "source.jsonl");
        await using (var create = File.Create(path))
            await AppendAsync(create, Record(0));
        using var pinned = new PinnedSourceRoot(sourceDirectory);
        var first = pinned.OpenReadWithIdentity("source.jsonl");
        var reader = new IncrementalJsonlReader();
        var store = new SqliteEventStore(Database);
        LogCursor previous;
        long length;
        await using (first.Stream)
        {
            length = first.Stream.Length;
            previous = await reader.ReadAndCommitAsync(first.Stream, Scope.Generation, new(Scope.Generation),
                new NormalizedLogCommitter(store, Scope));
        }

        var replacementScope = new SourceScope(Scope.DeviceId, Scope.ProjectId, Scope.Provider, ReplacementGeneration);
        var replacement = Path.Combine(sourceDirectory, "replacement.jsonl");
        await using (var create = File.Create(replacement))
            await AppendAsync(create, Record(0, scope: replacementScope));
        Assert.Equal(length, new FileInfo(replacement).Length);
        File.Move(replacement, path, overwrite: true);
        var next = pinned.OpenReadWithIdentity("source.jsonl");
        Assert.NotEqual(first.Identity, next.Identity);
        await using (next.Stream)
        {
            var cursor = await reader.ReadAndCommitAsync(next.Stream, ReplacementGeneration, previous,
                new NormalizedLogCommitter(store, replacementScope));
            Assert.Equal(ReplacementGeneration, cursor.Generation);
            Assert.Equal(length, cursor.Offset);
        }
        var reopened = new SqliteEventStore(Database);
        Assert.Equal(length, reopened.GetCursor(Scope));
        Assert.Equal(length, reopened.GetCursor(replacementScope));
        Assert.Equal(1, reopened.GetSessionEventCount(Scope, Session));
        Assert.Equal(1, reopened.GetSessionEventCount(replacementScope, Session));
        Assert.True(reopened.VerifyCoverage(Scope));
        Assert.True(reopened.VerifyCoverage(replacementScope));
    }

    [Fact]
    public async Task Partial_multibyte_append_survives_database_reopen_and_never_persists_raw_extension()
    {
        await using (var create = File.Create(Source))
            await AppendAsync(create, Record(0));
        var firstLength = new FileInfo(Source).Length;
        var second = Encoding.UTF8.GetString(Record(firstLength, EventKind.SessionIdle));
        const string marker = "SYNTHETIC-é-PRIVATE-EXTENSION";
        var bytes = Encoding.UTF8.GetBytes(second[..^1] + ",\"rawPrompt\":\"" + marker + "\"}\n");
        var split = Array.IndexOf(bytes, (byte)0xc3) + 1;
        await using (var append = new FileStream(Source, FileMode.Append, FileAccess.Write))
            await append.WriteAsync(bytes.AsMemory(0, split));
        var reader = new IncrementalJsonlReader(new(readBufferBytes: 3));
        var store = new SqliteEventStore(Database);
        await using (var source = File.OpenRead(Source))
        {
            var cursor = await reader.ReadAndCommitAsync(source, Scope.Generation, new(Scope.Generation), new NormalizedLogCommitter(store, Scope));
            Assert.Equal(firstLength, cursor.Offset);
        }
        Assert.Equal(1, new SqliteEventStore(Database).GetSessionEventCount(Scope, Session));
        await using (var append = new FileStream(Source, FileMode.Append, FileAccess.Write))
            await append.WriteAsync(bytes.AsMemory(split));
        var reopened = new SqliteEventStore(Database);
        await using (var source = File.OpenRead(Source))
        {
            var checkpoint = reopened.GetCheckpoint(Scope);
            var cursor = await reader.ReadAndCommitAsync(source, Scope.Generation, new(Scope.Generation, checkpoint.Offset),
                new NormalizedLogCommitter(reopened, Scope));
            Assert.Equal(source.Length, cursor.Offset);
        }
        Assert.Equal(2, reopened.GetSessionEventCount(Scope, Session));
        Assert.True(reopened.VerifyCoverage(Scope));
        foreach (var file in Directory.EnumerateFiles(directory.FullName, "events.sqlite*"))
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)));
    }

    [Fact]
    public async Task Process_death_during_oversized_record_preserves_discard_state_until_newline()
    {
        const int firstBatchBytes = 1024 * 1024;
        await using (var source = File.Create(Source))
        {
            await source.WriteAsync(Encoding.UTF8.GetBytes(new string('x', firstBatchBytes + 100) + "\n"));
            await AppendAsync(source, Record(source.Length));
        }
        await TerminateReaderAsync("after");
        var reopened = new SqliteEventStore(Database);
        var checkpoint = reopened.GetCheckpoint(Scope);
        Assert.Equal(firstBatchBytes, checkpoint.Offset);
        Assert.True(checkpoint.DiscardingOversizedRecord);
        Assert.Equal(0, reopened.GetSessionEventCount(Scope, Session));
        await using (var source = File.OpenRead(Source))
        {
            var cursor = await new IncrementalJsonlReader().ReadAndCommitAsync(source, Scope.Generation,
                new(Scope.Generation, checkpoint.Offset, checkpoint.DiscardingOversizedRecord),
                new NormalizedLogCommitter(reopened, Scope));
            Assert.Equal(source.Length, cursor.Offset);
            Assert.False(cursor.DiscardingOversizedRecord);
        }
        Assert.Equal(1, reopened.GetSessionEventCount(Scope, Session));
        Assert.Equal(new[] { RangeKind.OversizedRecord, RangeKind.OversizedRecord, RangeKind.Event },
            reopened.GetRanges(Scope, 0, 10).Select(range => range.Kind));
        Assert.True(reopened.VerifyCoverage(Scope));
    }

    [Fact]
    public async Task Concurrent_replay_of_the_same_reader_batch_commits_once()
    {
        await using (var source = File.Create(Source))
        {
            await AppendAsync(source, Record(0));
            await AppendAsync(source, Record(source.Length, EventKind.SessionIdle));
        }
        var store = new SqliteEventStore(Database);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;
        async Task ReadThenCommitAsync()
        {
            await using var source = File.OpenRead(Source);
            var batch = await new IncrementalJsonlReader().ReadBatchAsync(source, Scope.Generation, new(Scope.Generation));
            if (Interlocked.Increment(ref ready) == 2)
                gate.SetResult();
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await new NormalizedLogCommitter(store, Scope).CommitAsync(batch, CancellationToken.None);
        }
        await Task.WhenAll(Task.Run(ReadThenCommitAsync), Task.Run(ReadThenCommitAsync));
        var reopened = new SqliteEventStore(Database);
        Assert.Equal(new FileInfo(Source).Length, reopened.GetCursor(Scope));
        Assert.Equal(2, reopened.GetSessionEventCount(Scope, Session));
        Assert.Equal(2, reopened.GetRanges(Scope, 0, 10).Count);
        Assert.True(reopened.VerifyCoverage(Scope));
    }

    private async Task TerminateReaderAsync(string phase)
    {
        var marker = Path.Combine(directory.FullName, "termination-stage.txt");
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(ReaderCrashHarness).Assembly.Location, "reader-crash", Database, Source, phase, marker })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(File.Exists(marker), $"Crash fixture failed to reach its stage: {await error} {await output}");
        Assert.Equal(phase, await File.ReadAllTextAsync(marker));
        Assert.NotEqual(0, process.ExitCode);
        Assert.NotEqual(3, process.ExitCode);
    }

    public void Dispose() => directory.Delete(recursive: true);
}
