using System.Globalization;
using System.Text;

namespace AgentRunAtlas.Git;

public enum GitChangeKind { Added, Deleted, Modified, Renamed }
/// <param name="OldBlob">Null for an added file.</param>
public sealed record GitFileChange(GitChangeKind Kind, string Path, string? OldPath, string? OldBlob, string? NewBlob);
public sealed record GitComparison(string Base, string Head, IReadOnlyList<GitFileChange> Files, bool Truncated);
public sealed record GitTreeFile(string Path, string Blob, long Size);

/// <summary>Comparison of two committed trees. Only Git's object database is read: no file of the
/// working tree is opened, and no text conversion, external diff or hook can run.</summary>
public sealed partial class ReadOnlyGit
{
    private const int MaxChangedFiles = 5000, MaxBatch = 16 * 1024 * 1024;

    /// <summary>Common ancestor of two commits, or null when they share none.</summary>
    public Task<string?> MergeBaseAsync(string root, string first, string second, CancellationToken cancellationToken = default) => WithBudget(root, [first, second], async (r, ct) =>
    {
        var (code, text) = await Execute(r, ["merge-base", first, second], ct);
        var sha = text.Split('\n')[0].TrimEnd('\r');
        return code == 1 ? null : code == 0 && ValidSha(sha) ? sha : throw new GitDiscoveryException("Cannot compare these commits.");
    }, cancellationToken);

    public Task<GitComparison> CompareAsync(string root, string @base, string head, CancellationToken cancellationToken = default) => WithBudget(root, [@base, head], async (r, ct) =>
    {
        var raw = await Run(r, ["diff-tree", "-r", "-z", "--raw", "-M", "--no-commit-id", "--no-ext-diff", "--no-textconv", "--full-index", @base, head], ct);
        var fields = raw.Split('\0');
        var files = new List<GitFileChange>();
        bool truncated = false;
        for (int i = 0; i < fields.Length && fields[i].Length != 0;)
        {
            var parts = fields[i++].Split(' ');
            if (parts.Length != 5 || parts[0].Length != 7 || parts[0][0] != ':' || !ValidSha(parts[2]) || !ValidSha(parts[3]) || i >= fields.Length)
                throw new GitDiscoveryException("Invalid change metadata.");
            var path = fields[i++];
            string? old = null;
            if (parts[4][0] is 'R' or 'C')
                (old, path) = (path, i < fields.Length ? fields[i++] : throw new GitDiscoveryException("Invalid change metadata."));
            // Links and submodules have no source text to compare.
            if (parts[0][1..] is "120000" or "160000" || parts[1] is "120000" or "160000")
                continue;
            if (files.Count == MaxChangedFiles)
            {
                truncated = true;
                break;
            }
            files.Add(new(parts[4][0] switch { 'A' or 'C' => GitChangeKind.Added, 'D' => GitChangeKind.Deleted, 'R' => GitChangeKind.Renamed, 'M' or 'T' => GitChangeKind.Modified, _ => throw new GitDiscoveryException("Invalid change metadata.") },
                path, parts[4][0] == 'R' ? old : null, parts[4][0] is 'A' or 'C' ? null : parts[2], parts[4][0] == 'D' ? null : parts[3]));
        }
        return new GitComparison(@base, head, files.AsReadOnly(), truncated);
    }, cancellationToken);

    public Task<IReadOnlyList<GitTreeFile>> ListFilesAsync(string root, string commit, CancellationToken cancellationToken = default) => WithBudget<IReadOnlyList<GitTreeFile>>(root, [commit], async (r, ct) =>
    {
        var files = new List<GitTreeFile>();
        foreach (var line in (await Run(r, ["ls-tree", "-r", "-z", "-l", "--full-tree", commit], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var parts = tab < 0 ? [] : line[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4 || !ValidSha(parts[2]))
                throw new GitDiscoveryException("Invalid tree metadata.");
            if (parts[1] == "blob" && parts[0] != "120000" && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                files.Add(new(line[(tab + 1)..], parts[2], size));
        }
        return files.AsReadOnly();
    }, cancellationToken);

    /// <summary>Text of blobs by identifier. A blob that is missing, larger than the limit or not UTF-8
    /// text is left out.</summary>
    public Task<IReadOnlyDictionary<string, string>> ReadTextAsync(string root, IReadOnlyCollection<string> blobs, int maxBytes = 512 * 1024, CancellationToken cancellationToken = default) =>
        WithBudget<IReadOnlyDictionary<string, string>>(root, blobs, async (r, ct) =>
        {
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (blobs.Count == 0)
                return texts;
            var sizes = (await ExecuteBytes(r, ["cat-file", "--batch-check=%(objectname) %(objecttype) %(objectsize)"], ct, string.Join('\n', blobs.Distinct(StringComparer.Ordinal)) + "\n", MaxOutput)).Output;
            var wanted = new List<(string Blob, int Size)>();
            long total = 0;
            foreach (var line in Encoding.ASCII.GetString(sizes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (line.Split(' ') is [var blob, "blob", var size] && int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes <= maxBytes && total + bytes + 128 <= MaxBatch)
                {
                    wanted.Add((blob, bytes));
                    total += bytes + 128;
                }
            if (wanted.Count == 0)
                return texts;
            var (code, output) = await ExecuteBytes(r, ["cat-file", "--batch"], ct, string.Join('\n', wanted.Select(w => w.Blob)) + "\n", MaxBatch);
            if (code != 0)
                throw new GitDiscoveryException("Objects unavailable.");
            int offset = 0;
            var decoder = new UTF8Encoding(false, true);
            foreach (var (blob, size) in wanted)
            {
                var end = Array.IndexOf(output, (byte)'\n', offset);
                if (end < 0 || Encoding.ASCII.GetString(output, offset, end - offset) != $"{blob} blob {size}" || end + 1 + size >= output.Length)
                    throw new GitDiscoveryException("Invalid object stream.");
                var content = output.AsSpan(end + 1, size);
                offset = end + 1 + size + 1;
                if (content.Contains((byte)0))
                    continue;
                try
                { texts[blob] = decoder.GetString(content); }
                catch (DecoderFallbackException) { }
            }
            return texts;
        }, cancellationToken);

    private async Task<T> WithBudget<T>(string authorizedRoot, IEnumerable<string> objects, Func<string, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        // Object names reach the command line, so nothing but a complete identifier is accepted.
        if (!Path.IsPathFullyQualified(authorizedRoot) || objects.Any(o => !ValidSha(o)))
            throw new ArgumentException("Approved root and complete object identifiers required.");
        var root = ApprovedRoot(authorizedRoot);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(deadline);
        // Wait for a running observation instead of failing: this is an explicit request from a person.
        try
        { await slots.WaitAsync(budget.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new GitDiscoveryException("Git observation deadline exceeded."); }
        try
        { return await read(root, budget.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new GitDiscoveryException("Git observation deadline exceeded."); }
        finally { slots.Release(); }
    }
}
