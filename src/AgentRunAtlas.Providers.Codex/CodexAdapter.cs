using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Security.Redaction;

namespace AgentRunAtlas.Providers.Codex;

public enum CodexRowStatus { Accepted, Ignored, Rejected, Duplicate }
public enum CodexEffectKind
{
    SessionStarted, ContextUpdated, TurnStarted, TurnCompleted, TurnFailed, TurnInterrupted,
    ToolStarted, ToolCompleted, ToolFailed, ToolOutcomeUnknown,
    PatchStarted, PatchCompleted, PatchFailed, ScopeUnavailable, SourceGap, Unknown
}
/// <param name="Tool">Name from the public tool vocabulary, never a custom or server name.</param>
/// <param name="Paths">Keyed identities of files named by a patch, never raw paths.</param>
public sealed record CodexEffect(AtlasId Id, CodexEffectKind Kind, DateTimeOffset? At,
    AtlasId? TurnId = null, AtlasId? CallId = null, AtlasId? ParentSessionId = null,
    AtlasId? ForkedFromSessionId = null, string? Tool = null, IReadOnlyList<AtlasId>? Paths = null)
{
    public EvidenceKind Evidence => EvidenceKind.Reported;
}
public sealed record CodexRow(CodexRowStatus Status, IReadOnlyList<CodexEffect> Effects, string? Diagnostic = null);
public sealed class CodexCapacityException : InvalidOperationException
{
    public CodexCapacityException() : base("Codex pending-call capacity reached.") { }
}
internal sealed record CodexPending(AtlasId? Turn, bool Patch);
internal sealed record CodexState(bool Authorized, AtlasId? Turn, Dictionary<string, CodexPending> Pending)
{
    public static CodexState Empty() => new(false, null, []);
}

/// <summary>Metadata-only mapping for one explicitly authorized Codex CLI thread.
/// Arguments, messages, outputs, reasoning, paths and raw provider IDs never escape.
/// Use CodexJournal when context must survive a restart.</summary>
public sealed class CodexAdapter : IDisposable
{
    public const int MaxRowBytes = 1024 * 1024, MaxPendingCalls = 256, MaxChangedPaths = 16;
    private readonly byte[] key;
    private readonly ProjectPathIdentity paths;
    private readonly Guid providerSession;
    private readonly string approvedRoot;
    private CodexState state = CodexState.Empty();
    private bool disposed;
    private readonly object gate = new();
    public SessionKey Session { get; }

