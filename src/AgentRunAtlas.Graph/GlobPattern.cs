namespace AgentRunAtlas.Graph;

/// <summary>Portable lexical glob over slash-separated relative paths: <c>*</c> and <c>?</c> stay in
/// one segment and <c>**</c> crosses segments. A pattern without wildcards also covers the directory
/// it names. Matching is iterative, so a hostile pattern cannot cause exponential work.</summary>
public sealed class GlobPattern
{
    private readonly string[] segments;
    public string Source { get; }
    /// <summary>Literal characters. A higher value is a more specific claim.</summary>
    public int Specificity { get; }

    public GlobPattern(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (pattern.Length > 1024)
            throw new ArgumentException("Pattern is too long.", nameof(pattern));
        Source = pattern;
        var text = pattern.Trim().Replace('\\', '/').TrimStart('/');
        if (text.StartsWith("./", StringComparison.Ordinal))
            text = text[2..];
        if (text.EndsWith('/'))
            text += "**";
        else if (!text.Contains('*') && !text.Contains('?'))
            text += "/**";
        segments = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is 0 or > 64 || segments.Any(s => s is "." or ".."))
            throw new ArgumentException("Pattern must stay inside the project.", nameof(pattern));
        Specificity = text.Count(c => c is not ('*' or '?'));
    }

    public bool IsMatch(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int p = 0, s = 0, star = -1, mark = 0;
        while (p < parts.Length)
        {
            if (s < segments.Length && segments[s] == "**")
            {
                star = s++;
                mark = p;
            }
            else if (s < segments.Length && Segment(segments[s], parts[p]))
            {
                s++;
                p++;
            }
            else if (star >= 0)
            {
                s = star + 1;
                p = ++mark;
            }
            else
                return false;
        }
        while (s < segments.Length && segments[s] == "**")
            s++;
        return s == segments.Length;
    }

    private static bool Segment(string pattern, string text)
    {
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]) && pattern[p] != '*')
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
                return false;
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }
}
