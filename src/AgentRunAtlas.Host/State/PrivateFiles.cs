using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentRunAtlas.Host.State;

/// <summary>Owner-only files. Unix modes are set when a file is created, before content is written.
/// On Windows the per-user profile directory supplies the access control list.</summary>
public static class PrivateFiles
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, mode);
        if (File.GetUnixFileMode(path) != mode)
            File.SetUnixFileMode(path, mode);
    }

    public static FileStreamOptions Options(FileMode mode, FileAccess access, FileShare share = FileShare.None)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share, Options = FileOptions.WriteThrough };
        if (!OperatingSystem.IsWindows() && mode is FileMode.CreateNew or FileMode.OpenOrCreate or FileMode.Create)
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    /// <summary>Creates an empty owner-only file when none exists. SQLite keeps the mode for the
    /// database and gives the same mode to its write-ahead files.</summary>
    public static string Reserve(string path)
    {
        try
        {
            using var stream = new FileStream(path, Options(FileMode.CreateNew, FileAccess.Write));
        }
        catch (IOException) when (File.Exists(path)) { }
        return path;
    }

    /// <summary>Replaces a file in one step, so a crash leaves the old or the new content.</summary>
    public static void WriteAtomic(string path, ReadOnlySpan<byte> content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, Options(FileMode.CreateNew, FileAccess.Write)))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static void WriteJson<T>(string path, T value) => WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(value, Json));

    public static T? ReadJson<T>(string path, int maxBytes = 4 * 1024 * 1024) where T : class
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maxBytes)
                throw new InvalidDataException("State file exceeds its budget.");
            return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException("State file is empty.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidDataException("State file is not valid.", ex); }
    }
}
