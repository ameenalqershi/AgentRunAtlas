using System.Diagnostics;
namespace AgentRunAtlas.FileSystem.Tests;

public sealed class MonitorTests : IDisposable
{
    private readonly string root;
    public MonitorTests()
    {
        var temp = Directory.CreateTempSubdirectory("ara-fs-").FullName;
        root = OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
    }

    [Fact]
    public void ExcludedSubtreesNeverConsumeWatchBudget()
    {
        Directory.CreateDirectory(Path.Combine(root, "src"));
        for (int i = 0; i < 40; i++)
            Directory.CreateDirectory(Path.Combine(root, "node_modules", "package" + i));
        Directory.CreateDirectory(Path.Combine(root, ".git", "objects"));
        using var monitor = new ProjectFileMonitor(root, new(directoryBudget: 2));
        var baseline = monitor.Refresh();
        Assert.True(baseline.Complete);
        Assert.Equal(WatchCoverage.NativeHints, baseline.Coverage);
        Assert.Equal(2, baseline.WatchCount);
        File.WriteAllText(Path.Combine(root, "node_modules", "secret"), "never captured");
        File.WriteAllText(Path.Combine(root, "src", "a.cs"), "hello");
        var delta = monitor.Refresh();
        Assert.Equal(new FileActivity("src/a.cs", FileChangeKind.Created), Assert.Single(delta.Activities));
        Assert.Equal(2, monitor.WatchCount);
    }