    public CodexAdapter(AtlasId device, AtlasId project, Guid providerSession, string approvedWorkingRoot,
        ReadOnlySpan<byte> ownerKey)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        if (providerSession == Guid.Empty || ownerKey.Length != 32 || !Path.IsPathFullyQualified(approvedWorkingRoot))
            throw new ArgumentException("Authorized Codex scope required.");
        this.providerSession = providerSession;
        approvedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedWorkingRoot));
        key = HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes($"atlas-codex-v1|{device}|{project}"));
        paths = new(ownerKey, device, project, approvedRoot);
        Session = new(device, project, AgentProvider.CodexCli, Identity("session", providerSession.ToString("D")));
    }

    public CodexRow Read(ReadOnlyMemory<byte> utf8, AtlasId generation, long position)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentNullException.ThrowIfNull(generation);
            if (position < 0)
                throw new ArgumentOutOfRangeException(nameof(position));
            if (utf8.Length > MaxRowBytes)
                return Rejected("row-limit");
            try
            {
                _ = new UTF8Encoding(false, true).GetCharCount(utf8.Span);
                using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 24 });
                var row = document.RootElement;
                if (row.ValueKind != JsonValueKind.Object || !Unique(row))
                    return Rejected("invalid-schema");
                var payload = Property(row, "payload");
                if (payload.ValueKind != JsonValueKind.Object)
                    return Rejected("invalid-payload");
                var effects = new List<CodexEffect>();
                var next = state with { Pending = new(state.Pending) };
                var at = Timestamp(Text(row, "timestamp"));
                void Emit(CodexEffectKind kind, AtlasId? turn = null, AtlasId? call = null,
                    AtlasId? parent = null, AtlasId? fork = null, string? semantic = null, string? tool = null, IReadOnlyList<AtlasId>? changed = null)
                {
                    var identity = semantic ?? FormattableString.Invariant($"{generation}|{position}|{effects.Count}");
                    effects.Add(new(Identity("effect", $"{providerSession:D}|{kind}|{identity}"), kind, at, turn, call, parent, fork, tool, changed));
                }
                void LoseScope()
                {
                    next = CodexState.Empty();
                    at = null;
                    Emit(CodexEffectKind.ScopeUnavailable);
                }
                var type = Text(row, "type");
                if (type == "session_meta")
                {
                    if (!Guid.TryParseExact(Text(payload, "id"), "D", out var id) || id != providerSession)
                        return Rejected("session-scope");
                    if (!InScope(Text(payload, "cwd")))
                        LoseScope();
                    else
                    {
                        var parentText = Text(payload, "parent_thread_id") ?? Text(
                            Property(Property(Property(payload, "source"), "subagent"), "thread_spawn"), "parent_thread_id");
                        if (!OptionalSession(parentText, out var parent) || !OptionalSession(Text(payload, "forked_from_id"), out var fork))
                            return Rejected("invalid-parent");
                        next = next with { Authorized = true };
                        Emit(CodexEffectKind.SessionStarted, parent: parent, fork: fork, semantic: providerSession.ToString("D"));
                    }
                }
                else if (type == "turn_context")
                {
                    if (!InScope(Text(payload, "cwd")))
                        LoseScope();
                    else
                    {
                        var raw = Text(payload, "turn_id");
                        if (raw is not null && !ValidId(raw))
                            return Rejected("invalid-turn");
                        next = next with { Authorized = true, Turn = raw is null ? null : Scoped("turn", raw) };
                        Emit(CodexEffectKind.ContextUpdated, next.Turn);
                    }
                }
                else if (!next.Authorized)
                    return new(CodexRowStatus.Ignored, [], "scope-unavailable");
                else if (type == "event_msg" && Text(payload, "type") is "task_started" or "turn_started")
                {
                    if (!ValidId(Text(payload, "turn_id")))
                        return Rejected("invalid-turn");
                    next = next with { Turn = Scoped("turn", Text(payload, "turn_id")!) };
                    Emit(CodexEffectKind.TurnStarted, next.Turn, semantic: next.Turn.ToString());
                }
                else if (type == "event_msg" && Text(payload, "type") is "task_complete" or "turn_complete" or "turn_aborted")
                {
                    var raw = Text(payload, "turn_id");
                    if (raw is not null && !ValidId(raw))
                        return Rejected("invalid-turn");
                    var turn = raw is null ? next.Turn : Scoped("turn", raw);
                    var kind = Text(payload, "type") == "turn_aborted" ? CodexEffectKind.TurnInterrupted :
                        HasError(payload) ? CodexEffectKind.TurnFailed : CodexEffectKind.TurnCompleted;
                    // Ending a turn never means its pending calls succeeded.
                    foreach (var call in next.Pending.Where(p => p.Value.Turn == turn).ToArray())
                    {
                        Emit(CodexEffectKind.ToolOutcomeUnknown, turn, AtlasId.Parse(call.Key), semantic: call.Key + "|abandoned");
                        next.Pending.Remove(call.Key);
                    }
                    Emit(turn is null ? CodexEffectKind.Unknown : kind, turn, semantic: turn?.ToString());
                    if (next.Turn == turn)
                        next = next with { Turn = null };
                }
                else if ((type == "response_item" && Text(payload, "type") is "function_call" or "custom_tool_call") ||
                         (type == "event_msg" && Text(payload, "type") is "exec_command_begin" or "patch_apply_begin"))
                {
                    if (!ValidId(Text(payload, "call_id")))
                        return Rejected("invalid-call");
                    var call = Scoped("call", Text(payload, "call_id")!);
                    var turn = Turn(payload, next.Turn);
                    bool patch = Text(payload, "type") == "patch_apply_begin" || Text(payload, "name") == "apply_patch";
                    if (!next.Pending.ContainsKey(call.ToString()))
                    {
                        if (next.Pending.Count >= MaxPendingCalls)
                            throw new CodexCapacityException();
                        next.Pending.Add(call.ToString(), new(turn, patch));
                        Emit(patch ? CodexEffectKind.PatchStarted : CodexEffectKind.ToolStarted, turn, call, semantic: call.ToString(),
                            tool: patch ? "apply_patch" : Text(payload, "type") == "exec_command_begin" ? "shell" : ToolVocabulary.Normalize(Text(payload, "name")),
                            changed: patch ? ChangedPaths(payload) : null);
                    }
                }
                else if ((type == "response_item" && Text(payload, "type") is "function_call_output" or "custom_tool_call_output") ||
                         (type == "event_msg" && Text(payload, "type") is "exec_command_end" or "patch_apply_end"))
                {
                    if (!ValidId(Text(payload, "call_id")))
                        return Rejected("invalid-call");
                    var call = Scoped("call", Text(payload, "call_id")!);
                    next.Pending.TryGetValue(call.ToString(), out var prior);
                    var turn = prior?.Turn ?? Turn(payload, null);
                    bool patch = prior?.Patch == true || Text(payload, "type") == "patch_apply_end";
                    bool? success = Outcome(payload) ?? EnvelopeOutcome(payload);
                    var kind = success switch
                    {
                        true => patch ? CodexEffectKind.PatchCompleted : CodexEffectKind.ToolCompleted,
                        false => patch ? CodexEffectKind.PatchFailed : CodexEffectKind.ToolFailed,
                        _ => CodexEffectKind.ToolOutcomeUnknown
                    };
                    // An output with no structured status is not success. Retain context so a later
                    // exec/patch end can establish the result using explicit provider fields.
                    if (success is not null)
                        next.Pending.Remove(call.ToString());
                    Emit(kind, turn, call, semantic: call.ToString());
                }
                else if (type == "response_item" && Text(payload, "type") is "message" or "reasoning" ||
                         type == "event_msg" && Text(payload, "type") is "agent_message" or "user_message" or
                             "agent_reasoning" or "agent_reasoning_raw_content" or "token_count")
                    return new(CodexRowStatus.Ignored, []);
                else
                    Emit(CodexEffectKind.Unknown, next.Turn);
                state = next;
                return new(CodexRowStatus.Accepted, effects.AsReadOnly());
            }
            catch (Exception ex) when (ex is not CodexCapacityException &&
                ex is JsonException or DecoderFallbackException or FormatException or ArgumentException or InvalidOperationException)
            { return Rejected("invalid-json"); }
        }
    }

    internal CodexState Snapshot() => state with { Pending = new(state.Pending) };
    internal void Restore(CodexState value)
    {
        if (value.Pending is null || value.Pending.Count > MaxPendingCalls || value.Pending.Any(p =>
            !Guid.TryParseExact(p.Key, "D", out var id) || id == Guid.Empty || p.Value is null))
            throw new InvalidDataException("Invalid Codex context.");
        state = value with { Pending = new(value.Pending) };
    }
    internal CodexRow Gap(AtlasId generation, long position)
    {
        state = CodexState.Empty();
        return new(CodexRowStatus.Rejected,
            [new(Identity("gap", $"{providerSession:D}|{generation}|{position}"), CodexEffectKind.SourceGap, null)], "source-gap");
    }
    /// <summary>Reads only the file headers of a bounded patch. Patch bodies are never kept.</summary>
    private AtlasId[]? ChangedPaths(JsonElement payload)
    {
        var raw = new List<string>();
        if (Property(payload, "changes") is { ValueKind: JsonValueKind.Object } changes)
            raw.AddRange(changes.EnumerateObject().Take(MaxChangedPaths).Select(p => p.Name));
        else if (Text(payload, "input") is { } patch)
            foreach (var line in patch.AsSpan().EnumerateLines())
            {
                foreach (var marker in (string[])["*** Add File: ", "*** Update File: ", "*** Delete File: ", "*** Move to: "])
                    if (line.StartsWith(marker, StringComparison.Ordinal) && line.Length <= ProjectPathIdentity.MaxPathLength)
                        raw.Add(line[marker.Length..].Trim().ToString());
                if (raw.Count >= MaxChangedPaths)
                    break;
            }
        // Relative patch paths use the approved root; a nested working directory is not tracked.
        var ids = raw.Select(path => paths.Identify(path, approvedRoot)).OfType<AtlasId>().Distinct().ToArray();
        return ids.Length == 0 ? null : ids;
    }
    private AtlasId? Turn(JsonElement value, AtlasId? fallback)
    {
        var raw = Text(value, "turn_id");
        if (raw is null || raw.Length == 0)
            return fallback;
        if (!ValidId(raw))
            throw new FormatException();
        return Scoped("turn", raw);
    }
    private AtlasId Scoped(string kind, string value) => Identity(kind, $"{providerSession:D}|{value}");
    internal AtlasId Identity(string kind, string value) => new(new Guid(HMACSHA256.HashData(key,
        Encoding.UTF8.GetBytes(kind + "|" + value)).AsSpan(0, 16)));
    private bool OptionalSession(string? raw, out AtlasId? result)
    {
        result = null;
        if (raw is null)
            return true;
        if (!Guid.TryParseExact(raw, "D", out var id) || id == Guid.Empty || id == providerSession)
            return false;
        result = Identity("session", id.ToString("D"));
        return true;
    }
    internal bool InScope(string? cwd)
    {
        if (cwd is null || cwd.Length > 4096 || !Path.IsPathFullyQualified(cwd))
            return false;
        try
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
            var prefix = Path.EndsInDirectorySeparator(approvedRoot) ? approvedRoot : approvedRoot + Path.DirectorySeparatorChar;
            return path == approvedRoot || path.StartsWith(prefix, StringComparison.Ordinal);
        }
        catch (ArgumentException) { return false; }
    }
    private static bool? Outcome(JsonElement value)
    {
        if (HasError(value) || Property(value, "success").ValueKind == JsonValueKind.False ||
            Text(value, "status") is "failed" or "declined" ||
            Property(value, "exit_code") is var exit && exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out var code) && code != 0)
            return false;
        if (Property(value, "success").ValueKind == JsonValueKind.True || Text(value, "status") == "completed" ||
            Property(value, "exit_code") is var ok && ok.ValueKind == JsonValueKind.Number && ok.TryGetInt32(out var zero) && zero == 0)
            return true;
        // Arbitrary tool output is deliberately not parsed for success-looking text.
        return null;
    }
    // Codex serializes shell results as {"output": "...", "metadata": {"exit_code": N}}. Only
    // that envelope's numeric exit code counts; the text that the command printed never does.
    private static bool? EnvelopeOutcome(JsonElement payload)
    {
        if (Text(payload, "type") is not ("function_call_output" or "custom_tool_call_output") ||
            Text(payload, "output") is not { Length: > 1 } output || output[0] != '{')
            return null;
        try
        {
            using var envelope = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 8 });
            var metadata = Property(envelope.RootElement, "metadata");
            return Text(envelope.RootElement, "output") is not null && Unique(envelope.RootElement) &&
                Property(metadata, "exit_code") is { ValueKind: JsonValueKind.Number } exit && exit.TryGetInt32(out var code) ? code == 0 : null;
        }
        catch (JsonException) { return null; }
    }
    private static bool HasError(JsonElement value) =>
        Property(value, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False) ||
        Property(value, "is_error").ValueKind == JsonValueKind.True;
    internal static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p) ? p : default;
    internal static string? Text(JsonElement value, string name) =>
        Property(value, name) is var p && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool ValidId(string? value) => value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl);
    private static DateTimeOffset? Timestamp(string? value) => value is not null &&
        (value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-') &&
        DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) && timestamp != default ? timestamp.ToUniversalTime() : null;
    private static bool Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject())
                if (!names.Add(p.Name) || !Unique(p.Value))
                    return false;
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                if (!Unique(item))
                    return false;
        return true;
    }
    private static CodexRow Rejected(string diagnostic) => new(CodexRowStatus.Rejected, [], diagnostic);
    public void Dispose() { lock (gate) { disposed = true; CryptographicOperations.ZeroMemory(key); paths.Dispose(); state = CodexState.Empty(); } }
}
