namespace AgentRunAtlas.FileSystem;

internal sealed record FileStamp(long Length, long LastWriteTicks, long CreationTicks);
internal sealed record ProjectSnapshot(Dictionary<string, FileStamp> Files, HashSet<string> Directories);

/// <summary>Bounded metadata-only scanner. A failed or truncated scan is never a complete snapshot.
/// Portable enumeration cannot prove containment against concurrent hostile rename/mount mutation;
/// the root and directory topology must be owner-controlled.</summary>
internal sealed class MetadataScanner(string root, WatchPolicy policy, LinuxDirectoryIdentity? native, PlatformRootIdentity? platformRoot, Action<string>? beforeIdentityRecheck = null)
{
    internal static void CheckDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new UnauthorizedAccessException("Directory boundary rejected.");
    }

    internal static void CheckRoot(string root)
    {
        for (var current = new DirectoryInfo(root); current is not null; current = current.Parent)
            CheckDirectory(current.FullName);
    }

    internal ProjectSnapshot Capture()
    {
        CheckRoot(root);
        native?.VerifyRoot(root);
        platformRoot?.Verify(root);
        var files = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(string Full, string Relative, int Depth)>();
        queue.Enqueue((root, "", 0));
        int examined = 0;
        while (queue.TryDequeue(out var item))
        {
            CheckDirectory(item.Full);
            using var directoryGuard = platformRoot is null ? null : new PlatformRootIdentity(item.Full);
            using var pinned = native?.PinDirectory(item.Relative);
            // Identity is only consumed when pinned is non-null; no nullable sentinel is needed.
            var identity = pinned is null ? default : LinuxDirectoryIdentity.Identify(pinned);
            var enumerationPath = pinned is null ? item.Full : LinuxDirectoryIdentity.HandlePath(pinned);
            if (!dirs.Add(item.Relative))
                throw new IOException("Repeated directory.");
            if (dirs.Count > policy.DirectoryBudget)
                throw new IOException("Directory budget exceeded.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(enumerationPath))
            {
                if (++examined > policy.EntryBudget)
                    throw new IOException("Entry budget exceeded.");
                var name = Path.GetFileName(entry);
                if (policy.Excludes(name))
                    continue; // before attributes, enumeration or registration
                var relative = string.IsNullOrEmpty(item.Relative) ? name : item.Relative + "/" + name;
                if (pinned is not null)
                {
                    var metadata = LinuxDirectoryIdentity.ReadEntry(pinned, name);
                    if (metadata.Directory)
                    {
                        if (item.Depth >= policy.MaxDepth || dirs.Count + queue.Count >= policy.DirectoryBudget)
                            throw new IOException("Directory/depth budget exceeded.");
                        queue.Enqueue((Path.Combine(item.Full, name), relative, item.Depth + 1));
                    }
                    else if (metadata.File is { } stamp)
                        files.Add(relative, stamp);
                    continue;
                }
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (item.Depth >= policy.MaxDepth || dirs.Count + queue.Count >= policy.DirectoryBudget)
                        throw new IOException("Directory/depth budget exceeded.");
                    queue.Enqueue((Path.Combine(item.Full, name), relative, item.Depth + 1));
                }
                else
                {
                    // No bytes read, no hashes of file contents, no agent attribution.
                    var info = new FileInfo(entry);
                    files.Add(relative, new(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks));
                }
            }
            beforeIdentityRecheck?.Invoke(item.Relative);
            directoryGuard?.Verify(item.Full);
            if (pinned is not null)
            {
                using var again = native!.PinDirectory(item.Relative);
                if (LinuxDirectoryIdentity.Identify(again) != identity)
                    throw new UnauthorizedAccessException("Directory changed during scan.");
            }
        }
        CheckRoot(root);
        native?.VerifyRoot(root);
        platformRoot?.Verify(root);
        return new(files, dirs);
    }
}
