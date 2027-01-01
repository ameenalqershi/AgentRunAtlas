using AgentRunAtlas.Git;
using AgentRunAtlas.Graph;
using AgentRunAtlas.Intelligence.Changes;
using Xunit;

namespace AgentRunAtlas.Intelligence.Tests;

public sealed class ChangeTests : IDisposable
{
    private readonly Repository repository = new();
    private static readonly ComponentMapper Components = new([new("api", "API", ["src/api/**"]), new("core", "Core", ["src/core/**"])]);
    public void Dispose() => repository.Dispose();
    private Task<ChangeAnalysisResult> AnalyzeAsync(string from, string to) => new ChangeAnalyzer(repository.Git).AnalyzeAsync(repository.Root, from, to, Components);
    private static IEnumerable<(SymbolChangeKind, string)> Symbols(ChangeAnalysisResult result) => result.Files.SelectMany(f => f.Symbols).Select(s => (s.Kind, s.Symbol)).Order();

    [Fact]
    public async Task ReportsAddedRemovedAndModifiedSymbolsWithLinesThatCanBeCheckedAgain()
    {
        repository.Write("src/core/Store.cs", "namespace Core;\n\npublic class Store\n{\n    public int Count() => 1;\n    public void Remove() { }\n}\n");
        var from = repository.Commit();
        repository.Write("src/core/Store.cs", "namespace Core;\n\n// A comment and new spacing are not a change.\npublic   class Store\n{\n    public int Count() => 2;\n    public void Clear()\n    {\n    }\n}\n");
        var to = repository.Commit();
        var result = await AnalyzeAsync(from, to);
        Assert.Equal([(SymbolChangeKind.Added, "Core.Store.Clear()"), (SymbolChangeKind.Removed, "Core.Store.Remove()"), (SymbolChangeKind.Modified, "Core.Store.Count()")], Symbols(result));
        var file = Assert.Single(result.Files);
        Assert.Equal(("core", "symbols"), (file.ComponentId, file.Analysis));
        var added = file.Symbols.Single(s => s.Kind == SymbolChangeKind.Added);
        Assert.Equal((to, "src/core/Store.cs", 7, 9), (added.After!.Commit, added.After.Path, added.After.StartLine, added.After.EndLine));
        Assert.Contains("Clear", repository.Run("cat-file", "-p", added.After.Blob).Split('\n')[added.After.StartLine - 1]);
        Assert.Null(added.Before);
    }

    [Fact]
    public async Task OverloadsGenericsAndExplicitMembersStaySeparate()
    {
        repository.Write("a.cs", "class A<T> { void M(int x) { } void M(string x) { } void M<U>(U x) { } void M(ref int x) { } int I.P => 1; int P => 1; }");
        var from = repository.Commit();
        repository.Write("a.cs", "class A<T> { void M(int x) { } void M(string x) { return; } void M<U>(U x) { } void M(ref int x) { } int I.P => 2; int P => 1; }");
        Assert.Equal([(SymbolChangeKind.Modified, "A<T>.I.P"), (SymbolChangeKind.Modified, "A<T>.M(string)")], Symbols(await AnalyzeAsync(from, repository.Commit())));
    }

    [Fact]
    public async Task PartialTypesKeepEachPartAndAMovedMemberIsOneChange()
    {
        repository.Write("one.cs", "partial class P { void Stay() { } void Travel() { } }");
        repository.Write("two.cs", "partial class P { void Other() { } }");
        var from = repository.Commit();
        repository.Write("one.cs", "partial class P { void Stay() { } }");
        repository.Write("two.cs", "partial class P { void Other() { } void Travel() { } }");
        var change = Assert.Single((await AnalyzeAsync(from, repository.Commit())).Files.SelectMany(f => f.Symbols));
        Assert.Equal((SymbolChangeKind.Moved, "P.Travel()", "one.cs", "two.cs"), (change.Kind, change.Symbol, change.Before!.Path, change.After!.Path));
        Assert.True(CSharpSymbols.Read("partial class P { }").Single().Part);
    }

