using System.Text;
using AgentRunAtlas.Planning;

namespace AgentRunAtlas.Planning.Tests;

public sealed class PlanTests
{
    private static PlanRead Parse(string text) => PlanParser.Parse(Encoding.UTF8.GetBytes(text));
    private const string Header = "# Project\n## Build API {#api}\nfiles: [src/api/**]\n";
    [Fact]
    public void FieldsAndStatesPreserveDeclaredMeaning()
    {
        var result = Parse("""
            # مشروع تجريبي
            ## Build API {#api}
            tech: C#
            files: [src/api/**, config.json]
            links: [ui]
            kind: knowledge
            url: https://example.invalid/docs
            - [x] Done {#done}
              tech: fixture
              by: codex
              from: agent
            - [~] Active {#active}
              horizon: now
            - [!] Blocked {#blocked}
              from: backlog
            - [ ] Pending {#pending}
            ## Show UI {#ui}
            needs: [api]
            links: [api]
            kind: human
            - [X] Render {#render}
            ## decisions
            - Synthetic decision
            """);
        Assert.Null(result.Error);
        var doc = result.Document!;
        Assert.Equal(1, doc.Version);
        Assert.Equal("مشروع تجريبي", doc.Title);
        var api = doc.Components[0];
        var ui = doc.Components[1];
        Assert.Equal(PlanStatus.Blocked, api.Status);
        Assert.Equal(PlanStatus.Done, ui.Status);
        Assert.Equal(new[] { PlanStatus.Done, PlanStatus.Active, PlanStatus.Blocked, PlanStatus.Pending }, api.Tasks.Select(x => x.Status));
        Assert.Equal("C#", api.Tech);
        Assert.Equal("knowledge", api.Kind);
        Assert.Equal("human", ui.Kind);
        Assert.Equal("https://example.invalid/docs", api.Url);
        Assert.Equal("codex", api.Tasks[0].By);
        Assert.Equal(PlanOrigin.Agent, api.Tasks[1].Origin);
        Assert.Equal(PlanOrigin.Roadmap, api.Tasks[2].Origin);
        Assert.Equal(new[] { "api" }, ui.Needs);
        Assert.Equal(new[] { "ui" }, api.Links);
        Assert.Equal(new[] { "src/api/**", "config.json" }, api.Files);
        Assert.Equal("Synthetic decision", Assert.Single(doc.Decisions));
        Assert.Contains(doc.Warnings, x => x.Code == "uncited-done");
        Assert.Contains(doc.Warnings, x => x.Code == "missing-files");
    }
    [Theory]
    [InlineData("- [~] A {#a}", PlanStatus.Active)]
    [InlineData("- [ ] A {#a}", PlanStatus.Pending)]
    [InlineData("- [x] A {#a}\n- [ ] B {#b}", PlanStatus.Pending)]
    [InlineData("- [x] A {#a}", PlanStatus.Done)]
    [InlineData("", PlanStatus.Pending)]
    public void ComponentAggregation(string tasks, PlanStatus expected)
        => Assert.Equal(expected, Parse(Header + tasks).Document!.Components[0].Status);
    [Theory]
    [InlineData("## Duplicate {#api}", "duplicate-id")]
    [InlineData("- [ ] Duplicate {#api}", "duplicate-id")]
    [InlineData("needs: [missing]", "invalid-reference")]
    [InlineData("links: [api]", "invalid-reference")]
    [InlineData("needs: [b]\n## B {#b}\nneeds: [api]", "dependency-cycle")]
    [InlineData("needs: [b,b]", "invalid-list")]
    [InlineData("needs: [b,]", "invalid-list")]
    [InlineData("needs: [B]", "invalid-edge")]
    [InlineData("needs: b", "malformed-list")]
    [InlineData("## No id", "malformed-component")]
    [InlineData("- [z] Broken {#b}", "malformed-task")]
    [InlineData("- [ ] Broken", "malformed-task")]
    [InlineData("tech: a\ntech: b", "duplicate-field")]
    [InlineData("from: invented", "invalid-origin")]
    [InlineData("kind: invented", "invalid-kind")]
    [InlineData("url: javascript:alert(1)", "unsafe-url")]
    [InlineData("url: https://user:pass@example.invalid", "unsafe-url")]
    [InlineData("url: https://example.invalid/a b", "unsafe-url")]
    [InlineData("url: https://example.invalid/<script>", "unsafe-url")]
    [InlineData("tech: ", "invalid-text")]
    [InlineData("```md\n## fake {#fake}", "unclosed-fence")]
    [InlineData("hello\0world", "invalid-line")]
    public void InvalidStructuresFailWithBoundedDiagnostic(string tail, string code)
    {
        var result = Parse(Header + tail);
        Assert.Null(result.Document);
        Assert.Equal(code, result.Error!.Code);
    }
    [Theory]
    [InlineData("../outside/**")]
    [InlineData("/outside")]
    [InlineData("C:/outside")]
    [InlineData("src\\outside")]
    [InlineData("src//a")]
    [InlineData("src/a**b")]
    [InlineData("src/./a")]
    [InlineData("src/a.")]
    [InlineData("src/<a>")]
    [InlineData("src/NUL.txt")]
    [InlineData("src/COM1")]
    [InlineData("src/LPT9.txt")]
    public void RejectsUnsafeGlob(string glob)
        => Assert.Equal("unsafe-glob", Parse("## A {#a}\nfiles: [" + glob + "]").Error!.Code);
    [Fact]
    public void BoundedInputAndFencedExamples()
    {
        Assert.Equal("size-limit", PlanParser.Parse(new byte[PlanParser.MaxBytes + 1]).Error!.Code);
        Assert.Equal("invalid-utf8", PlanParser.Parse(new byte[] { 0xff }).Error!.Code);
        Assert.Equal("invalid-line", Parse(Header + new string('a', 4097)).Error!.Code);
        Assert.Equal("orphan-task", Parse("- [ ] A {#a}").Error!.Code);
        Assert.Equal("orphan-field", Parse("tech: test").Error!.Code);
        Assert.Equal("no-components", Parse("# Heading").Error!.Code);
        var result = Parse("\ufeff" + Header + "\r\n```md\r\n## Fake {#fake}\r\n```\r\n- [ ] Real {#real}");
        Assert.Single(result.Document!.Components);
        Assert.Equal("real", Assert.Single(result.Document.Components[0].Tasks).Id);
    }
    [Fact]
    public void DecisionAndEdgeBudgetsRejectOversizedStructures()
    {
        var decisions = Header + "## decisions\n" + string.Concat(Enumerable.Repeat("- fixture\n", 257));
        Assert.Equal("decision-limit", Parse(decisions).Error!.Code);
        var edges = new StringBuilder();
        var refs = string.Join(",", Enumerable.Range(0, 128).Select(i => "n" + i));
        for (int i = 0; i < 130; i++)
            edges.Append("## Component {#n").Append(i).Append("}\nlinks: [").Append(refs).Append("]\n");
        Assert.Equal("edge-limit", Parse(edges.ToString()).Error!.Code);
    }
    [Fact]
    public void LargeGraphIsIterativeAndBounded()
    {
        var b = new StringBuilder();
        for (int i = 0; i < 4096; i++)
        {
            b.Append("## Component {#n").Append(i).Append("}\n");
            if (i > 0)
                b.Append("needs: [n").Append(i - 1).Append("]\n");
        }
        Assert.Equal(4096, Parse(b.ToString()).Document!.Components.Count);
        b.Append("## Too many {#extra}\n");
        Assert.Equal("node-limit", Parse(b.ToString()).Error!.Code);
    }
    [Theory]
    [InlineData("CON")]
    [InlineData("PRN.txt")]
    [InlineData("AUX")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("COM²")]
    [InlineData("LPT³")]
    [InlineData("COM¹")]
    public void ReservedWindowsNamesAreRejectedEvenOnUnix(string value)
        => Assert.Equal("unsafe-glob", Parse("## A {#a}\nfiles: [" + value + "]").Error!.Code);
    [Fact]
    public void OptionalFieldsAndUnknownProseAreNotExecutable()
    {
        var result = Parse("# Project\n## A {#a}\nfiles: []\nunknown: ignored\n## decisions\n* fixture\nOrdinary prose");
        Assert.Null(result.Error);
        Assert.Empty(result.Document!.Components[0].Files);
        Assert.Equal("fixture", Assert.Single(result.Document.Decisions));
        Assert.Null(Parse("## A {#a}\nurl: http://example.invalid").Error);
        Assert.Equal("unsafe-url", Parse("## A {#a}\nurl: not-a-uri").Error!.Code);
        Assert.Equal("unsafe-url", Parse("## A {#a}\nurl: https://example.invalid/" + new string('a', 2049)).Error!.Code);
        Assert.Equal("unsafe-url", Parse("## A {#a}\nurl: https://example.invalid/a\\b").Error!.Code);
        Assert.Equal("unsafe-url", Parse("## A {#a}\nurl: https://example.invalid/a'b").Error!.Code);
        Assert.Equal("unsafe-url", Parse("## A {#a}\nurl: https://example.invalid/a\"b").Error!.Code);
        Assert.Equal("unsafe-glob", Parse("## A {#a}\nfiles: [" + new string('a', 1025) + "]").Error!.Code);
        Assert.Equal("invalid-text", Parse("## A {#a}\ntech: " + new string('a', 2049)).Error!.Code);
    }
    [Fact]
    public void SimilarButNonDeviceNamesRemainValid()
    {
        var result = Parse("## A {#a}\nfiles: [COMa,LPTa,ABC1,COM0,LPT0,COM⁴]");
        Assert.Equal("unsafe-glob", result.Error!.Code);
        Assert.Null(Parse("## A {#a}\nfiles: [COMa,LPTa,ABC1,COM⁴]").Error);
    }
}
