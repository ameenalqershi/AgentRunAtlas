using System.Text;
using System.Text.RegularExpressions;

namespace AgentRunAtlas.Planning;

/// <summary>Version 1 of the Atlas import contract: bounded AgentTrail v2 subset.
/// Text is declared metadata, never trusted HTML, commands or verified evidence.</summary>
public static partial class PlanParser
{
    public const int MaxBytes = 512 * 1024, MaxNodes = 4096, MaxEdges = 16384, MaxLine = 4096;
    [GeneratedRegex(@"^##[ \t]+(.+?)[ \t]+\{#([a-z0-9][a-z0-9-]{0,63})\}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ComponentPattern();
    [GeneratedRegex(@"^[ \t]*[-*][ \t]+\[([ xX~!])\][ \t]+(.+?)[ \t]+\{#([a-z0-9][a-z0-9-]{0,63})\}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TaskPattern();
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IdPattern();
    private sealed class Fault(string code, int line) : Exception { public PlanDiagnostic Diagnostic { get; } = new(code, line); }
    private sealed class Node(string id, string title, int line)
    {
        public string Id = id, Title = title;
        public int Line = line;
        public PlanStatus Status;
        public string? Tech, By, Kind, Url;
        public PlanOrigin Origin;
        public List<Node> Tasks = [];
        public List<string> Needs = [], Links = [], Files = [];
        public HashSet<string> Fields = new(StringComparer.Ordinal);
    }
    public static PlanRead Parse(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length > MaxBytes)
            return new(null, new("size-limit", 0));
        try
        {
            var text = new UTF8Encoding(false, true).GetString(utf8.Span);
            if (text.StartsWith('\ufeff'))
                text = text[1..];
            return new(ParseText(text), null);
        }
        catch (DecoderFallbackException) { return new(null, new("invalid-utf8", 0)); }
        catch (Fault ex) { return new(null, ex.Diagnostic); }
    }
    private static PlanDocument ParseText(string text)
    {
        var components = new List<Node>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var decisions = new List<string>();
        var warnings = new List<PlanDiagnostic>();
        Node? component = null, last = null;
        string title = "";
        bool decisionMode = false;
        int lineNo = 0, edgeCount = 0;
        char fence = '\0';
        int fenceLength = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            if (raw.Length > MaxLine || raw.Any(c => char.IsControl(c) && c is not ('\t' or '\r')))
                throw new Fault("invalid-line", lineNo);
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();
            // Ignore fenced code blocks entirely, not examples mistaken for plan nodes.
            if (trimmed.Length >= 3 && trimmed[0] is '`' or '~')
            {
                int run = 0;
                while (run < trimmed.Length && trimmed[run] == trimmed[0])
                    run++;
                if (run >= 3 && (fence == '\0' || (fence == trimmed[0] && run >= fenceLength && trimmed[run..].Trim().Length == 0)))
                {
                    if (fence == '\0')
                    { fence = trimmed[0]; fenceLength = run; }
                    else
                    { fence = '\0'; fenceLength = 0; }
                    continue;
                }
            }
            if (fence != '\0' || trimmed.Length == 0)
                continue;
            if (line.StartsWith("# ", StringComparison.Ordinal) && title.Length == 0)
            { title = Plain(line[2..], lineNo); continue; }
            if (line.Equals("## decisions", StringComparison.OrdinalIgnoreCase))
            { component = last = null; decisionMode = true; continue; }
            var match = ComponentPattern().Match(line);
            if (match.Success)
            {
                component = last = Add(match.Groups[2].Value, match.Groups[1].Value);
                components.Add(component);
                decisionMode = false;
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal))
                throw new Fault("malformed-component", lineNo);
            if (decisionMode)
            {
                if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                { if (decisions.Count >= 256) throw new Fault("decision-limit", lineNo); decisions.Add(Plain(trimmed[2..], lineNo)); }
                continue;
            }
            match = TaskPattern().Match(line);
            if (match.Success)
            {
                if (component is null)
                    throw new Fault("orphan-task", lineNo);
                last = Add(match.Groups[3].Value, match.Groups[2].Value);
                last.Status = match.Groups[1].Value[0] switch { 'x' or 'X' => PlanStatus.Done, '~' => PlanStatus.Active, '!' => PlanStatus.Blocked, _ => PlanStatus.Pending };
                component.Tasks.Add(last);
                continue;
            }
            if (trimmed.StartsWith("- [", StringComparison.Ordinal) || trimmed.StartsWith("* [", StringComparison.Ordinal))
                throw new Fault("malformed-task", lineNo);
            int colon = trimmed.IndexOf(':');
            if (colon < 1)
                continue;
            var field = trimmed[..colon].ToLowerInvariant();
            if (field is not ("needs" or "links" or "files" or "tech" or "by" or "from" or "horizon" or "kind" or "url"))
                continue;
            if (last is null || component is null)
                throw new Fault("orphan-field", lineNo);
            var value = trimmed[(colon + 1)..].Trim();
            var target = field is "needs" or "links" or "files" or "kind" or "url" ? component : last;
            var canonical = field == "horizon" ? "from" : field;
            if (!target.Fields.Add(canonical))
                throw new Fault("duplicate-field", lineNo);
            switch (field)
            {
                case "needs":
                case "links":
                    var edges = List(value, lineNo);
                    if (edges.Any(x => !IdPattern().IsMatch(x)))
                        throw new Fault("invalid-edge", lineNo);
                    edgeCount += edges.Count;
                    if (edgeCount > MaxEdges)
                        throw new Fault("edge-limit", lineNo);
                    if (field == "needs")
                        target.Needs = edges;
                    else
                        target.Links = edges;
                    break;
                case "files":
                    target.Files = List(value, lineNo);
                    if (target.Files.Any(x => !SafeGlob(x)))
                        throw new Fault("unsafe-glob", lineNo);
                    break;
                case "tech":
                    target.Tech = Plain(value, lineNo);
                    break;
                case "by":
                    target.By = Plain(value, lineNo);
                    break;
                case "from":
                case "horizon":
                    target.Origin = value.ToLowerInvariant() switch { "agent" or "now" => PlanOrigin.Agent, "roadmap" or "backlog" => PlanOrigin.Roadmap, _ => throw new Fault("invalid-origin", lineNo) };
                    break;
                case "kind":
                    if (value is not ("knowledge" or "human"))
                        throw new Fault("invalid-kind", lineNo);
                    target.Kind = value;
                    break;
                case "url":
                    if (value.Length > 2048 || value.Any(c => char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '\'' or '\\') ||
                        !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                        string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0)
                        throw new Fault("unsafe-url", lineNo);
                    target.Url = value;
                    break;
            }
        }
        if (fence != '\0')
            throw new Fault("unclosed-fence", lineNo);
        if (components.Count == 0)
            throw new Fault("no-components", 0);
        var map = components.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var successors = components.ToDictionary(x => x.Id, _ => new List<string>(), StringComparer.Ordinal);
        var degrees = components.ToDictionary(x => x.Id, x => x.Needs.Count, StringComparer.Ordinal);
        foreach (var c in components)
        {
            foreach (var edge in c.Needs.Concat(c.Links))
                if (!map.ContainsKey(edge) || edge == c.Id)
                    throw new Fault("invalid-reference", c.Line);
            foreach (var edge in c.Needs)
                successors[edge].Add(c.Id);
            if (c.Files.Count == 0)
                warnings.Add(new("missing-files", c.Line));
            foreach (var t in c.Tasks)
                if (t.Status == PlanStatus.Done && t.Tech is null)
                    warnings.Add(new("uncited-done", t.Line));
        }
        var queue = new Queue<string>(degrees.Where(x => x.Value == 0).Select(x => x.Key));
        int visited = 0;
        while (queue.TryDequeue(out var id))
        { visited++; foreach (var child in successors[id]) if (--degrees[child] == 0) queue.Enqueue(child); }
        if (visited != components.Count)
            throw new Fault("dependency-cycle", 0);
        return new(1, title, components.Select(c => new PlanComponent(c.Id, c.Title, Aggregate(c.Tasks), Freeze(c.Tasks.Select(t => new PlanTask(t.Id, t.Title, t.Status, t.Tech, t.By, t.Origin))),
            Freeze(c.Needs), Freeze(c.Links), Freeze(c.Files), c.Tech, c.By, c.Origin, c.Kind, c.Url)).ToList().AsReadOnly(),
            Freeze(decisions), Freeze(warnings));

        Node Add(string id, string name)
        {
            if (ids.Count >= MaxNodes)
                throw new Fault("node-limit", lineNo);
            if (!ids.Add(id))
                throw new Fault("duplicate-id", lineNo);
            return new Node(id, Plain(name, lineNo), lineNo);
        }
    }
    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());
    private static string Plain(string text, int line)
    {
        text = text.Trim();
        if (text.Length is < 1 or > 2048)
            throw new Fault("invalid-text", line);
        return text;
    }
    private static List<string> List(string value, int line)
    {
        if (value.Length < 2 || value[0] != '[' || value[^1] != ']')
            throw new Fault("malformed-list", line);
        var inner = value[1..^1].Trim();
        if (inner.Length == 0)
            return [];
        var list = inner.Split(',').Select(x => x.Trim()).ToList();
        if (list.Count > 128 || list.Any(string.IsNullOrEmpty) || list.Distinct(StringComparer.Ordinal).Count() != list.Count)
            throw new Fault("invalid-list", line);
        return list;
    }
    private static bool SafeGlob(string value)
    {
        if (value.Length is < 1 or > 1024 || value.Contains('\\') || value.Contains(':'))
            return false;
        var parts = value.Split('/');
        return parts.Length <= 64 && parts.All(x => x.Length is > 0 and <= 255 && x is not ("." or "..") &&
            !x.EndsWith('.') && !x.EndsWith(' ') && !x.Any(c => char.IsControl(c) || c is '<' or '>' or '"' or '|' or '[' or ']' or '{' or '}') &&
            (!x.Contains("**", StringComparison.Ordinal) || x == "**") && !DeviceName(x));
    }
    private static bool DeviceName(string value)
    {
        var stem = value.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
             stem[3] is >= '0' and <= '9' or '¹' or '²' or '³');
    }
    private static PlanStatus Aggregate(List<Node> tasks)
        => tasks.Any(t => t.Status == PlanStatus.Blocked) ? PlanStatus.Blocked : tasks.Any(t => t.Status == PlanStatus.Active) ? PlanStatus.Active :
            tasks.Count > 0 && tasks.All(t => t.Status == PlanStatus.Done) ? PlanStatus.Done : PlanStatus.Pending;
}
