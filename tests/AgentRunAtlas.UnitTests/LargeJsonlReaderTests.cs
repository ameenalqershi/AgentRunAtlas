using System.Text;
using AgentRunAtlas.Runtime.LogReading;
using Xunit.Abstractions;
using static AgentRunAtlas.UnitTests.DomainTests;

namespace AgentRunAtlas.UnitTests;

[CollectionDefinition("Bounded reader memory", DisableParallelization = true)]
public sealed class BoundedReaderMemoryCollection;

[Collection("Bounded reader memory")]
public sealed class LargeJsonlReaderTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Sparse_one_GiB_source_is_consumed_with_bounded_memory_and_no_silent_gap()
    {
        const long length = 1024L * 1024 * 1024;
        var directory = Directory.CreateTempSubdirectory("agentrunatlas-jsonl-");
        try
        {
            var path = Path.Combine(directory.FullName, "synthetic.jsonl");
            await using var source = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            source.SetLength(length);
            await source.WriteAsync(Encoding.UTF8.GetBytes("{}\n"));
            source.Position = length - 4;
            await source.WriteAsync(Encoding.UTF8.GetBytes("\n{}\n"));
            await source.FlushAsync();

            var baseline = GC.GetTotalMemory(forceFullCollection: true);
            var peakManaged = baseline;
            var reader = new IncrementalJsonlReader();
            var cursor = new LogCursor(Other);
            var recordCount = 0;
            var batchCount = 0;
            long rejectedBytes = 0;
            long gapEnd = 3;
            while (cursor.Offset < length)
            {
                var batch = await reader.ReadBatchAsync(source, Other, cursor);
                Assert.InRange(batch.BytesScanned, 1, 1024 * 1024);
                Assert.True(batch.ProposedCursor.Offset > cursor.Offset);
                Assert.False(batch.RequiresNewGeneration);
                foreach (var problem in batch.Problems)
                {
                    Assert.Equal(LogProblemKind.RecordTooLarge, problem.Kind);
                    Assert.Equal(gapEnd, problem.StartOffset);
                    rejectedBytes += problem.EndOffset - problem.StartOffset;
                    gapEnd = problem.EndOffset;
                }
                recordCount += batch.Records.Count;
                cursor = batch.ProposedCursor;
                peakManaged = Math.Max(peakManaged, GC.GetTotalMemory(forceFullCollection: false));
                Assert.True(++batchCount <= 1025);
            }
            Assert.Equal(2, recordCount);
            Assert.Equal(length - 6, rejectedBytes);
            Assert.Equal(length, cursor.Offset);
            Assert.False(cursor.DiscardingOversizedRecord);
            Assert.True(peakManaged - baseline < 64L * 1024 * 1024, "Managed memory growth exceeded the 64 MiB test bound.");
            output.WriteLine($"Synthetic sparse file: {length} bytes; batches: {batchCount}; records: {recordCount}; explicit gap bytes: {rejectedBytes}; peak managed growth: {peakManaged - baseline} bytes.");
        }
        finally { directory.Delete(recursive: true); }
    }
}
