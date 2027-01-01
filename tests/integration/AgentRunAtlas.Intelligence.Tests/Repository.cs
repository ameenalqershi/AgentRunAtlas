using System.Diagnostics;
using AgentRunAtlas.Git;
using Xunit;

namespace AgentRunAtlas.Intelligence.Tests;

/// <summary>Temporary Git repository with synthetic source text.</summary>
public sealed class Repository : IDisposable
{
    private readonly string executable;
    public string Root { get; }
    public ReadOnlyGit Git { get; }

    public Repository()
    {
        var temp = Directory.CreateTempSubdirectory("atlas-intel-").FullName;
        Root = Directory.CreateDirectory(Path.Combine(OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp, "repository")).FullName;
        executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(x => Path.Combine(x.Trim('"'), OperatingSystem.IsWindows() ? "git.exe" : "git")).First(File.Exists);
        Git = new(executable);
        Run("init", "-b", "main");
        Run("config", "user.name", "Synthetic Fixture");
        Run("config", "user.email", "fixture@example.invalid");
        Run("config", "core.autocrlf", "false");
        Run("config", "commit.gpgsign", "false");
    }

    public void Write(string path, string text)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }
    public void Delete(string path) => File.Delete(Path.Combine(Root, path));
    public string Commit()
    {
        Run("add", "-A");
        Run("commit", "-m", "Synthetic fixture", "--allow-empty");
        return Run("rev-parse", "HEAD").Trim();
    }
    public string Run(params string[] args)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output;
    }
    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Path.GetDirectoryName(Root)!, true);
    }
}
