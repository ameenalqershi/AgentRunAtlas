using AgentRunAtlas.Domain;
namespace AgentRunAtlas.Providers.Claude.Tests;

public sealed class CatalogBoundaryTests : IDisposable
{
    private readonly string root;
    private readonly AtlasId device = new(Guid.NewGuid()), project = new(Guid.NewGuid());
    private readonly byte[] key = new byte[32];
    public CatalogBoundaryTests()
    {
        var temp = Directory.CreateTempSubdirectory("ara-catalog-boundary-").FullName;
        root = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
        Directory.CreateDirectory(Path.Combine(root, "approved"));
    }
    private ClaudeSourceCatalog Catalog(params string[] dirs) => new(root, dirs, device, project, key);

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("ending.")]
    [InlineData("ending ")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("a\u0001b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    public void InvalidDirectoryNameFailsBeforeEnumeration(string name)
        => Assert.Throws<ArgumentException>(() => Catalog(name));

    [Fact]
    public void ConstructionRejectsUnboundedOrUnscopedCatalog()
    {
        Assert.Throws<ArgumentException>(() => Catalog());
        Assert.Throws<ArgumentException>(() => Catalog(new string('x', 256)));
        Assert.Throws<ArgumentException>(() => Catalog(Enumerable.Range(0, 129).Select(i => "p" + i).ToArray()));
        Assert.Throws<ArgumentException>(() => new ClaudeSourceCatalog("relative", ["approved"], device, project, key));
        Assert.Throws<ArgumentException>(() => new ClaudeSourceCatalog(root, ["approved"], device, project, new byte[31]));
        Assert.Throws<ArgumentException>(() => new ClaudeSourceCatalog(root, ["approved"], device, project, key, 0));
        Assert.Throws<ArgumentException>(() => new ClaudeSourceCatalog(root, ["approved"], device, project, key, 10001));
    }
    [Fact]
    public void MissingApprovedDirectoryClearsPreviouslyDiscoveredSources()
    {
        var dir = Path.Combine(root, "approved");
        var file = Path.Combine(dir, Guid.NewGuid().ToString("D") + ".jsonl");
        File.WriteAllText(file, "fixture");
        using var catalog = Catalog("approved");
        var source = Assert.Single(catalog.Discover().Sources);
        File.Delete(file);
        Directory.Delete(dir);
        var scan = catalog.Discover();
        Assert.False(scan.Complete);
        Assert.Empty(scan.Sources);
        Assert.Equal(1, scan.Rejected);
        Assert.Throws<UnauthorizedAccessException>(() => catalog.Open(source.Id));
        Assert.Throws<UnauthorizedAccessException>(() => catalog.CreateAdapter(source.Id, new(Guid.NewGuid()), root, key));
    }
    [Fact]
    public void NonCandidateNamesDoNotBecomeSources()
    {
        var dir = Path.Combine(root, "approved");
        File.WriteAllText(Path.Combine(dir, "not-a-uuid.jsonl"), "fixture");
        File.WriteAllText(Path.Combine(dir, Guid.Empty.ToString("D") + ".jsonl"), "fixture");
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "fixture");
        using var catalog = Catalog("approved");
        var result = catalog.Discover();
        Assert.True(result.Complete);
        Assert.Empty(result.Sources);
        Assert.Equal(3, result.EntriesExamined);
        catalog.Dispose();
        catalog.Dispose();
        Assert.Throws<ObjectDisposedException>(() => catalog.Discover());
        Assert.Throws<ObjectDisposedException>(() => catalog.Open(new(Guid.NewGuid())));
        Assert.Throws<ObjectDisposedException>(() => catalog.CreateAdapter(new(Guid.NewGuid()), new(Guid.NewGuid()), root, key));
    }
    public void Dispose() => Directory.Delete(root, true);
}
