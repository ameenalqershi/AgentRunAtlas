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
    if (!valid) errors.Add(description);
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
if (!Directory.Exists(diagramRoot)) errors.Add("Missing diagrams directory");
else foreach (var dir in Directory.EnumerateDirectories(diagramRoot))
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
            Require(signature.SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}), $"Invalid PNG {png}");
        }
        catch (IOException) { errors.Add($"PNG unreadable: {png}"); }
    }
}
var manifest = At("docs/engineering/task-ids.txt");
if (!File.Exists(manifest)) errors.Add("Missing task ID manifest");
else
{
    var expected = File.ReadAllLines(manifest).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
    Require(expected.Length > 0 && expected.Distinct(StringComparer.Ordinal).Count() == expected.Length, "Empty or duplicate task manifest");
    foreach (var id in expected) Require(Regex.IsMatch(id, @"^[A-Z]+-[0-9]+$"), $"Invalid manifest ID {id}");
    Require(ids.SetEquals(expected), "Diagram task IDs differ from the task manifest");
}
foreach (var file in Directory.EnumerateFiles(At("docs"), "*.md", SearchOption.AllDirectories))
{
    var content = File.ReadAllText(file);
    Require(!Regex.IsMatch(content, @"/root/|/home/[^/\s]+/|-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----"), $"Machine-local path or private-key marker: {Path.GetRelativePath(root, file)}");
}
foreach (var error in errors) Console.Error.WriteLine(error);
Console.WriteLine($"Required documents: {required.Length}; task IDs: {ids.Count}; diagram source sets: {diagrams}; errors: {errors.Count}");
return errors.Count == 0 ? 0 : 1;

}

static int SelfTest(string directory)
{
    if (!Directory.Exists(directory)) return 2;
    if (Validate(directory) != 0) return 1;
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
        if (Validate(scratch) != 0) return 1;
        var readme = Path.Combine(scratch, "README.md");
        var original = File.ReadAllBytes(readme);
        File.Delete(readme);
        if (Validate(scratch) != 1) return 1;
        File.WriteAllBytes(readme, original);
        Console.WriteLine("PASS: missing mandatory document rejected");
        var png = Directory.EnumerateFiles(Path.Combine(scratch, "docs", "trello-flowcharts"), "*.png", SearchOption.AllDirectories).First();
        original = File.ReadAllBytes(png);
        File.WriteAllBytes(png, [0, 1, 2]);
        if (Validate(scratch) != 1) return 1;
        File.WriteAllBytes(png, original);
        Console.WriteLine("PASS: invalid PNG header rejected");
        var manifest = Path.Combine(scratch, "docs", "engineering", "task-ids.txt");
        original = File.ReadAllBytes(manifest);
        File.AppendAllText(manifest, "ZZZ-99" + Environment.NewLine);
        if (Validate(scratch) != 1) return 1;
        File.WriteAllBytes(manifest, original);
        Console.WriteLine("PASS: missing task directory rejected");
        var note = Path.Combine(scratch, "docs", "synthetic-private-path.md");
        File.WriteAllText(note, "/root/synthetic-test-only");
        if (Validate(scratch) != 1) return 1;
        File.Delete(note);
        Console.WriteLine("PASS: machine-local path rejected");
        if (Validate(scratch) != 0) return 1;
        Console.WriteLine("PASS: clean foundation and four negative fixtures");
        return 0;
    }
    finally
    {
        Directory.Delete(scratch, recursive: true);
    }
}