    [Fact]
    public async Task RealNativeHintsAndReconciliationDetectCreateModifyRenameDelete()
    {
        using var monitor = new ProjectFileMonitor(root);
        Assert.True(monitor.Refresh().Complete);
        var a = Path.Combine(root, "a.txt");
        File.WriteAllText(a, "first");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!monitor.NeedsRefresh)
            await Task.Delay(20, cts.Token);
        Assert.Equal(new FileActivity("a.txt", FileChangeKind.Created), Assert.Single(monitor.Refresh().Activities));
        File.AppendAllText(a, "second");
        Assert.Equal(new FileActivity("a.txt", FileChangeKind.Modified), Assert.Single(monitor.Refresh().Activities));
        File.Move(a, Path.Combine(root, "b.txt"));
        Assert.Equal(new[] { new FileActivity("a.txt", FileChangeKind.Deleted), new FileActivity("b.txt", FileChangeKind.Created) }, monitor.Refresh().Activities);
        File.Delete(Path.Combine(root, "b.txt"));
        Assert.Equal(new FileActivity("b.txt", FileChangeKind.Deleted), Assert.Single(monitor.Refresh().Activities));
    }

    [Fact]
    public void IncompleteBudgetScanNeverPublishesFalseDeletionAndRecovers()
    {
        using var monitor = new ProjectFileMonitor(root, new(directoryBudget: 2));
        File.WriteAllText(Path.Combine(root, "original"), "existing");
        Assert.True(monitor.Refresh().Complete);
        Directory.CreateDirectory(Path.Combine(root, "one"));
        Directory.CreateDirectory(Path.Combine(root, "two"));
        File.Delete(Path.Combine(root, "original"));
        var failure = monitor.Refresh();
        Assert.False(failure.Complete);
        Assert.Empty(failure.Activities);
        Assert.Equal(0, failure.WatchCount);
        Directory.Delete(Path.Combine(root, "two"));
        var recovered = monitor.Refresh();
        Assert.True(recovered.Complete);
        Assert.True(recovered.OverflowRecovery);
        Assert.Equal(new FileActivity("original", FileChangeKind.Deleted), Assert.Single(recovered.Activities));
    }

    [Fact]
    public void OverflowRebuildsWatchesAndReconcilesMissingHints()
    {
        using var monitor = new ProjectFileMonitor(root);
        Assert.True(monitor.Refresh().Complete);
        Directory.CreateDirectory(Path.Combine(root, "new"));
        File.WriteAllText(Path.Combine(root, "new", "item"), "value");
        monitor.ReportOverflow();
        var result = monitor.Refresh();
        Assert.True(result.Complete);
        Assert.True(result.OverflowRecovery);
        Assert.Equal(2, result.WatchCount);
        Assert.Equal(new FileActivity("new/item", FileChangeKind.Created), Assert.Single(result.Activities));
    }

    [Fact]
    public void LinkedDirectoryNeverRegisteredOrEnumerated()
    {
        var outside = Directory.CreateTempSubdirectory("ara-outside-").FullName;
        var link = Path.Combine(root, "alias");
        try
        {
            File.WriteAllText(Path.Combine(outside, "external"), "not authorized");
            if (OperatingSystem.IsWindows())
            {
                using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{outside}\"") { UseShellExecute = false })!;
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }
            else
                Directory.CreateSymbolicLink(link, outside);
            using var monitor = new ProjectFileMonitor(root);
            var result = monitor.Refresh();
            Assert.True(result.Complete);
            Assert.Equal(1, result.WatchCount);
            File.AppendAllText(Path.Combine(outside, "external"), "changed");
            Assert.Empty(monitor.Refresh().Activities);
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(outside, true);
        }
    }


    [Fact]
    public async Task LoopRetriesExactPendingBatchBeforeNewSnapshot()
    {
        using var monitor = new ProjectFileMonitor(root);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loop = new MonitorLoop(monitor);
        WatchRefresh? pending = null;
        int deliveries = 0;
        var observed = new List<FileActivity>();
        try
        {
            await loop.RunAsync((batch, ct) =>
            {
                deliveries++;
                if (deliveries == 1)
                {
                    Assert.True(batch.Complete);
                    File.WriteAllText(Path.Combine(root, "one"), "one");
                    return ValueTask.FromResult(true);
                }
                if (deliveries == 2)
                {
                    Assert.Equal(new FileActivity("one", FileChangeKind.Created), Assert.Single(batch.Activities));
                    pending = batch;
                    File.WriteAllText(Path.Combine(root, "two"), "two");
                    return ValueTask.FromResult(false);
                }
                if (deliveries == 3)
                {
                    Assert.Same(pending, batch);
                    observed.AddRange(batch.Activities);
                    return ValueTask.FromResult(true);
                }
                if (batch.Activities.Count != 0)
                {
                    observed.AddRange(batch.Activities);
                    cancel.Cancel();
                }
                return ValueTask.FromResult(true);
            }, TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(100), cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Assert.Equal(new[] { new FileActivity("one", FileChangeKind.Created), new FileActivity("two", FileChangeKind.Created) }, observed);
    }

    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void ReplacingAuthorizedRootFailsClosedInsteadOfPublishingNewTree()
    {
        Assert.True(OperatingSystem.IsLinux());
        var watched = Path.Combine(root, "watched");
        var moved = Path.Combine(root, "moved");
        Directory.CreateDirectory(watched);
        File.WriteAllText(Path.Combine(watched, "old"), "old");
        using var monitor = new ProjectFileMonitor(watched);
        Assert.True(monitor.Refresh().Complete);
        Directory.Move(watched, moved);
        Directory.CreateDirectory(watched);
        File.WriteAllText(Path.Combine(watched, "unauthorized"), "replacement");
        var failure = monitor.Refresh();
        Assert.False(failure.Complete);
        Assert.Empty(failure.Activities);
        Assert.Equal(0, failure.WatchCount);
        Directory.Delete(watched, true);
        Directory.Move(moved, watched);
        File.WriteAllText(Path.Combine(watched, "new"), "new");
        var recovered = monitor.Refresh();
        Assert.True(recovered.Complete);
        Assert.True(recovered.OverflowRecovery);
        Assert.Equal(new FileActivity("new", FileChangeKind.Created), Assert.Single(recovered.Activities));
    }

    [Fact]
    public void ReplacingChildDirectoryWithLinkDoesNotObserveOutside()
    {
        var child = Path.Combine(root, "child");
        var outside = Directory.CreateTempSubdirectory("ara-replace-").FullName;
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "old"), "old");
        using var monitor = new ProjectFileMonitor(root);
        Assert.Equal(2, monitor.Refresh().WatchCount);
        try
        {
            Directory.Delete(child, true);
            File.WriteAllText(Path.Combine(outside, "private"), "outside");
            if (OperatingSystem.IsWindows())
            {
                using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{child}\" \"{outside}\"") { UseShellExecute = false })!;
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }
            else
                Directory.CreateSymbolicLink(child, outside);
            var result = monitor.Refresh();
            Assert.True(result.Complete);
            Assert.Equal(1, result.WatchCount);
            Assert.Equal(new FileActivity("child/old", FileChangeKind.Deleted), Assert.Single(result.Activities));
            File.AppendAllText(Path.Combine(outside, "private"), "change");
            Assert.Empty(monitor.Refresh().Activities);
        }
        finally
        {
            if (Directory.Exists(child))
                Directory.Delete(child);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void NativeRootReplacementCannotSilentlyChangeAuthorizedTree()
    {
        var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
        var moved = Path.Combine(root, "moved");
        using var monitor = new ProjectFileMonitor(watched);
        Assert.True(monitor.Refresh().Complete);
        // Windows sharing semantics can prevent rename, or allow it when the
        // handle has only attribute access. Either outcome must preserve identity.
        var error = Record.Exception(() => Directory.Move(watched, moved));
        if (error is not null)
        {
            Assert.True(OperatingSystem.IsWindows());
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.True(monitor.Refresh().Complete);
            return;
        }
        Directory.CreateDirectory(watched);
        File.WriteAllText(Path.Combine(watched, "wrong"), "outside original identity");
        var failure = monitor.Refresh();
        Assert.False(failure.Complete);
        Assert.Empty(failure.Activities);
        Directory.Delete(watched, true);
        Directory.Move(moved, watched);
        Assert.True(monitor.Refresh().Complete);
    }

    public void Dispose() => Directory.Delete(root, true);
}
