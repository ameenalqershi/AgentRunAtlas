using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.Monitoring;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Security;

// Measures the complete local path with synthetic data: log files, durable journals, projection,
// SQLite and the HTTP API. Each workload also checks its result, so a fast wrong answer fails.
// Usage: dotnet run -c Release --project tests/performance/AgentRunAtlas.Benchmarks [-- --quick]
bool quick = args.Contains("--quick");
int tools = quick ? 2_000 : 25_000, sessions = quick ? 20 : 200, files = quick ? 2_000 : 20_000, samples = quick ? 20 : 60, requests = quick ? 200 : 2_000;
var root = ProjectRegistry.Canonicalize(Directory.CreateTempSubdirectory("atlas-bench-").FullName);
var process = Process.GetCurrentProcess();
Console.WriteLine($"""
    Date: {DateTimeOffset.UtcNow:yyyy-MM-dd}
    System: {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} logical processors, .NET {Environment.Version}
    Profile: {(quick ? "quick" : "full")}

    | Workload | Size | Result |
    |---|---|---|
    """);
try
{
    string Project(string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }
    var (large, many, tree) = (Project("large"), Project("many"), Project("tree"));
    var logs = Path.Combine(root, "claude");
    string Log(string project, Guid session)
    {
        var folder = Path.Combine(logs, SourceWatcher.ClaudeDirectoryName(project));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, session.ToString("D") + ".jsonl");
    }
    static string Row(string project, Guid session, string type, object content) => JsonSerializer.Serialize(new
    { type, sessionId = session, uuid = Guid.NewGuid(), cwd = project, timestamp = DateTimeOffset.UtcNow.ToString("O"), message = new { content } }) + "\n";
    var padding = new string('x', 800);
    var largeSession = Guid.NewGuid();
    using (var writer = new StreamWriter(Log(large, largeSession)))
    {
        writer.Write(Row(large, largeSession, "user", "start"));
        for (int i = 0; i < tools; i++)
        {
            writer.Write(Row(large, largeSession, "assistant", new[] { new { type = "tool_use", id = "t" + i, name = "Edit", input = new { file_path = Path.Combine(large, $"f{i % 50}.cs"), new_string = padding } } }));
            writer.Write(Row(large, largeSession, "user", new[] { new { type = "tool_result", tool_use_id = "t" + i, is_error = i % 10 == 0, content = padding } }));
        }
    }
    for (int i = 0; i < sessions; i++)
    {
        var session = Guid.NewGuid();
        File.WriteAllText(Log(many, session), Row(many, session, "user", "start") + Row(many, session, "assistant", new[] { new { type = "tool_use", id = "a", name = "Bash", input = new { } } }));
    }
    for (int i = 0; i < files; i++)
    {
        var folder = Path.Combine(tree, $"d{i / 200}");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"f{i}.txt"), "x");
    }

    var state = AtlasState.Open(Path.Combine(root, "state"));
    foreach (var project in new[] { large, many, tree })
        state.Registry.Add(project, [ProviderLog.Claude], DateTimeOffset.UtcNow);
    var ids = state.Registry.Read().ToDictionary(p => p.Name, p => p.Id.ToString("D"));
    var size = new FileInfo(Log(large, largeSession)).Length;
    var clock = Stopwatch.StartNew();
    await using var host = await AtlasHost.StartAsync(state, new() { ClaudeProjectsRoot = logs, CodexSessionsRoot = Path.Combine(root, "none") }, 0);
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = host.Descriptor.Address };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(OwnerProof.Scheme, state.OwnerProofFor(host.Descriptor));
    string Path_(string name, string view) => $"/api/v1/projects/{ids[name]}/{view}";
    async Task<T> UntilAsync<T>(string path, Func<T, bool> accept, int delay = 20)
    {
        var limit = Stopwatch.StartNew();
        while (true)
        {
            var value = (await client.GetFromJsonAsync<T>(path))!;
            if (accept(value))
                return value;
            if (limit.Elapsed > TimeSpan.FromMinutes(5))
                throw new TimeoutException(path);
            await Task.Delay(delay);
        }
    }

    Console.WriteLine($"| Host start to listening | 3 projects | {clock.ElapsedMilliseconds:N0} ms |");
    long expected = 1 + 2L * tools;
    var manyTime = UntilAsync<ProjectSnapshotDto>(Path_("many", "snapshot"), s => s.Sessions.Count == sessions && s.Sessions.All(x => x.RunningTools == 1)).ContinueWith(_ => clock.Elapsed);
    var treeTime = UntilAsync<FilePageDto>(Path_("tree", "files"), f => f is { Complete: true } && f.Entries.Sum(e => e.Files) == files).ContinueWith(_ => clock.Elapsed);
    var final = await UntilAsync<ProjectSnapshotDto>(Path_("large", "snapshot"), s => s.Sequence >= expected);
    var ingest = clock.Elapsed;
    if (final.Sequence != expected || final.Sessions[0].RunningTools != 0)
        throw new InvalidOperationException("The projection does not match the input.");
    Console.WriteLine($"| First read of one long session | {2 * tools + 1:N0} rows, {size / 1048576.0:F0} MiB | {ingest.TotalSeconds:F1} s, {expected / ingest.TotalSeconds:N0} events/s, {size / 1048576.0 / ingest.TotalSeconds:F0} MiB/s |");
    Console.WriteLine($"| First read of many sessions, at the same time | {sessions} sessions | {(await manyTime).TotalSeconds:F1} s |");
    Console.WriteLine($"| First file scan, at the same time | {files:N0} files | {(await treeTime).TotalSeconds:F1} s |");

    var live = new List<double>();
    for (int i = 0; i < samples; i++)
    {
        var before = (await client.GetFromJsonAsync<ProjectSnapshotDto>(Path_("large", "snapshot")))!.Sequence;
        await Task.Delay(Random.Shared.Next(0, 300));
        File.AppendAllText(Log(large, largeSession), Row(large, largeSession, "assistant", new[] { new { type = "tool_use", id = "live" + i, name = "Bash", input = new { } } }));
        var watch = Stopwatch.StartNew();
        await UntilAsync<ProjectSnapshotDto>(Path_("large", "snapshot"), s => s.Sequence > before, 5);
        live.Add(watch.Elapsed.TotalMilliseconds);
    }
    Console.WriteLine($"| Log write to visible state | {samples} writes | {Percentiles(live)} |");

    foreach (var (name, path) in new[] { ($"Snapshot, {sessions} sessions", Path_("many", "snapshot")), ("Activity page, 100 items", Path_("large", "activity?after=100&limit=100")), ("File page, 200 entries", Path_("tree", "files?prefix=d0")) })
    {
        var times = new System.Collections.Concurrent.ConcurrentBag<double>();
        var watch = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, requests), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (_, token) =>
        {
            var one = Stopwatch.StartNew();
            (await client.GetAsync(path, token)).EnsureSuccessStatusCode();
            times.Add(one.Elapsed.TotalMilliseconds);
        });
        Console.WriteLine($"| {name} | {requests:N0} requests, 8 at a time | {Percentiles([.. times])}, {requests / watch.Elapsed.TotalSeconds:N0}/s |");
    }

    await Task.Delay(1_000);
    process.Refresh();
    var cpu = process.TotalProcessorTime;
    await Task.Delay(TimeSpan.FromSeconds(quick ? 3 : 15));
    process.Refresh();
    Console.WriteLine($"| Idle processor use | 3 projects, {files:N0} files, {sessions + 1} sessions | {(process.TotalProcessorTime - cpu).TotalSeconds / (quick ? 3 : 15) * 100:F1}% of one core |");
    Console.WriteLine($"| Memory after all workloads | current working set / peak | {process.WorkingSet64 / 1048576} / {process.PeakWorkingSet64 / 1048576} MiB |");
    var stored = Directory.EnumerateFiles(state.Home, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
    Console.WriteLine($"| Private storage | all projects | {stored / 1048576.0:F0} MiB |");
}
finally { Directory.Delete(root, true); }
return 0;

static string Percentiles(List<double> values)
{
    values.Sort();
    double At(double p) => values[Math.Min(values.Count - 1, (int)(values.Count * p))];
    return $"p50 {At(0.5):F1} ms, p95 {At(0.95):F1} ms, max {values[^1]:F1} ms";
}
