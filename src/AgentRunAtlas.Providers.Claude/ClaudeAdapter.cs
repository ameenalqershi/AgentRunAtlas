using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security.Redaction;

namespace AgentRunAtlas.Providers.Claude;

public enum RowStatus { Accepted, Ignored, Duplicate, Rejected, Capacity }
public enum ClaudeEffectKind { TurnStarted, TurnEnded, Interrupted, AuthenticationFailed, ToolStarted, ToolCompleted, ToolFailed, ToolAbandoned, SubagentStarted, SubagentDetached, SubagentEnded, TaskReported, TaskSnapshot, SubagentUnknown, ScopeUnavailable, ToolUnknown, SourceGap }
public enum ClaudeTaskStatus { Pending, InProgress, Completed, Deleted }
/// <param name="Tool">Name from the public tool vocabulary, never a custom or server name.</param>
/// <param name="Paths">Keyed identities of files the tool intends to change, never raw paths.</param>
public sealed record ClaudeEffect(AtlasId Id, ClaudeEffectKind Kind, DateTimeOffset? At, AtlasId? CallId = null,
    AtlasId? TaskId = null, ClaudeTaskStatus? TaskStatus = null, string? Tool = null, IReadOnlyList<AtlasId>? Paths = null);
public sealed record ClaudeRowResult(RowStatus Status, IReadOnlyList<ClaudeEffect> Effects, string? Diagnostic = null);

