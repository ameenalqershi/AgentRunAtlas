namespace AgentRunAtlas.FileSystem;

/// <summary>Native nonrecursive watchers are bounded hints, not an authoritative event history.
/// Reconcile periodically even without hints. Failures retain the prior complete snapshot.
/// The owner must control the project directory topology; no file content is read.</summary>
public sealed class ProjectFileMonitor : IDisposable
{
    private readonly string root;
    private readonly WatchPolicy policy;
    private readonly Func<string, FileSystemWatcher> createWatcher;
    private readonly Action<FileSystemWatcher> startWatcher;
    private readonly MetadataScanner scanner;
    private readonly LinuxDirectoryIdentity? native;
    private readonly PlatformRootIdentity? platformRoot;
    private readonly Dictionary<string, Microsoft.Win32.SafeHandles.SafeFileHandle> pins = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.Ordinal);
    private ProjectSnapshot? prior;
    private int dirty = 1, overflow;
    private bool disposed;

    public ProjectFileMonitor(string authorizedRoot, WatchPolicy? policy = null)
        : this(authorizedRoot, policy, static path => new FileSystemWatcher(path), static watcher => watcher.EnableRaisingEvents = true) { }
    internal ProjectFileMonitor(string authorizedRoot, WatchPolicy? policy, Func<string, FileSystemWatcher> createWatcher,
        Action<FileSystemWatcher> startWatcher)
    {
        ArgumentNullException.ThrowIfNull(createWatcher);
        ArgumentNullException.ThrowIfNull(startWatcher);
        this.createWatcher = createWatcher;
        this.startWatcher = startWatcher;
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizedRoot);
        if (!Path.IsPathFullyQualified(authorizedRoot))
            throw new ArgumentException("Absolute owner-approved root required.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(authorizedRoot));
        this.policy = policy ?? new();
        MetadataScanner.CheckRoot(root);
        native = LinuxDirectoryIdentity.Supported ? new(root) : null;
        platformRoot = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? new(root) : null;
        RequireNativeRoot(native is not null, platformRoot is not null);
        scanner = new(root, this.policy, native, platformRoot);
    }

    internal static void RequireNativeRoot(bool linux, bool platform)
    {
        if (!linux && !platform)
            throw new PlatformNotSupportedException("Native root identity required.");
    }

    public bool NeedsRefresh => Volatile.Read(ref dirty) != 0;
    /// <summary>Files of the last complete scan in ordinal path order, or null before one exists.</summary>
    public IReadOnlyList<ObservedFile>? ReadFiles()
    {
        lock (gate)
            return prior?.Files.Select(f => new ObservedFile(f.Key, f.Value.Length,
                // The Linux scanner counts ticks from the Unix epoch; the portable one uses .NET ticks.
                new(f.Value.LastWriteTicks + (native is null ? 0 : DateTime.UnixEpoch.Ticks), TimeSpan.Zero)))
                .OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray();
    }
    public int WatchCount { get { lock (gate) return watchers.Count; } }

    /// <summary>Overflow/errors trigger full reconciliation. No queued filenames or raw events.</summary>
    public void ReportOverflow()
    {
        Interlocked.Exchange(ref overflow, 1);
        Interlocked.Exchange(ref dirty, 1);
    }

    public WatchRefresh Refresh() => RefreshCore(null);

    public DurableWatchRefresh RefreshDurable(FileActivityJournal journal, Guid generation)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (generation == Guid.Empty)
            throw new ArgumentException("Source generation is required.");
        DurableWatchRefresh? receipt = null;
        var refresh = RefreshCore((snapshot, metadata) => receipt = journal.ReconcileSnapshot(generation, root + "\n" + (native?.RootIdentity ?? platformRoot!.Identity) + "\n" + policy.NamespaceIdentity, snapshot, metadata));
        return receipt ?? new DurableWatchRefresh(null, 0, false, refresh.Coverage, refresh.WatchCount, true, 0);
    }

    private WatchRefresh RefreshCore(Action<ProjectSnapshot, WatchRefresh>? persist)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Interlocked.Exchange(ref dirty, 0);
            var recovering = Interlocked.Exchange(ref overflow, 0) != 0;
            ProjectSnapshot next;
            try
            { next = scanner.Capture(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ClearWatchers();
                ReportOverflow();
                return new(false, WatchCoverage.PollingOnly, 0, recovering, []);
            }
            if (recovering || native is not null)
                ClearWatchers();
            bool nativeHints = next.Directories.Count <= policy.WatcherBudget;
            if (!nativeHints)
                ClearWatchers();
            else
                try
                {
                    foreach (var key in watchers.Keys.Where(x => !next.Directories.Contains(x)).ToArray())
                    { watchers[key].Dispose(); watchers.Remove(key); if (pins.Remove(key, out var pin)) pin.Dispose(); }
                    foreach (var relative in next.Directories.OrderBy(x => x, StringComparer.Ordinal))
                    {
                        if (watchers.ContainsKey(relative))
                            continue;
                        if (watchers.Count >= policy.DirectoryBudget)
                            throw new IOException("Watch budget exceeded.");
                        var full = relative.Length == 0 ? root : Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                        MetadataScanner.CheckRoot(full);
                        var pinned = native?.PinDirectory(relative);
                        FileSystemWatcher watcher;
                        try
                        { watcher = createWatcher(pinned is null ? full : LinuxDirectoryIdentity.HandlePath(pinned)); }
                        catch { pinned?.Dispose(); throw; }
                        try
                        {
                            watcher.IncludeSubdirectories = false;
                            watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
                            watcher.InternalBufferSize = 8192;
                            watcher.Created += Hint;
                            watcher.Changed += Hint;
                            watcher.Deleted += Hint;
                            watcher.Renamed += RenameHint;
                            watcher.Error += ErrorHint;
                            startWatcher(watcher);
                            watchers.Add(relative, watcher);
                            if (pinned is not null)
                                pins.Add(relative, pinned);
                        }
                        catch { watcher.Dispose(); pinned?.Dispose(); throw; }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
                {
                    ClearWatchers();
                    nativeHints = false;
                    Interlocked.Exchange(ref dirty, 1);
                }
            // Re-scan after installing hints. A topology change during registration
            // invalidates this attempt; do not report an incomplete delta.
            try
            {
                var check = scanner.Capture();
                if (!next.Directories.SetEquals(check.Directories))
                {
                    ClearWatchers();
                    ReportOverflow();
                    return new(false, WatchCoverage.PollingOnly, 0, recovering, []);
                }
                next = check;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ClearWatchers();
                ReportOverflow();
                return new(false, WatchCoverage.PollingOnly, 0, recovering, []);
            }
            var activities = new List<FileActivity>();
            if (prior is not null)
            {
                foreach (var (path, stamp) in next.Files)
                    if (!prior.Files.TryGetValue(path, out var old))
                        activities.Add(new(path, FileChangeKind.Created));
                    else if (old != stamp)
                        activities.Add(new(path, FileChangeKind.Modified));
                foreach (var path in prior.Files.Keys)
                    if (!next.Files.ContainsKey(path))
                        activities.Add(new(path, FileChangeKind.Deleted));
            }
            var refresh = new WatchRefresh(true, nativeHints ? WatchCoverage.NativeHints : WatchCoverage.PollingOnly, watchers.Count, recovering,
                Array.AsReadOnly(activities.OrderBy(x => x.RelativePath, StringComparer.Ordinal).ToArray()))
            { ObservationGap = prior is null };
            if (persist is not null)
            {
                try
                { persist(next, refresh); }
                catch { ReportOverflow(); throw; }
            }
            prior = next;
            return refresh;
        }
    }
    private void Hint(object sender, FileSystemEventArgs args) => Interlocked.Exchange(ref dirty, 1);
    private void RenameHint(object sender, RenamedEventArgs args) => Interlocked.Exchange(ref dirty, 1);
    private void ErrorHint(object sender, ErrorEventArgs args) => ReportOverflow();
    private void ClearWatchers()
    {
        foreach (var watcher in watchers.Values)
            watcher.Dispose();
        watchers.Clear();
        foreach (var pin in pins.Values)
            pin.Dispose();
        pins.Clear();
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            ClearWatchers();
            native?.Dispose();
            platformRoot?.Dispose();
        }
    }
}
