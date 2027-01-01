using System.Xml.Linq;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.UnitTests;

public sealed class ArchitectureTests
{
    [Fact]
    public void Contracts_are_independent_and_application_depends_only_on_domain_and_contracts()
    {
        var root = RepositoryRoot();
        var contracts = XDocument.Load(Path.Combine(root, "src", "AgentRunAtlas.Contracts", "AgentRunAtlas.Contracts.csproj"));
        Assert.Empty(contracts.Descendants("ProjectReference"));
        Assert.Empty(contracts.Descendants("PackageReference"));
        var application = XDocument.Load(Path.Combine(root, "src", "AgentRunAtlas.Application", "AgentRunAtlas.Application.csproj"));
        var references = application.Descendants("ProjectReference").Select(r => (string)r.Attribute("Include")!).Order().ToArray();
        Assert.Equal(new[] { "../AgentRunAtlas.Contracts/AgentRunAtlas.Contracts.csproj", "../AgentRunAtlas.Domain/AgentRunAtlas.Domain.csproj" }, references);
        Assert.Empty(application.Descendants("PackageReference"));
        Assert.DoesNotContain(typeof(AgentRunAtlas.Contracts.AgentEventDto).Assembly.GetReferencedAssemblies(),
            a => a.Name!.StartsWith("AgentRunAtlas.", StringComparison.Ordinal));
        Assert.DoesNotContain(typeof(AgentRunAtlas.Application.EventNormalizer).Assembly.GetReferencedAssemblies(),
            a => a.Name!.StartsWith("AgentRunAtlas.", StringComparison.Ordinal) &&
                a.Name is not ("AgentRunAtlas.Domain" or "AgentRunAtlas.Contracts"));
    }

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

    /// <summary>Feature modules stay replaceable: only the hosts put them together.</summary>
    [Theory]
    [InlineData("Mcp", "")]
    [InlineData("Intelligence", "Git Graph Monitoring")]
    [InlineData("Verification", "")]
    [InlineData("Coordination", "Graph")]
    [InlineData("Integrations", "Coordination Verification")]
    [InlineData("Node", "Contracts Monitoring Security")]
    public void Feature_modules_reference_only_their_listed_modules(string module, string allowed)
    {
        var project = XDocument.Load(Path.Combine(RepositoryRoot(), "src", $"AgentRunAtlas.{module}", $"AgentRunAtlas.{module}.csproj"));
        var references = project.Descendants("ProjectReference").Select(r => Path.GetFileNameWithoutExtension((string)r.Attribute("Include")!)["AgentRunAtlas.".Length..]).Order(StringComparer.Ordinal);
        Assert.Equal(allowed, string.Join(' ', references));
    }

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AgentRunAtlas.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root was not found.");
    }
}