/// <summary>One authorized transcript/session. Effects are reported metadata, not verified
/// actions. No prompt, tool argument, output, cwd, raw identifier or task title escapes.
/// Record-level multi-effect integration with the durable reader is a separate contract.</summary>
public sealed partial class ClaudeAdapter : IDisposable
{
    public const int MaxRowBytes = 1024 * 1024, MaxBlocks = 128, MaxPending = 256, MaxSeen = 4096;
    private readonly SessionKey session;
    private readonly AtlasId source;
    private readonly Guid providerSession;
    private readonly string root;
    private readonly byte[] key;
    private readonly ProjectPathIdentity paths;
    private readonly object gate = new();
    private readonly Dictionary<AtlasId, Pending> pending = [];
    private readonly RecentIds seen = new(MaxSeen), knownCalls = new(MaxSeen);
    private readonly HashSet<AtlasId> detached = [];
    private bool disposed, turnActive;
    private sealed record Pending(bool Subagent, TaskTool Task, AtlasId? ProposedTask, bool PartialTodo);
    private enum TaskTool { None, Create, Update, Get, List, Todo }
    public ClaudeAdapter(SessionKey session, AtlasId source, Guid providerSession, string approvedRoot, ReadOnlySpan<byte> ownerKey)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(source);
        if (session.Provider != AgentProvider.ClaudeCode || providerSession == Guid.Empty || ownerKey.Length != 32 || !Path.IsPathFullyQualified(approvedRoot))
            throw new ArgumentException("Authorized Claude source required.");
        this.session = session;
        this.source = source;
        this.providerSession = providerSession;
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedRoot));
        key = HMACSHA256.HashData(ownerKey, "atlas-claude-effects-v1"u8);
        paths = new(ownerKey, session.DeviceId, session.ProjectId, root);
    }

    public ClaudeRowResult Read(ReadOnlyMemory<byte> utf8)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (utf8.Length > MaxRowBytes)
                return Result(RowStatus.Rejected, "row-limit");
            try
            {
                _ = new UTF8Encoding(false, true).GetCharCount(utf8.Span);
                using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 24 });
                var row = doc.RootElement;
                if (row.ValueKind != JsonValueKind.Object || !UniqueProperties(row))
                    return Result(RowStatus.Rejected, "invalid-schema");
                // Native transcripts interleave bookkeeping rows (attachments, prompts queues, file
                // snapshots, titles) that omit sessionId, uuid or cwd. They carry no lifecycle
                // evidence, so they must not be reported as a gap or as a departure from scope.
                if (Text(row, "type") is { } rowType && rowType is not ("assistant" or "user" or "system") &&
                    Text(row, "error") is null && Text(row, "apiError") is null)
                    return Result(RowStatus.Ignored, "unsupported-row");
                if (!Guid.TryParseExact(Text(row, "sessionId"), "D", out var sid) || sid != providerSession)
                    return Result(RowStatus.Rejected, "session-scope");
                bool inScope = InScope(Text(row, "cwd"));
                // Do not interpret any out-of-scope content; only invalidate a previous
                // observation of activity when the same provider session leaves our scope.
                if (!inScope && !turnActive && pending.Count == 0 && detached.Count == 0)
                    return Result(RowStatus.Ignored, "cwd-scope");
                if (Flag(row, "isSidechain") || Flag(row, "isMeta") || Flag(row, "isCompactSummary"))
                    return Result(RowStatus.Ignored, "auxiliary-row");
                if (!Guid.TryParseExact(Text(row, "uuid"), "D", out var rawId) || rawId == Guid.Empty)
                    return Result(RowStatus.Rejected, "missing-record-id");
                var rowId = Id("row", rawId.ToString("D"));
                if (seen.Contains(rowId))
                    return Result(RowStatus.Duplicate);
                DateTimeOffset? at = null;
                var timestamp = Text(row, "timestamp");
                if (timestamp is not null && DateTimeOffset.TryParseExact(timestamp,
                    ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    && parsed != default && (timestamp.EndsWith('Z') || timestamp.Length >= 6 && timestamp[^6] is '+' or '-'))
                    at = parsed.ToUniversalTime();
                var effects = new List<ClaudeEffect>();
                var next = new Dictionary<AtlasId, Pending>(pending);
                var newCalls = new HashSet<AtlasId>();
                var nextDetached = new HashSet<AtlasId>(detached);
                bool active = turnActive;
                void Emit(ClaudeEffectKind kind, AtlasId? call = null, AtlasId? task = null, ClaudeTaskStatus? status = null,
                    string? tool = null, IReadOnlyList<AtlasId>? changed = null)
                    => effects.Add(new(Id("effect", rowId.ToString() + "|" + effects.Count.ToString(CultureInfo.InvariantCulture)),
                        kind, at, call, task, status, tool, changed));
                void End(ClaudeEffectKind kind)
                {
                    foreach (var call in next.Keys.OrderBy(x => x.ToString(), StringComparer.Ordinal))
                        Emit(ClaudeEffectKind.ToolAbandoned, call);
                    next.Clear();
                    active = false;
                    Emit(kind);
                }
                // One response spans several rows that repeat end_turn, and turn_duration follows
                // them. Only the first boundary ends the turn; the rest add no evidence.
                void EndTurn()
                {
                    if (active || next.Count != 0)
                        End(ClaudeEffectKind.TurnEnded);
                }

                var type = Text(row, "type");
                var message = Property(row, "message");
                var content = Property(message, "content");
                if (!inScope)
                {
                    // No timestamp from the foreign row is included in this invalidation.
                    at = null;
                    foreach (var call in nextDetached.OrderBy(x => x.ToString(), StringComparer.Ordinal))
                        Emit(ClaudeEffectKind.SubagentUnknown, call);
                    nextDetached.Clear();
                    End(ClaudeEffectKind.ScopeUnavailable);
                }
                else if (Text(row, "error") == "authentication_failed" || Text(row, "apiError") == "authentication_failed")
                    End(ClaudeEffectKind.AuthenticationFailed);
                else if (type == "system" && Text(row, "subtype") == "turn_duration")
                    EndTurn();
                else if (type == "assistant" || type == "user")
                {
                    if (content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > MaxBlocks)
                        return Result(RowStatus.Rejected, "block-limit");
                    var blocks = content.ValueKind == JsonValueKind.Array ? content.EnumerateArray().ToArray() : [];
                    if (blocks.Any(b => b.ValueKind != JsonValueKind.Object))
                        return Result(RowStatus.Rejected, "invalid-block");
                    if (type == "assistant")
                    {
                        foreach (var block in blocks)
                        {
                            if (Text(block, "type") != "tool_use")
                                continue;
                            var rawCall = Text(block, "id");
                            var tool = Text(block, "name");
                            if (!ValidId(rawCall) || !ValidId(tool))
                                return Result(RowStatus.Rejected, "invalid-tool");
                            var call = Id("call", rawCall!);
                            if (knownCalls.Contains(call) || !newCalls.Add(call))
                                continue;
                            if (next.Count >= MaxPending)
                                return Result(RowStatus.Capacity, "pending-limit");
                            bool sub = tool is "Agent" or "Task";
                            var taskTool = tool switch
                            {
                                "TaskCreate" => TaskTool.Create,
                                "TaskUpdate" => TaskTool.Update,
                                "TaskGet" => TaskTool.Get,
                                "TaskList" => TaskTool.List,
                                "TodoWrite" => TaskTool.Todo,
                                _ => TaskTool.None
                            };
                            var proposed = TaskIdText(Property(block, "input"), "taskId");
                            next.Add(call, new(sub, taskTool, ValidId(proposed) ? Id("task", proposed!) : null, Flag(Property(block, "input"), "merge")));
                            active = true;
                            var label = ToolVocabulary.Normalize(tool);
                            Emit(ClaudeEffectKind.ToolStarted, call, tool: label, changed: ChangedPaths(label, block, Text(row, "cwd")));
                            if (sub)
                                Emit(ClaudeEffectKind.SubagentStarted, call, tool: label);
                        }
                        if (Text(message, "stop_reason") == "end_turn")
                            EndTurn();
                    }
                    else
                    {
                        var results = blocks.Where(b => Text(b, "type") == "tool_result").ToArray();
                        if (results.Length == 0)
                        {
                            // Text inspected only for exact provider control marker; never emitted.
                            var text = content.ValueKind == JsonValueKind.String ? content.GetString() :
                                blocks.Length == 1 ? Text(blocks[0], "text") : null;
                            if (text?.StartsWith("[Request interrupted by user", StringComparison.Ordinal) == true)
                                End(ClaudeEffectKind.Interrupted);
                            else if (text?.StartsWith("<local-command-", StringComparison.Ordinal) == true ||
                                text?.StartsWith("<command-name>", StringComparison.Ordinal) == true ||
                                text?.StartsWith("<command-message>", StringComparison.Ordinal) == true)
                            { }
                            else if (text?.StartsWith("<task-notification", StringComparison.Ordinal) == true)
                            {
                                var notified = NotificationCall(text);
                                if (notified is not null)
                                {
                                    var call = Id("call", notified);
                                    if (nextDetached.Remove(call))
                                        Emit(ClaudeEffectKind.SubagentEnded, call);
                                }
                            }
                            else if (content.ValueKind is JsonValueKind.String or JsonValueKind.Array)
                            { active = true; Emit(ClaudeEffectKind.TurnStarted); }
                        }
                        foreach (var block in results)
                        {
                            var rawCall = Text(block, "tool_use_id");
                            if (!ValidId(rawCall))
                                return Result(RowStatus.Rejected, "invalid-result");
                            var call = Id("call", rawCall!);
                            if (!next.Remove(call, out var prior))
                                continue;
                            var result = results.Length == 1 ? Property(row, "toolUseResult") : default;
                            using var wrapped = result.ValueKind == JsonValueKind.Object ? null : ReadWrapped(block);
                            if (wrapped is not null)
                                result = wrapped.RootElement;
                            if (result.ValueKind == JsonValueKind.Object && !UniqueProperties(result))
                                return Result(RowStatus.Rejected, "invalid-result");
                            bool error = Flag(block, "is_error") || Flag(result, "is_error") || Flag(result, "isError") ||
                                Property(result, "success").ValueKind == JsonValueKind.False || HasError(result);
                            Emit(error ? ClaudeEffectKind.ToolFailed : ClaudeEffectKind.ToolCompleted, call);
                            if (prior.Subagent)
                            {
                                var status = Text(result, "status");
                                if (!error && status is "async_launched" or "teammate_spawned")
                                {
                                    if (nextDetached.Count >= MaxPending)
                                        return Result(RowStatus.Capacity, "detached-limit");
                                    nextDetached.Add(call);
                                    Emit(ClaudeEffectKind.SubagentDetached, call);
                                }
                                else if (error || status is "completed" or "failed" or "killed")
                                    Emit(ClaudeEffectKind.SubagentEnded, call);
                                else
                                    Emit(ClaudeEffectKind.SubagentUnknown, call);
                            }
                            if (prior.Task != TaskTool.None && !error)
                            {
                                // Parse only bounded recognized acknowledgements; never persist proposal text.
                                var report = ReadTaskResult(prior, result);
                                if (report is not null)
                                {
                                    if (report.Value.Snapshot)
                                        Emit(ClaudeEffectKind.TaskSnapshot, call);
                                    foreach (var item in report.Value.Items)
                                        Emit(ClaudeEffectKind.TaskReported, call, item.Id, item.Status);
                                }
                            }
                        }
                    }
                }
                else
                    return Result(RowStatus.Ignored, "unsupported-row");
                pending.Clear();
                foreach (var item in next)
                    pending.Add(item.Key, item.Value);
                seen.Add(rowId);
                detached.Clear();
                detached.UnionWith(nextDetached);
                foreach (var call in newCalls)
                    knownCalls.Add(call, id => pending.ContainsKey(id) || detached.Contains(id));
                turnActive = active;
                return new(RowStatus.Accepted, effects.AsReadOnly(), inScope ? null : "cwd-scope");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
            { return Result(RowStatus.Rejected, "invalid-json"); }
        }
    }
    private AtlasId[]? ChangedPaths(string? tool, JsonElement block, string? workingDirectory)
    {
        if (!ToolVocabulary.WritesFiles(tool))
            return null;
        var input = Property(block, "input");
        var id = paths.Identify(Text(input, "file_path") ?? Text(input, "notebook_path"), workingDirectory);
        return id is null ? null : [id];
    }
    private readonly record struct ReportedTask(AtlasId Id, ClaudeTaskStatus Status);
    private static JsonDocument? ReadWrapped(JsonElement block)
    {
        var content = Property(block, "content");
        string? text = content.ValueKind == JsonValueKind.String ? content.GetString() :
            content.ValueKind == JsonValueKind.Array && content.GetArrayLength() == 1 && Text(content[0], "type") == "text"
            ? Text(content[0], "text") : null;
        if (text is null || text.Length > 16384)
            return null;
        try
        { return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 12 }); }
        catch (JsonException) { return null; }
    }
    private (bool Snapshot, List<ReportedTask> Items)? ReadTaskResult(Pending prior, JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !UniqueProperties(result) || Flag(result, "is_error") ||
            Flag(result, "isError") || Property(result, "success").ValueKind == JsonValueKind.False || HasError(result))
            return null;
        var items = new List<ReportedTask>();
        if (prior.Task is TaskTool.List or TaskTool.Todo)
        {
            var array = Property(result, prior.Task == TaskTool.List ? "tasks" : "newTodos");
            // A partial TodoWrite must not replace the complete known task set.
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 100 || Flag(result, "merge") || prior.PartialTodo)
                return null;
            var ids = new HashSet<AtlasId>();
            foreach (var item in array.EnumerateArray())
            {
                var id = TaskIdText(item, "id");
                var status = TaskStatus(item);
                if (!ValidId(id) || status is null || status == ClaudeTaskStatus.Deleted)
                    return null;
                var opaque = Id("task", id!);
                if (!ids.Add(opaque))
                    return null;
                items.Add(new(opaque, status.Value));
            }
            return (true, items);
        }
        var task = Property(result, "task");
        string? raw = TaskIdText(task, "id");
        var state = TaskStatus(task);
        if (prior.Task == TaskTool.Update && task.ValueKind != JsonValueKind.Object && Flag(result, "success"))
        {
            raw = TaskIdText(result, "taskId");
            state = ParseStatus(Text(Property(result, "statusChange"), "to"));
        }
        if (!ValidId(raw) || state is null)
            return null;
        var taskId = Id("task", raw!);
        if (prior.ProposedTask is not null && prior.ProposedTask != taskId)
            return null;
        items.Add(new(taskId, state.Value));
        return (false, items);
    }
    private static string? TaskIdText(JsonElement value, string name)
    {
        var p = Property(value, name);
        return p.ValueKind == JsonValueKind.String ? p.GetString() :
            p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long n) && n >= 0 ? n.ToString(CultureInfo.InvariantCulture) : null;
    }
    private static ClaudeTaskStatus? TaskStatus(JsonElement task) => ParseStatus(Text(task, "status"));
    private static ClaudeTaskStatus? ParseStatus(string? status) => status switch
    {
        "pending" => ClaudeTaskStatus.Pending,
        "in_progress" => ClaudeTaskStatus.InProgress,
        "completed" => ClaudeTaskStatus.Completed,
        "deleted" => ClaudeTaskStatus.Deleted,
        _ => null
    };
    private static string? NotificationCall(string text)
    {
        // Only direct, unique terminal fields on a bounded notification, never a
        // marker embedded inside a summary or an external XML entity.
        if (text.Length > 8192 || !text.EndsWith("</task-notification>", StringComparison.Ordinal))
            return null;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8192 });
            // A successfully parsed XML document must have a document element.
            var root = XDocument.Load(reader).Root!;
            if (root.Name != "task-notification")
                return null;
            var ids = root.Elements("tool-use-id").Take(2).ToArray();
            var states = root.Elements("status").Take(2).ToArray();
            if (ids.Length != 1 || states.Length != 1 || ids[0].HasElements || states[0].HasElements ||
                states[0].Value is not ("completed" or "failed" or "killed"))
                return null;
            return ValidId(ids[0].Value) ? ids[0].Value : null;
        }
        catch (XmlException) { return null; }
    }

    private AtlasId Id(string domain, string value)
    {
        // Include device/project/provider/session/source scope to avoid cross-session aliasing.
        // Call and task identifiers belong to the session, not to one transcript generation, so
        // another authorized feed of the same session can correlate them.
        return domain is "call" or "task" ? SessionScoped(key, session, domain, value) :
            Scoped(key, $"{session.DeviceId}|{session.ProjectId}|claude|{session.SessionId}|{source}|{domain}|{value}");
    }
    /// <summary>Opaque identity that this adapter reports for a native tool call identifier.</summary>
    public static AtlasId CallIdentity(SessionKey session, string nativeCallId, ReadOnlySpan<byte> ownerKey)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Provider != AgentProvider.ClaudeCode || !ValidId(nativeCallId) || ownerKey.Length != 32)
            throw new ArgumentException("Claude session, call identifier and owner key required.");
        var effectKey = HMACSHA256.HashData(ownerKey, "atlas-claude-effects-v1"u8);
        try
        { return SessionScoped(effectKey, session, "call", nativeCallId); }
        finally { CryptographicOperations.ZeroMemory(effectKey); }
    }
    private static AtlasId SessionScoped(byte[] key, SessionKey session, string domain, string value) =>
        Scoped(key, $"{session.DeviceId}|{session.ProjectId}|claude|{session.SessionId}|{domain}|{value}");
    private static AtlasId Scoped(byte[] key, string value) =>
        new(new Guid(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value)).AsSpan(0, 16)));
    /// <summary>The working directory that one log row states, or null when it states none.</summary>
    internal static string? WorkingDirectory(ReadOnlySpan<byte> row)
    {
        try
        {
            var reader = new Utf8JsonReader(row, new JsonReaderOptions { MaxDepth = 24 });
            while (reader.Read())
                if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("cwd"u8))
                    return reader.Read() && reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return null;
    }
    private bool InScope(string? cwd) => InScope(root, cwd);
    internal static bool InScope(string root, string? cwd)
    {
        if (cwd is null || cwd.Length > 4096 || !Path.IsPathFullyQualified(cwd))
            return false;
        try
        {
            // Lexical classification only; never opens cwd or any referenced file.
            // Match the exact approved path spelling, including on a case-sensitive
            // directory hosted by an otherwise case-insensitive operating system.
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return string.Equals(root, path, StringComparison.Ordinal) || path.StartsWith(prefix, StringComparison.Ordinal);
        }
        catch (ArgumentException) { return false; }
    }
    private static bool UniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject())
                if (!names.Add(p.Name) || !UniqueProperties(p.Value))
                    return false;
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                if (!UniqueProperties(item))
                    return false;
        return true;
    }
    private static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p) ? p : default;
    private static string? Text(JsonElement value, string name) => Property(value, name) is var p && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool Flag(JsonElement value, string name) => Property(value, name).ValueKind == JsonValueKind.True;
    private static bool HasError(JsonElement value) => Property(value, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False);
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } && !id.Any(char.IsControl);
    private static ClaudeRowResult Result(RowStatus status, string? diagnostic = null) => new(status, Array.Empty<ClaudeEffect>(), diagnostic);
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(key); paths.Dispose(); pending.Clear(); seen.Clear(); knownCalls.Clear(); detached.Clear(); } }
}
