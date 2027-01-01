namespace AgentRunAtlas.Security;

/// <summary>Conservative lexical and existing-entry preflight; NOT an authorization to open a file.
/// The trusted caller must pin the root and use handle-relative no-follow opening plus identity
/// verification. A mutable directory can change between this check and any subsequent open.</summary>
public static class SourcePathPreflight
{
    public static bool IsCandidate(string trustedRoot, string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath) || relativePath.Length > 4096 ||
            !Path.IsPathFullyQualified(trustedRoot))
            return false;
        var segments = relativePath.Split('/');
        if (segments.Length > 128 || segments.Any(InvalidSegment))
            return false;
        try
        {
            var current = Path.GetFullPath(trustedRoot);
            var rootAttributes = File.GetAttributes(current);
            if ((rootAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return false;
            for (var i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (isDirectory != (i < segments.Length - 1))
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool InvalidSegment(string s)
        => s.Length is 0 or > 255 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ') ||
           s.Any(c => char.IsControl(c) || c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*') ||
           IsDeviceName(s);

    private static bool IsDeviceName(string s)
    {
        var stem = s.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
               (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³'));
    }
}
