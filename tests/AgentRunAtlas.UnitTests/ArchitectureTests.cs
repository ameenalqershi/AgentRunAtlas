using System.Xml.Linq;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.UnitTests;

public sealed class ArchitectureTests
{
    [Fact]
    public void Domain_has_no_project_package_or_transport_dependencies()
    {
        var project = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "AgentRunAtlas.Domain", "AgentRunAtlas.Domain.csproj"));
        Assert.Empty(project.Descendants("ProjectReference"));
        Assert.Empty(project.Descendants("PackageReference"));
        var dependencies = typeof(AgentSession).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain(dependencies, name => name is not null &&
            (name.StartsWith("AgentRunAtlas.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal)
             || name.StartsWith("System.Net.", StringComparison.Ordinal) || name.StartsWith("System.Text.Json", StringComparison.Ordinal)));
    }

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AgentRunAtlas.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
