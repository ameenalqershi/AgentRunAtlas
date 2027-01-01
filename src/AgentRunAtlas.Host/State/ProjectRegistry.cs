using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Host.State;

public enum ProviderLog { Claude, Codex }
/// <param name="Logs">Provider logs that the owner approved for this project. Empty means that Atlas
/// reads no agent log at all.</param>
public sealed record ProjectRegistration(Guid Id, string Name, string Root, IReadOnlyList<ProviderLog> Logs, DateTimeOffset AddedAt, int RetentionDays = 30)
{
    public AtlasId ProjectId => new(Id);
}
public sealed record RegistryDocument(int Schema, IReadOnlyList<ProjectRegistration> Projects);

/// <summary>Explicit list of projects that the owner approved. Registration is the only way for a
/// path to become readable by the host.</summary>
public sealed class ProjectRegistry(string path)
{
    public const int Schema = 1, MaxProjects = 64, MaxRetentionDays = 365;

    public IReadOnlyList<ProjectRegistration> Read()
    {
        RegistryDocument? document;
        try
        { document = PrivateFiles.ReadJson<RegistryDocument>(path); }
        catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException)
        { throw new AtlasException("registry-invalid", $"The project registry {path} cannot be read. Fix or remove the file.", ex); }
        if (document is null)
            return [];
        Validate(document);
        return document.Projects;
    }

    public ProjectRegistration Add(string root, IReadOnlyCollection<ProviderLog> logs, DateTimeOffset now, string? name = null, int? retentionDays = null)
    {
        root = Canonicalize(root);
        return Update(projects =>
        {
            var existing = projects.FindIndex(p => SamePath(p.Root, root));
            var prior = existing < 0 ? null : projects[existing];
            var next = new ProjectRegistration(prior?.Id ?? Guid.NewGuid(), name ?? prior?.Name ?? DefaultName(root), root,
                logs.Concat(prior?.Logs ?? []).Distinct().Order().ToArray(), prior?.AddedAt ?? now, retentionDays ?? prior?.RetentionDays ?? 30);
            if (prior is null)
                projects.Add(next);
            else
                projects[existing] = next;
            return next;
        });
    }

    public ProjectRegistration SetLogs(Guid id, IReadOnlyCollection<ProviderLog> logs) => Update(projects =>
    {
        int index = projects.FindIndex(p => p.Id == id);
        if (index < 0)
            throw new AtlasException("project-not-found", "The project is not registered.");
        return projects[index] = projects[index] with { Logs = logs.Distinct().Order().ToArray() };
    });

    public bool Remove(Guid id) => Update(projects => projects.RemoveAll(p => p.Id == id) != 0);

    public void Replace(IReadOnlyList<ProjectRegistration> projects) => Update(current =>
    {
        current.Clear();
        current.AddRange(projects);
        return true;
    });

    private T Update<T>(Func<List<ProjectRegistration>, T> change)
    {
        // Separate commands may register projects at the same time.
        using var guard = Guard();
        var projects = Read().ToList();
        var result = change(projects);
        var document = new RegistryDocument(Schema, projects);
        Validate(document);
        PrivateFiles.WriteJson(path, document);
        return result;
    }

    private FileStream Guard()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            { return new FileStream(path + ".lock", PrivateFiles.Options(FileMode.OpenOrCreate, FileAccess.ReadWrite)); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(20); }
            catch (IOException ex) { throw new AtlasException("registry-busy", "Another command is changing the project registry.", ex); }
        }
    }

    public static void Validate(RegistryDocument document)
    {
        if (document.Schema != Schema)
            throw new AtlasException("registry-schema", $"Registry schema {document.Schema} is not supported; expected {Schema}.");
        if (document.Projects is null || document.Projects.Count > MaxProjects || document.Projects.Any(p => p is null || p.Id == Guid.Empty ||
            string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100 || p.Name.Any(char.IsControl) || !Path.IsPathFullyQualified(p.Root ?? "") ||
            p.Logs is null || p.Logs.Any(l => !Enum.IsDefined(l)) || p.RetentionDays is < 1 or > MaxRetentionDays) ||
            document.Projects.DistinctBy(p => p.Id).Count() != document.Projects.Count)
            throw new AtlasException("registry-invalid", "The project registry contains an invalid entry.");
    }

    /// <summary>Resolves links once at registration. Every later read rejects a linked path, so a
    /// replaced directory cannot move the approved scope.</summary>
    public static string Canonicalize(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var current = Path.GetPathRoot(full)!;
            int links = 0;
            var rest = new Stack<string>(full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Reverse());
            while (rest.TryPop(out var part))
            {
                var next = new DirectoryInfo(Path.Combine(current, part));
                if (!next.Exists)
                    throw new AtlasException("path-not-found", $"The directory {full} does not exist.");
                if (next.LinkTarget is not { } target)
                {
                    current = next.FullName;
                    continue;
                }
                if (++links > 40)
                    throw new AtlasException("path-invalid", $"The directory {full} has too many links.");
                var resolved = Path.GetFullPath(target, current);
                current = Path.GetPathRoot(resolved)!;
                foreach (var segment in resolved[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Reverse())
                    rest.Push(segment);
            }
            if (current == Path.GetPathRoot(current))
                throw new AtlasException("path-too-broad", "A file system root cannot be monitored. Choose a project directory.");
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { throw new AtlasException("path-invalid", $"The directory {path} cannot be used: {ex.Message}", ex); }
    }

    public static bool SamePath(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static string DefaultName(string root)
    {
        var name = new string(Path.GetFileName(root).Where(c => !char.IsControl(c)).Take(100).ToArray());
        return string.IsNullOrWhiteSpace(name) ? "project" : name;
    }
}
