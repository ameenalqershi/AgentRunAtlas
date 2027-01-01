using System.Xml.Linq;
using System.Text.RegularExpressions;

if (args.Length == 2 && args[0] == "--self-test") return SelfTest(args[1]);
if (args.Length != 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: FoundationValidator <repository-root>");
    return 2;
}
return Validate(args[0]);

static int Validate(string directory)
{
    var root = Path.GetFullPath(directory);
    var errors = new List<string>();
    string At(string path) => Path.Combine(root, path);
    void Require(bool valid, string description)
    {
        if (!valid)
            errors.Add(description);
    }
    var required = new[] {
    "README.md", "README.ar.md", "LICENSE", "THIRD_PARTY_NOTICES.md",
    "CONTRIBUTING.md", "CODE_OF_CONDUCT.md", "SECURITY.md", "SUPPORT.md",
    "GOVERNANCE.md", "MAINTAINERS.md", "ROADMAP.md", "CHANGELOG.md",
    "ACCESSIBILITY.md", "AGENTS.md", "ARCHITECTURE.md", "global.json",
    "Directory.Build.props", ".github/CODEOWNERS", ".github/pull_request_template.md",
    ".github/ISSUE_TEMPLATE/bug_report.md", ".github/ISSUE_TEMPLATE/feature_request.md"
};
    foreach (var relative in required)
        Require(File.Exists(At(relative)) && new FileInfo(At(relative)).Length > 0, $"Missing or empty: {relative}");
    if (File.Exists(At("LICENSE")))
        Require(File.ReadAllText(At("LICENSE")).Contains("Apache License") &&
            File.ReadAllText(At("LICENSE")).Contains("Version 2.0, January 2004"), "License header mismatch");
    var diagramRoot = At("docs/trello-flowcharts");
    var diagrams = 0;
    var ids = new HashSet<string>(StringComparer.Ordinal);
    if (!Directory.Exists(diagramRoot))
        errors.Add("Missing diagrams directory");
    else
        foreach (var dir in Directory.EnumerateDirectories(diagramRoot))
        {
            var id = Path.GetFileName(dir);
            Require(Regex.IsMatch(id, @"^[A-Z]+-[0-9]+$"), $"Invalid task ID {id}");
            Require(ids.Add(id), $"Duplicate task directory {id}");
            var sources = Directory.GetFiles(dir, "*.mmd");
            Require(sources.Length > 0, $"No source for {id}");
            foreach (var source in sources)
            {
                diagrams++;
                Require(File.ReadAllText(source).StartsWith("flowchart "), $"Invalid source {source}");
                var svg = Path.ChangeExtension(source, ".svg");
                var png = Path.ChangeExtension(source, ".png");
                try
                {
                    var xml = XDocument.Load(svg);
                    Require(xml.Root?.Name.LocalName == "svg" && xml.Root.Attribute("viewBox") is not null, $"Invalid SVG {svg}");
                }
                catch (Exception e) when (e is IOException or System.Xml.XmlException)
                { errors.Add($"SVG unreadable: {svg}"); }
                try
                {
                    using var stream = File.OpenRead(png);
                    Span<byte> signature = new byte[8];
                    stream.ReadExactly(signature);
                    Require(signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), $"Invalid PNG {png}");
                }
                catch (IOException) { errors.Add($"PNG unreadable: {png}"); }
            }
        }
    var manifest = At("docs/engineering/task-ids.txt");
    if (!File.Exists(manifest))
        errors.Add("Missing task ID manifest");
    else
    {
        var expected = File.ReadAllLines(manifest).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        Require(expected.Length > 0 && expected.Distinct(StringComparer.Ordinal).Count() == expected.Length, "Empty or duplicate task manifest");
        foreach (var id in expected)
            Require(Regex.IsMatch(id, @"^[A-Z]+-[0-9]+$"), $"Invalid manifest ID {id}");
        Require(ids.SetEquals(expected), "Diagram task IDs differ from the task manifest");
    }
    ValidateMasterPlan(root, ids, errors);
    foreach (var file in Directory.EnumerateFiles(At("docs"), "*.md", SearchOption.AllDirectories))
    {
        var content = File.ReadAllText(file);
        Require(!Regex.IsMatch(content, @"/root/|/home/[^/\s]+/|-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----"), $"Machine-local path or private-key marker: {Path.GetRelativePath(root, file)}");
    }
    foreach (var error in errors)
        Console.Error.WriteLine(error);
    Console.WriteLine($"Required documents: {required.Length}; task IDs: {ids.Count}; diagram source sets: {diagrams}; errors: {errors.Count}");
    return errors.Count == 0 ? 0 : 1;

}


