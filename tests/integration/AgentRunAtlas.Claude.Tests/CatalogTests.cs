using System.Text.Json;
using AgentRunAtlas.Domain;
namespace AgentRunAtlas.Providers.Claude.Tests;

public sealed class CatalogTests : IDisposable
{
    private readonly string root;
    private readonly AtlasId device = new(Guid.NewGuid()), project = new(Guid.NewGuid());
    private readonly byte[] key = new byte[32];
    public CatalogTests()
    {
        var temp = Directory.CreateTempSubdirectory("ara-catalog-").FullName;
        root = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
        Directory.CreateDirectory(Path.Combine(root, "approved"));
        Directory.CreateDirectory(Path.Combine(root, "other"));
    }
    private string Add(string dir, Guid session)
    {
        var file = Path.Combine(root, dir, session.ToString("D") + ".jsonl");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            type = "user",
            uuid = Guid.NewGuid(),
            sessionId = session,
            cwd = root,
            message = new { content = "SYNTHETIC-PRIVATE-TRANSCRIPT" }
        }));
        return file;
    }
    private ClaudeSourceCatalog Catalog(int budget = 100) => new(root, ["approved"], device, project, key, budget);

    [Fact]
    public void A_directory_belongs_to_a_project_only_when_a_session_states_a_working_directory_inside_it()
    {
        var work = Path.Combine(root, "app");
        void Session(string cwd, string before = "") => File.WriteAllText(Path.Combine(root, "other", Guid.NewGuid().ToString("D") + ".jsonl"),
            before + JsonSerializer.Serialize(new { type = "user", message = new { cwd = work }, cwd }) + "\n");
        bool Inside() => ClaudeSourceCatalog.StartedInside(root, "other", work);
        Assert.False(Inside());
        Session(Path.Combine(root, "app-two"));
        Session(Path.Combine(work, "..", "app-two"));
        Assert.False(Inside());
        // The incomplete first row states nothing, so the next one decides.
        Session(Path.Combine(work, "two"), "{\"type\":\n{\"type\":\"summary\"}\n");
        Assert.True(Inside());
        Assert.False(ClaudeSourceCatalog.StartedInside(root, "../other", work));
        Assert.ThrowsAny<IOException>(() => ClaudeSourceCatalog.StartedInside(root, "missing", work));
    }

    [Fact]
    public void OnlyExplicitProjectIsDiscoveredAndOpenedWithStableScope()
    {
        var provider = Guid.NewGuid();
        Add("approved", provider);
        Add("other", Guid.NewGuid());
        using var catalog = Catalog();
        var scan = catalog.Discover();
        Assert.True(scan.Complete);
        var item = Assert.Single(scan.Sources);
        Assert.Equal(project, item.Session.ProjectId);
        Assert.Equal(item, Assert.Single(catalog.Discover().Sources));
        Assert.DoesNotContain(provider.ToString(), JsonSerializer.Serialize(scan));
        Assert.DoesNotContain(root, JsonSerializer.Serialize(scan));
        using var stream = catalog.Open(item.Id);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        using var adapter = catalog.CreateAdapter(item.Id, new(Guid.NewGuid()), root, key);
        Assert.Equal(ClaudeEffectKind.TurnStarted, Assert.Single(adapter.Read(memory.ToArray()).Effects).Kind);
        Assert.Throws<UnauthorizedAccessException>(() => catalog.Open(new(Guid.NewGuid())));
        using var foreign = new ClaudeSourceCatalog(root, ["approved"], device, new(Guid.NewGuid()), key);
        Assert.NotEqual(item.Id, Assert.Single(foreign.Discover().Sources).Id);
    }

    [Fact]
    public void ReplacementAndHardlinksFailClosed()
    {
        var path = Add("approved", Guid.NewGuid());
        using var catalog = Catalog();
        var old = Assert.Single(catalog.Discover().Sources);
        var replacement = Path.Combine(root, "replacement");
        File.WriteAllText(replacement, "replacement");
        File.Move(replacement, path, true);
        Assert.Throws<UnauthorizedAccessException>(() => catalog.Open(old.Id));
        Assert.NotEqual(old.Id, Assert.Single(catalog.Discover().Sources).Id);
        var other = Add("other", Guid.NewGuid());
        var alias = Path.Combine(root, "approved", Guid.NewGuid() + ".jsonl");
        var start = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /H \"{alias}\" \"{other}\"")
            : new System.Diagnostics.ProcessStartInfo("ln") { ArgumentList = { other, alias } };
        start.UseShellExecute = false;
        using var child = System.Diagnostics.Process.Start(start)!;
        Assert.True(child.WaitForExit(10000));
        Assert.Equal(0, child.ExitCode);
        var scanned = catalog.Discover();
        Assert.False(scanned.Complete);
        Assert.Equal(1, scanned.Rejected);
        Assert.Single(scanned.Sources);
    }

    [Fact]
    public void BudgetAndInvalidAllowlistAreExplicit()
    {
        Add("approved", Guid.NewGuid());
        Add("approved", Guid.NewGuid());
        using var catalog = Catalog(1);
        var scan = catalog.Discover();
        Assert.False(scan.Complete);
        Assert.Equal(1, scan.EntriesExamined);
        Assert.Single(scan.Sources);
        Assert.Throws<ArgumentException>(() => new ClaudeSourceCatalog(root, ["../other"], device, project, key));
        Assert.Throws<ArgumentException>(() => new ClaudeSourceCatalog(root, ["approved", "APPROVED"], device, project, key));
    }

    [Fact]
    public void DirectoryAliasIsNotEnumerated()
    {
        Directory.Delete(Path.Combine(root, "approved"));
        var link = Path.Combine(root, "approved");
        var target = Path.Combine(root, "other");
        Add("other", Guid.NewGuid());
        if (OperatingSystem.IsWindows())
        {
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false })!;
            Assert.True(child.WaitForExit(10000));
            Assert.Equal(0, child.ExitCode);
        }
        else
            Directory.CreateSymbolicLink(link, target);
        try
        {
            using var catalog = Catalog();
            var scan = catalog.Discover();
            Assert.False(scan.Complete);
            Assert.Empty(scan.Sources);
            Assert.Equal(0, scan.EntriesExamined);
        }
        finally { Directory.Delete(link); }
    }
    public void Dispose() => Directory.Delete(root, true);
}
