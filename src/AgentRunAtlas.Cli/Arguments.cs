namespace AgentRunAtlas.Cli;

public sealed class UsageException(string message) : Exception(message);

/// <summary>Small strict parser: positional values, <c>--name value</c>, <c>--name=value</c> and
/// declared switches. An option that no command read is an error, so a typing mistake cannot be
/// ignored silently.</summary>
internal sealed class Arguments
{
    private static readonly HashSet<string> Switches = new(StringComparer.Ordinal)
        { "json", "yes", "apply", "no-open", "detach", "print", "follow", "stream", "herdr", "shared", "force", "purge", "help", "allow-remote", "no-review", "reset", "hub" };
    private readonly List<string> positional = [];
    private readonly Dictionary<string, List<string>> options = new(StringComparer.Ordinal);
    private readonly HashSet<string> read = new(StringComparer.Ordinal);
    private int next;

    public Arguments(IEnumerable<string> values)
    {
        using var items = values.GetEnumerator();
        while (items.MoveNext())
        {
            var item = items.Current;
            if (item is "-h")
                item = "--help";
            if (!item.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(item);
                continue;
            }
            var name = item[2..];
            string? value = null;
            if (name.IndexOf('=') is > 0 and var equals)
                (name, value) = (name[..equals], name[(equals + 1)..]);
            else if (!Switches.Contains(name))
                value = items.MoveNext() ? items.Current : throw new UsageException($"Option --{name} needs a value.");
            if (!options.TryGetValue(name, out var list))
                options.Add(name, list = []);
            list.Add(value ?? "true");
        }
    }

    public string? Next() => next < positional.Count ? positional[next++] : null;
    public string Required(string name) => Next() ?? throw new UsageException($"Missing {name}.");
    public bool Flag(string name) => Option(name) is { } value && (value == "true" ? true : throw new UsageException($"Option --{name} takes no value."));
    public string? Option(string name)
    {
        var all = All(name);
        return all.Count > 1 ? throw new UsageException($"Option --{name} was given more than once.") : all.FirstOrDefault();
    }
    public string RequiredOption(string name) => Option(name) ?? throw new UsageException($"Missing --{name}.");
    public IReadOnlyList<string> All(string name)
    {
        read.Add(name);
        return options.TryGetValue(name, out var values) ? values : [];
    }
    public int? Number(string name, int min, int max) => Option(name) is not { } text ? null :
        int.TryParse(text, out var value) && value >= min && value <= max ? value : throw new UsageException($"Option --{name} must be a number from {min} to {max}.");

    public void Finish()
    {
        if (next < positional.Count)
            throw new UsageException($"Unexpected argument: {positional[next]}");
        if (options.Keys.FirstOrDefault(o => !read.Contains(o)) is { } unknown)
            throw new UsageException($"Unknown option: --{unknown}");
    }
}