static void ValidateMasterPlan(string root, HashSet<string> ids, List<string> errors)
{
    var path = Path.Combine(root, "docs", "engineering", "master-plan.md");
    if (!File.Exists(path))
    {
        errors.Add("Missing master plan");
        return;
    }

    var lines = File.ReadAllLines(path);
    var rows = new Dictionary<string, (string Release, string Issue)>(StringComparer.Ordinal);
    var issues = new HashSet<string>(StringComparer.Ordinal);
    var cards = new HashSet<string>(StringComparer.Ordinal);
    foreach (var line in lines)
    {
        if (!Regex.IsMatch(line, @"^\| [A-Z]+-\d+ \|"))
            continue;
        var cols = line.Split('|').Select(x => x.Trim()).ToArray();
        if (cols.Length != 8)
        {
            errors.Add("Invalid master-plan row: " + line);
            continue;
        }

        var id = cols[1];
        var issue = Regex.Match(cols[3], @"^\[#(\d+)\]\(https://github\.com/ameenalqershi/AgentRunAtlas/issues/\1\)$");
        var card = Regex.Match(cols[4], @"^\[Card\]\(https://trello\.com/c/([A-Za-z0-9]+)(?:/[^)\s]+)?\)$");
        if (!issue.Success || !issues.Add(issue.Groups[1].Value))
            errors.Add("Missing, malformed or duplicate issue URL: " + id);
        if (!card.Success || !cards.Add(card.Groups[1].Value))
            errors.Add("Missing, malformed or duplicate Trello URL: " + id);
        if (!rows.TryAdd(id, (cols[2], issue.Groups[1].Value)))
            errors.Add("Duplicate master-plan task: " + id);

        var links = Regex.Matches(cols[5], @"\[(MMD|SVG|PNG)\]\(\.\./trello-flowcharts/([A-Z]+-\d+)/([A-Za-z0-9_-]+)\.(mmd|svg|png)\)");
        var formats = new HashSet<string>(StringComparer.Ordinal);
        var stems = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match link in links)
        {
            var label = link.Groups[1].Value;
            var task = link.Groups[2].Value;
            var stem = link.Groups[3].Value;
            var format = link.Groups[4].Value;
            if (task != id || !ids.Contains(task) || label.ToLowerInvariant() != format ||
                !formats.Add(format) ||
                !File.Exists(Path.Combine(root, "docs", "trello-flowcharts", task, stem + "." + format)))
                errors.Add("Invalid diagram link: " + id + " " + label);
            stems.Add(stem);
        }
        if (links.Count != 3 || !formats.SetEquals(new[] { "mmd", "svg", "png" }) || stems.Count != 1)
            errors.Add("Incomplete diagram triplet in master plan: " + id);
    }

    if (!ids.SetEquals(rows.Keys))
        errors.Add("Master-plan task IDs differ from diagram task IDs");

    var heading = Array.FindIndex(lines, x => x.StartsWith("## Full dependency graph", StringComparison.Ordinal));
    var fence = new string((char)96, 3);
    var start = heading < 0 ? -1 : Array.FindIndex(lines, heading + 1, x => x == fence + "mermaid");
    var end = start < 0 ? -1 : Array.FindIndex(lines, start + 1, x => x == fence);
    if (start < 0 || end < 0)
    {
        errors.Add("Missing master-plan dependency diagram");
        return;
    }
    var nodes = new HashSet<string>(StringComparer.Ordinal);
    var edges = new HashSet<(string From, string To)>();
    var release = "";
    foreach (var raw in lines[(start + 1)..end])
    {
        var line = raw.Trim();
        var group = Regex.Match(line, """^subgraph R\d+\["([^"]+)"\]$""");
        if (group.Success)
        {
            release = group.Groups[1].Value;
            continue;
        }
        if (line == "end")
        {
            release = "";
            continue;
        }
        var node = Regex.Match(line, """^([A-Z]+_\d+)\["([A-Z]+-\d+) #(\d+)"\]$""");
        if (node.Success)
        {
            var id = node.Groups[2].Value;
            if (node.Groups[1].Value != id.Replace('-', '_') || !nodes.Add(id) ||
                !rows.TryGetValue(id, out var row) || row.Issue != node.Groups[3].Value || row.Release != release)
                errors.Add("Dependency diagram node disagrees with matrix: " + id);
            continue;
        }
        var edge = Regex.Match(line, @"^([A-Z]+_\d+) (?:-->|-\.\->) ([A-Z]+_\d+)$");
        if (edge.Success)
        {
            var from = edge.Groups[1].Value.Replace('_', '-');
            var to = edge.Groups[2].Value.Replace('_', '-');
            if (!ids.Contains(from) || !ids.Contains(to) || !edges.Add((from, to)))
                errors.Add("Unknown or duplicate dependency edge: " + line);
            continue;
        }
        if (line.Length > 0 && line != "flowchart TB")
            errors.Add("Unexpected dependency diagram line: " + line);
    }
    if (!nodes.SetEquals(ids))
        errors.Add("Dependency diagram nodes differ from task IDs");

    var degree = ids.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
    var outgoing = ids.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
    foreach (var (from, to) in edges)
    {
        if (!degree.ContainsKey(from) || !degree.ContainsKey(to))
            continue;
        degree[to]++;
        outgoing[from].Add(to);
    }
    var queue = new Queue<string>(degree.Where(x => x.Value == 0).Select(x => x.Key));
    var visited = 0;
    while (queue.TryDequeue(out var id))
    {
        visited++;
        foreach (var next in outgoing[id])
            if (--degree[next] == 0)
                queue.Enqueue(next);
    }
    if (visited != ids.Count)
        errors.Add("Dependency diagram contains a cycle");
    Console.WriteLine($"Master-plan rows: {rows.Count}; dependency nodes: {nodes.Count}; edges: {edges.Count}");
}

