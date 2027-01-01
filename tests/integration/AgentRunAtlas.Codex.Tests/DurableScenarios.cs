using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Providers.Codex;
using AgentRunAtlas.Runtime.LogReading;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Codex.Tests;

public sealed partial class ProviderScenarios
{
    private CodexJournal Journal(string db) => new(db, device, project, thread, directory, key);
    private static byte[] Lines(params byte[][] rows) => rows.SelectMany(r => r.Concat(new byte[] { 10 })).ToArray();
    private static async Task<LogReadBatch> Pump(Stream stream, CodexJournal journal, AtlasId generation, JsonlReaderOptions? options = null)
    {
        var batch = await new IncrementalJsonlReader(options).ReadBatchAsync(stream, generation, journal.ReadCursor(generation));
        await journal.CommitAsync(batch);
        return batch;
    }

    [Fact]
    public async Task Cross_day_restart_recovers_pending_call_and_deduplicates_copied_records()
    {
        var sessions = Path.Combine(directory, "sessions");
        var day1 = Path.Combine(sessions, "2026", "12", "11");
        var day2 = Path.Combine(sessions, "2026", "12", "12");
        Directory.CreateDirectory(day1);
        Directory.CreateDirectory(day2);
        var start = Row("response_item", new { type = "function_call", call_id = "shared-call", name = "exec_command", arguments = "PRIVATE_ARGUMENT_MARKER" });
        var firstFile = Path.Combine(day1, "rollout-one.jsonl");
        File.WriteAllBytes(firstFile, Lines(Meta(), Row("turn_context", new { cwd = directory, turn_id = "original-turn" }), start));
        var db = Path.Combine(directory, "journal.sqlite");
        using var catalog = new CodexSourceCatalog(sessions, directory, device, project, key);
        var first = Assert.Single(catalog.Discover(new(2026, 12, 11), new(2026, 12, 11)).Sources);
        using (var journal = catalog.CreateJournal(first.Generation, db))
        using (var input = catalog.OpenRead(first.Generation))
        { await Pump(input, journal, first.Generation); Assert.Equal(input.Length, journal.ReadCursor(first.Generation).Offset); }
        File.Delete(firstFile); // Recovery must use durable metadata, not reread the original source.
        var secondFile = Path.Combine(day2, "rollout-two.jsonl");
        File.WriteAllBytes(secondFile, Lines(Meta(),
            Row("response_item", new { type = "function_call_output", call_id = "shared-call", output = "PRIVATE_OUTPUT_MARKER" }),
            Row("event_msg", new { type = "exec_command_end", call_id = "shared-call", exit_code = 7, status = "failed" }),
            start, // Duplicate copied row must not resurrect a completed pending call.
            Row("event_msg", new { type = "task_complete", turn_id = "original-turn" })));
        var second = Assert.Single(catalog.Discover(new(2026, 12, 12), new(2026, 12, 12)).Sources);
        Assert.Equal(first.Session, second.Session);
        Assert.NotEqual(first.Generation, second.Generation);
        using (var journal = catalog.CreateJournal(second.Generation, db))
        using (var input = catalog.OpenRead(second.Generation))
        {
            var batch = await Pump(input, journal, second.Generation);
            var beforeReplay = journal.ReadEffects();
            await journal.CommitAsync(batch);
            Assert.Equal(beforeReplay.HighWatermark, journal.ReadEffects().HighWatermark);
            var effects = beforeReplay.Effects.Select(x => x.Effect).ToArray();
            Assert.Single(effects, x => x.Kind == CodexEffectKind.SessionStarted);
            var begun = Assert.Single(effects, x => x.Kind == CodexEffectKind.ToolStarted);
            var failed = Assert.Single(effects, x => x.Kind == CodexEffectKind.ToolFailed);
            Assert.Equal(begun.CallId, failed.CallId);
            Assert.Equal(begun.TurnId, failed.TurnId);
            Assert.Single(effects, x => x.Kind == CodexEffectKind.ToolOutcomeUnknown);
            Assert.Single(effects, x => x.Kind == CodexEffectKind.TurnCompleted);
            Assert.DoesNotContain(effects, x => x.Kind == CodexEffectKind.ToolCompleted);
            Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(effects));
            var page = journal.ReadEffects(limit: 2);
            Assert.Equal(2, page.Effects.Count);
            Assert.All(journal.ReadEffects(page.NextSequence).Effects, x => Assert.True(x.Sequence > page.NextSequence));
        }
        foreach (var file in Directory.EnumerateFiles(directory, "journal.sqlite*"))
        {
            var bytes = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain("PRIVATE_ARGUMENT_MARKER", bytes);
            Assert.DoesNotContain("PRIVATE_OUTPUT_MARKER", bytes);
            Assert.DoesNotContain("original-turn", bytes);
            Assert.DoesNotContain("shared-call", bytes);
        }
    }

    [Fact]
    public async Task Partial_unicode_append_unknown_schema_and_gap_recover_without_inventing_context()
    {
        var db = Path.Combine(directory, "partial.sqlite");
        var path = Path.Combine(directory, "input.jsonl");
        var initial = Lines(Meta(), Row("turn_context", new { cwd = directory, turn_id = "before-gap" }));
        var unknown = Encoding.UTF8.GetBytes("{\"type\":\"future_schema\",\"payload\":{\"text\":\"سري\"}}\n");
        var split = Array.IndexOf(unknown, (byte)0xd8) + 1;
        File.WriteAllBytes(path, [.. initial, .. unknown[..split]]);
        using (var journal = Journal(db))
        using (var file = File.OpenRead(path))
        {
            var batch = await Pump(file, journal, generation);
            Assert.True(batch.HasPartialRecord);
            Assert.Equal(initial.Length, journal.ReadCursor(generation).Offset);
        }
        using (var append = new FileStream(path, FileMode.Append, FileAccess.Write))
            append.Write([.. unknown[split..], .. Encoding.UTF8.GetBytes("{broken}\n"),
                .. Lines(Row("event_msg", new { type = "task_complete", turn_id = "before-gap" }),
                    Row("turn_context", new { cwd = directory, turn_id = "new-turn" }),
                    Row("event_msg", new { type = "task_started", turn_id = "new-turn" }))]);
        using (var journal = Journal(db))
        using (var file = File.OpenRead(path))
        {
            await Pump(file, journal, generation);
            Assert.Equal(file.Length, journal.ReadCursor(generation).Offset);
            var effects = journal.ReadEffects().Effects.Select(x => x.Effect).ToArray();
            Assert.Single(effects, x => x.Kind == CodexEffectKind.Unknown);
            Assert.Single(effects, x => x.Kind == CodexEffectKind.SourceGap);
            Assert.DoesNotContain(effects, x => x.Kind == CodexEffectKind.TurnCompleted);
            Assert.Single(effects, x => x.Kind == CodexEffectKind.TurnStarted);
        }
        File.WriteAllBytes(path, initial);
        using var reopened = Journal(db);
        using var shortened = File.OpenRead(path);
        var truncated = await new IncrementalJsonlReader().ReadBatchAsync(shortened, generation, reopened.ReadCursor(generation));
        Assert.True(truncated.RequiresNewGeneration);
        await Assert.ThrowsAsync<SourceGenerationRequiredException>(async () => await reopened.CommitAsync(truncated));
        using var parser = Adapter();
        parser.Read(Meta(), generation, 0);
        var invalidUnicode = Encoding.UTF8.GetBytes("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"turn_id\":\"\\uD800\"}}");
        Assert.Equal(CodexRowStatus.Rejected, parser.Read(invalidUnicode, generation, 100).Status);
    }

    [Fact]
    public async Task Actual_sqlite_failure_rolls_back_context_effects_and_cursor_then_concurrent_retry_commits_once()
    {
        var db = Path.Combine(directory, "failure.sqlite");
        using var stream = new MemoryStream(Lines(Meta(), Row("turn_context", new { cwd = directory, turn_id = "retry-turn" }),
            Row("response_item", new { type = "function_call", call_id = "retry-call", name = "exec_command" })));
        var batch = await new IncrementalJsonlReader().ReadBatchAsync(stream, generation, new(generation));
        using (var journal = Journal(db))
        {
            Sql(db, "CREATE TRIGGER reject_codex_cursor BEFORE INSERT ON codex_cursor BEGIN SELECT RAISE(ABORT,'synthetic storage failure'); END;");
            await Assert.ThrowsAsync<SqliteException>(async () => await journal.CommitAsync(batch));
            Assert.Equal(0, journal.ReadCursor(generation).Offset);
            Assert.Empty(journal.ReadEffects().Effects);
        }
        Sql(db, "DROP TRIGGER reject_codex_cursor;");
        using var first = Journal(db);
        using var second = Journal(db);
        using var start = new ManualResetEventSlim();
        var writers = new[] { first, second }.Select(j => Task.Run(async () => { start.Wait(); await j.CommitAsync(batch); })).ToArray();
        start.Set();
        await Task.WhenAll(writers);
        Assert.Equal(stream.Length, first.ReadCursor(generation).Offset);
        Assert.Equal(3, first.ReadEffects().Effects.Count);
        var original = first.ReadEffects().Effects.Single(x => x.Effect.Kind == CodexEffectKind.ToolStarted).Effect;
        using var append = new MemoryStream([.. stream.ToArray(), .. Lines(Row("event_msg", new { type = "exec_command_end", call_id = "retry-call", exit_code = 0 }))]);
        await Pump(append, second, generation);
        var completed = Assert.Single(second.ReadEffects().Effects, x => x.Effect.Kind == CodexEffectKind.ToolCompleted).Effect;
        Assert.Equal(original.TurnId, completed.TurnId);
        Assert.Equal(original.CallId, completed.CallId);
        using var wrongRoot = new CodexJournal(db, device, project, thread, Path.Combine(directory, "another-project"), key);
        Assert.Throws<InvalidDataException>(() => wrongRoot.ReadEffects());
        // A caller cannot replay modified content over the same byte range.
        var changedBytes = stream.ToArray();
        var token = Encoding.UTF8.GetBytes("retry-call");
        var index = changedBytes.AsSpan().IndexOf(token);
        changedBytes[index] = (byte)'X';
        using var changed = new MemoryStream(changedBytes);
        var conflict = await new IncrementalJsonlReader().ReadBatchAsync(changed, generation, new(generation));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await first.CommitAsync(conflict));
    }

    private static void Sql(string db, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
