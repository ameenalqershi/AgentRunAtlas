using System.Security.Cryptography;
using AgentRunAtlas.Planning;

namespace AgentRunAtlas.Planning.Tests;

public sealed class MonitorTests : IDisposable
{
    private readonly string root;
    private readonly Guid project = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private string Plan => Path.Combine(root, "PLAN.md");
    private const string Valid = "## Service {#service}\n- [ ] Task {#task}\n";
    public MonitorTests()
    {
        var temp = Directory.CreateTempSubdirectory("ara-plan-").FullName;
        root = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
    }
    [Fact]
    public void MissingInvalidAndRestoredPlanRetainStableState()
    {
        using var monitor = new PlanMonitor(project, root);
        var empty = monitor.Refresh(now);
        Assert.Equal(PlanAvailability.Missing, empty.Availability);
        Assert.Null(empty.LastValid);
        File.WriteAllText(Plan, Valid);
        var before = SHA256.HashData(File.ReadAllBytes(Plan));
        var modified = File.GetLastWriteTimeUtc(Plan);
        var first = monitor.Refresh(now);
        Assert.Equal(1, first.Revision);
        Assert.Equal(project, first.ProjectId);
        Assert.Equal(PlanEvidence.Declared, first.Evidence);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(Plan)));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(Plan));
        File.WriteAllText(Plan, Valid + "needs: [missing]");
        var invalid = monitor.Refresh(now.AddMinutes(1));
        Assert.Equal(PlanAvailability.Invalid, invalid.Availability);
        Assert.Same(first.LastValid, invalid.LastValid);
        Assert.True(invalid.Stale);
        File.Delete(Plan);
        var missing = monitor.Refresh(now.AddMinutes(2));
        Assert.Equal(PlanAvailability.Missing, missing.Availability);
        Assert.Same(first.LastValid, missing.LastValid);
        File.WriteAllText(Plan, Valid);
        Assert.Equal(1, monitor.Refresh(now.AddMinutes(3)).Revision);
        File.WriteAllText(Plan, Valid.Replace("[ ]", "[x]", StringComparison.Ordinal));
        var next = monitor.Refresh(now.AddMinutes(4));
        Assert.Equal(2, next.Revision);
        Assert.Equal("task", next.LastValid!.Components[0].Tasks[0].Id);
        Assert.Equal(PlanStatus.Done, next.LastValid.Components[0].Status);
    }
    [Fact]
    public void ActivityStalenessNeverTurnsDeclaredWorkIntoVerifiedProgress()
    {
        File.WriteAllText(Plan, Valid);
        using var monitor = new PlanMonitor(project, root);
        Assert.False(monitor.Refresh(now).Stale);
        Assert.True(monitor.Refresh(now.AddMinutes(30), now.AddMinutes(25)).Stale);
        Assert.False(monitor.Refresh(now.AddHours(1), now.AddMinutes(25)).Stale);
        Assert.False(monitor.Refresh(now.AddMinutes(30), now.AddMinutes(31)).Stale);
    }
    [Fact]
    public void OversizedPlanAndProjectIsolation()
    {
        File.WriteAllText(Plan, Valid);
        using var one = new PlanMonitor(project, root);
        var first = one.Refresh(now);
        using var two = new PlanMonitor(Guid.NewGuid(), root);
        File.WriteAllBytes(Plan, new byte[PlanParser.MaxBytes + 1]);
        Assert.Equal("size-limit", one.Refresh(now).Error!.Code);
        Assert.Same(first.LastValid, one.Refresh(now).LastValid);
        Assert.Null(two.Refresh(now).LastValid);
        Assert.Throws<ArgumentException>(() => new PlanMonitor(Guid.Empty, root));
        one.Dispose();
        Assert.Throws<ObjectDisposedException>(() => one.Refresh(now));
    }
    [Fact]
    public void NativeOpenRejectsSymlinkOrJunction()
    {
        File.WriteAllText(Plan, Valid);
        using var monitor = new PlanMonitor(project, root);
        var first = monitor.Refresh(now);
        File.Delete(Plan);
        // A directory at the plan filename must not be treated as a readable plan.
        Directory.CreateDirectory(Plan);
        Assert.Equal(PlanAvailability.Invalid, monitor.Refresh(now).Availability);
        Directory.Delete(Plan);
        if (!OperatingSystem.IsWindows())
        {
            var other = Path.Combine(root, "other.txt");
            File.WriteAllText(other, "## Secret {#secret}");
            File.CreateSymbolicLink(Plan, other);
            var rejected = monitor.Refresh(now);
            Assert.Equal(PlanAvailability.Invalid, rejected.Availability);
            Assert.Same(first.LastValid, rejected.LastValid);
            File.Delete(Plan);
        }
    }
    [Fact]
    public void ActualConcurrentRewriteBetweenPinnedReadsKeepsLastValid()
    {
        File.WriteAllText(Plan, Valid);
        bool mutate = false;
        using var monitor = new PlanMonitor(project, root, () =>
        {
            if (mutate)
                File.WriteAllText(Plan, Valid.Replace("[ ]", "[x]", StringComparison.Ordinal));
        });
        var first = monitor.Refresh(now);
        mutate = true;
        var invalid = monitor.Refresh(now.AddMinutes(1));
        Assert.Equal("concurrent-change", invalid.Error!.Code);
        Assert.Same(first.LastValid, invalid.LastValid);
        Assert.Equal(1, invalid.Revision);
        mutate = false;
        var recovered = monitor.Refresh(now.AddMinutes(2));
        Assert.Equal(2, recovered.Revision);
        Assert.Equal(PlanStatus.Done, recovered.LastValid!.Components[0].Status);
    }

    [Fact]
    public async Task PeriodicLoopPublishesMissingInvalidAndRestoredViews()
    {
        using var monitor = new PlanMonitor(project, root);
        var loop = new PlanRefreshLoop(monitor);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var seen = new List<PlanAvailability>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.RunAsync(async (view, ct) =>
        {
            seen.Add(view.Availability);
            switch (seen.Count)
            {
                case 1:
                    await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RunAsync((_, _) => ValueTask.CompletedTask, TimeSpan.FromMilliseconds(100), ct));
                    File.WriteAllText(Plan, Valid);
                    break;
                case 2:
                    File.WriteAllText(Plan, Valid + "needs: [missing]");
                    break;
                case 3:
                    Assert.NotNull(view.LastValid);
                    File.Delete(Plan);
                    break;
                case 4:
                    Assert.NotNull(view.LastValid);
                    File.WriteAllText(Plan, Valid);
                    break;
                case 5:
                    Assert.Equal(1, view.Revision);
                    cancel.Cancel();
                    break;
            }
        }, TimeSpan.FromMilliseconds(100), cancel.Token));
        Assert.Equal(new[]{PlanAvailability.Missing,PlanAvailability.Declared,PlanAvailability.Invalid,
            PlanAvailability.Missing,PlanAvailability.Declared}, seen);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunAsync((_, _) => ValueTask.CompletedTask, TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task RealGitFallbackAndPlanReturnPreserveDeclaredIdentity()
    {
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var git = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(x => Path.Combine(x.Trim('"'), name)).First(File.Exists);
        void Run(params string[] args)
        {
            var start = new System.Diagnostics.ProcessStartInfo(git)
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(10000));
            Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult());
            _ = output.GetAwaiter().GetResult();
        }
        Run("init", "-b", "trunk");
        Run("config", "user.name", "Fixture");
        Run("config", "user.email", "fixture@example.invalid");
        Run("config", "maintenance.auto", "false");
        File.WriteAllText(Path.Combine(root, "fixture.txt"), "fixture");
        Run("add", "fixture.txt");
        Run("commit", "-m", "Fixture");
        Run("branch", "feature");
        File.WriteAllText(Plan, Valid);
        using var monitor = new PlanMonitor(project, root);
        var first = monitor.Refresh(now);
        File.Delete(Plan);
        var gitObservation = await new AgentRunAtlas.Git.ReadOnlyGit(git).DiscoverAsync(root, project, new byte[32]);
        var fallback = PlanProjection.Compose(monitor.Refresh(now.AddMinutes(1)), gitObservation);
        Assert.Equal(PlanEvidence.Inferred, fallback.DisplayEvidence);
        Assert.Equal(2, fallback.Inference!.Branches.Count);
        Assert.Same(first.LastValid, fallback.Declaration.LastValid);
        File.WriteAllText(Plan, Valid);
        var restored = PlanProjection.Compose(monitor.Refresh(now.AddMinutes(2)), gitObservation);
        Assert.Equal(PlanEvidence.Declared, restored.DisplayEvidence);
        Assert.Equal(1, restored.Declaration.Revision);
        Assert.Equal("task", restored.Declaration.LastValid!.Components[0].Tasks[0].Id);
        Assert.Null(restored.Inference);
    }

    [Fact]
    public async Task LoopReleasesAdmissionAfterPublisherFailureOrCancellation()
    {
        using var monitor = new PlanMonitor(project, root);
        var loop = new PlanRefreshLoop(monitor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RunAsync((_, _) => throw new InvalidOperationException("fixture"),
            TimeSpan.FromMilliseconds(100), CancellationToken.None));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await loop.RunAsync((_, _) => throw new InvalidOperationException("must not publish"), TimeSpan.FromMilliseconds(100), canceled.Token);
        await Assert.ThrowsAsync<ArgumentNullException>(() => loop.RunAsync(null!, TimeSpan.FromMilliseconds(100), CancellationToken.None));
    }

    [Fact]
    public void NativeHardlinkCannotReplacePlan()
    {
        File.WriteAllText(Plan, Valid);
        using var monitor = new PlanMonitor(project, root);
        var first = monitor.Refresh(now);
        File.Delete(Plan);
        var outside = Path.Combine(root, "private.txt");
        File.WriteAllText(outside, "## Private {#private}");
        var start = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /H \"{Plan}\" \"{outside}\"")
            : new System.Diagnostics.ProcessStartInfo("ln") { ArgumentList = { outside, Plan } };
        start.UseShellExecute = false;
        using var process = System.Diagnostics.Process.Start(start)!;
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
        var denied = monitor.Refresh(now.AddMinutes(1));
        Assert.Equal(PlanAvailability.Invalid, denied.Availability);
        Assert.Same(first.LastValid, denied.LastValid);
        File.Delete(Plan);
    }

    [Fact]
    public void ReplacedInodeBetweenReadsIsRejectedEvenWithIdenticalBytes()
    {
        File.WriteAllText(Plan, Valid);
        bool replace = false;
        using var monitor = new PlanMonitor(project, root, () =>
        {
            if (!replace)
                return;
            var next = Path.Combine(root, "next");
            File.WriteAllText(next, Valid);
            File.Move(next, Plan, true);
        });
        var first = monitor.Refresh(now);
        replace = true;
        var denied = monitor.Refresh(now.AddMinutes(1));
        Assert.Equal("concurrent-change", denied.Error!.Code);
        Assert.Same(first.LastValid, denied.LastValid);
    }

    [Fact]
    public void DirectoryLinkAtPlanPathNeverReadsTarget()
    {
        File.WriteAllText(Plan, Valid);
        using var monitor = new PlanMonitor(project, root);
        var first = monitor.Refresh(now);
        File.Delete(Plan);
        var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        File.WriteAllText(Path.Combine(target, "private.txt"), "private");
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{Plan}\" \"{target}\"") { UseShellExecute = false })!;
            Assert.True(process.WaitForExit(10000));
            Assert.Equal(0, process.ExitCode);
        }
        else
            Directory.CreateSymbolicLink(Plan, target);
        try
        {
            var rejected = monitor.Refresh(now);
            Assert.Equal(PlanAvailability.Invalid, rejected.Availability);
            Assert.Same(first.LastValid, rejected.LastValid);
        }
        finally { Directory.Delete(Plan); }
    }

    [Fact]
    public void GrowingStreamIsBoundedEvenWhenInitialLengthIsSmall()
    {
        using var growing = new GrowingStream(new byte[PlanParser.MaxBytes + 1]);
        Assert.Null(PlanMonitor.ReadBounded(growing));
        using var exact = new MemoryStream(new byte[PlanParser.MaxBytes]);
        Assert.Equal(PlanParser.MaxBytes, PlanMonitor.ReadBounded(exact)!.Length);
    }
    private sealed class GrowingStream(byte[] data) : MemoryStream(data)
    {
        public override long Length => 1;
    }
    [Fact]
    public void MissingRootCannotPublishStalePlanAsCurrent()
    {
        // Windows native anchors intentionally deny renaming the open directory.
        File.WriteAllText(Plan, Valid);
        using var monitor = new PlanMonitor(project, root);
        var first = monitor.Refresh(now);
        string moved = root + "-moved";
        if (OperatingSystem.IsWindows())
        {
            Assert.ThrowsAny<IOException>(() => Directory.Move(root, moved));
            Assert.Equal(PlanAvailability.Declared, monitor.Refresh(now).Availability);
            return;
        }
        Directory.Move(root, moved);
        try
        {
            var missing = monitor.Refresh(now.AddMinutes(1));
            Assert.Equal(PlanAvailability.Invalid, missing.Availability);
            Assert.Equal("root-unavailable", missing.Error!.Code);
            Assert.Same(first.LastValid, missing.LastValid);
            Assert.True(missing.Stale);
        }
        finally { Directory.Move(moved, root); }
    }
    public void Dispose()
    {
        var git = Path.Combine(root, ".git");
        if (Directory.Exists(git))
            foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, true);
    }
}