static int SelfTest(string directory)
{
    if (!Directory.Exists(directory))
        return 2;
    if (Validate(directory) != 0)
        return 1;
    var scratch = Directory.CreateTempSubdirectory("agentrunatlas-foundation-").FullName;
    try
    {
        // Copy only the controlled foundation inputs, never .git, build outputs or local configuration.
        foreach (var file in Directory.EnumerateFiles(directory))
            File.Copy(file, Path.Combine(scratch, Path.GetFileName(file)));
        foreach (var subtree in new[] { "docs", ".github" })
        {
            var source = Path.Combine(directory, subtree);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var dest = Path.Combine(scratch, Path.GetRelativePath(directory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
        }
        if (Validate(scratch) != 0)
            return 1;
        var readme = Path.Combine(scratch, "README.md");
        var original = File.ReadAllBytes(readme);
        File.Delete(readme);
        if (Validate(scratch) != 1)
            return 1;
        File.WriteAllBytes(readme, original);
        Console.WriteLine("PASS: missing mandatory document rejected");
        var png = Directory.EnumerateFiles(Path.Combine(scratch, "docs", "trello-flowcharts"), "*.png", SearchOption.AllDirectories).First();
        original = File.ReadAllBytes(png);
        File.WriteAllBytes(png, [0, 1, 2]);
        if (Validate(scratch) != 1)
            return 1;
        File.WriteAllBytes(png, original);
        Console.WriteLine("PASS: invalid PNG header rejected");
        var manifest = Path.Combine(scratch, "docs", "engineering", "task-ids.txt");
        original = File.ReadAllBytes(manifest);
        File.AppendAllText(manifest, "ZZZ-99" + Environment.NewLine);
        if (Validate(scratch) != 1)
            return 1;
        File.WriteAllBytes(manifest, original);
        Console.WriteLine("PASS: missing task directory rejected");
        var note = Path.Combine(scratch, "docs", "synthetic-private-path.md");
        File.WriteAllText(note, "/root/synthetic-test-only");
        if (Validate(scratch) != 1)
            return 1;
        File.Delete(note);
        Console.WriteLine("PASS: machine-local path rejected");
        if (Validate(scratch) != 0)
            return 1;
        var plan = Path.Combine(scratch, "docs", "engineering", "master-plan.md");
        original = File.ReadAllBytes(plan);
        var planLines = File.ReadAllLines(plan);
        var firstRow = Array.FindIndex(planLines, line => Regex.IsMatch(line, @"^\| [A-Z]+-\d+ \|"));
        if (firstRow < 0)
            return 1;
        File.WriteAllLines(plan, planLines.Where((_, index) => index != firstRow));
        if (Validate(scratch) != 1)
            return 1;
        File.WriteAllBytes(plan, original);
        Console.WriteLine("PASS: missing master-plan task rejected");
        var planText = File.ReadAllText(plan);
        const string edge = " ARC_01 --> ARC_02";
        if (!planText.Contains(edge, StringComparison.Ordinal))
            return 1;
        File.WriteAllText(plan, planText.Replace(edge, edge + "\n ARC_02 --> ARC_01", StringComparison.Ordinal));
        if (Validate(scratch) != 1)
            return 1;
        File.WriteAllBytes(plan, original);
        Console.WriteLine("PASS: cyclic task dependency rejected");
        var brokenLink = planLines[firstRow].Replace("https://trello.com/c/", "https://example.invalid/c/", StringComparison.Ordinal);
        planLines[firstRow] = brokenLink;
        File.WriteAllLines(plan, planLines);
        if (Validate(scratch) != 1)
            return 1;
        File.WriteAllBytes(plan, original);
        Console.WriteLine("PASS: malformed Trello card link rejected");
        if (Validate(scratch) != 0)
            return 1;
        Console.WriteLine("PASS: clean foundation and seven negative fixtures");
        return 0;
    }
    finally
    {
        Directory.Delete(scratch, recursive: true);
    }
}