    [Fact]
    public async Task RenameDeleteUnknownLanguageAndBrokenCodeAreStated()
    {
        var body = string.Concat(Enumerable.Range(0, 20).Select(i => $"    void M{i}() {{ }}\n"));
        repository.Write("old.cs", "class Renamed\n{\n" + body + "}\n");
        repository.Write("gone.cs", "class Gone { }");
        repository.Write("tool.py", "print('fixture')\n");
        var from = repository.Commit();
        repository.Delete("old.cs");
        repository.Delete("gone.cs");
        repository.Write("new.cs", "class Renamed\n{\n" + body + "    void Extra() { }\n}\n");
        repository.Write("tool.py", "print('changed')\n");
        repository.Write("broken.cs", "class Broken { void Half( ");
        File.WriteAllBytes(Path.Combine(repository.Root, "binary.cs"), [0, 1, 2, 255]);
        var files = (await AnalyzeAsync(from, repository.Commit())).Files.ToDictionary(f => f.Path);
        Assert.Equal((GitChangeKind.Renamed, "old.cs"), (files["new.cs"].Kind, files["new.cs"].OldPath));
        Assert.Equal("Renamed.Extra()", Assert.Single(files["new.cs"].Symbols).Symbol);
        Assert.Equal((GitChangeKind.Deleted, SymbolChangeKind.Removed), (files["gone.cs"].Kind, Assert.Single(files["gone.cs"].Symbols).Kind));
        Assert.Equal("notSupported", files["tool.py"].Analysis);
        Assert.Contains(files["broken.cs"].Symbols, s => s.Symbol == "Broken");
        Assert.Equal("unreadable", files["binary.cs"].Analysis);
    }

    [Fact]
    public async Task ImpactNamesFilesThatMentionAChangedSymbolAndMarksCommonNames()
    {
        repository.Write("src/core/Ledger.cs", "namespace Core; class Ledger { public void Append() { } public void Close() { } }");
        repository.Write("src/api/Writer.cs", "class Writer { void Go(Core.Ledger l) => l.Append(); }");
        repository.Write("src/api/Comment.cs", "class Comment { /* Append */ string s = \"Append\"; }");
        repository.Write("src/api/Other.cs", "class Other { void Close() { } void Run() => Close(); }");
        var from = repository.Commit();
        repository.Write("src/core/Ledger.cs", "namespace Core; class Ledger { public void Append() { return; } public void Close() { return; } }");
        var result = await AnalyzeAsync(from, repository.Commit());
        Assert.Equal(["src/api/Writer.cs", "src/api/Other.cs"], result.Impact.Select(i => i.Path));
        Assert.Equal([false, true], result.Impact.Select(i => i.AmbiguousNames));
        Assert.Equal("api", result.Impact[0].ComponentId);
        Assert.True(result.ImpactComplete);
    }

    [Fact]
    public async Task ComparisonRunsNoRepositoryCodeAndAcceptsOnlyCompleteIdentifiers()
    {
        var marker = Path.Combine(repository.Root, "..", "ran");
        repository.Write(".gitattributes", "*.cs diff=evil filter=evil\n");
        repository.Write("a.cs", "class A { }");
        var from = repository.Commit();
        repository.Write("a.cs", "class A { int x; }");
        var to = repository.Commit();
        foreach (var setting in new[] { "diff.evil.textconv", "diff.evil.command", "filter.evil.smudge", "diff.external" })
            repository.Run("config", setting, $"touch '{marker}'; cat");
        Assert.Single((await AnalyzeAsync(from, to)).Files);
        Assert.False(File.Exists(marker));
        foreach (var name in new[] { "HEAD", "--output=x", from[..10], from.ToUpperInvariant() })
            await Assert.ThrowsAsync<ArgumentException>(() => repository.Git.CompareAsync(repository.Root, name, to));
        await Assert.ThrowsAsync<GitDiscoveryException>(() => repository.Git.CompareAsync(repository.Root, new string('a', 40), to));
    }

    [Fact]
    public async Task UnmergedFilesComeFromGit()
    {
        repository.Write("a.txt", "base\n");
        var start = repository.Commit();
        repository.Run("checkout", "-b", "side");
        repository.Write("a.txt", "side\n");
        var side = repository.Commit();
        repository.Run("checkout", "main");
        repository.Write("a.txt", "main\n");
        var main = repository.Commit();
        Assert.Equal(start, await repository.Git.MergeBaseAsync(repository.Root, side, main));
        Assert.ThrowsAny<Exception>(() => repository.Run("merge", "side"));
        var view = await repository.Git.DiscoverAsync(repository.Root, Guid.NewGuid(), new byte[32]);
        Assert.Equal(["a.txt"], view.UnmergedPaths);
    }
}
