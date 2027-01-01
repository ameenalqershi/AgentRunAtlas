using System.Text.Json;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Providers.Claude;

public sealed partial class ClaudeAdapter
{
    private sealed record SavedCall(Guid Id, bool Subagent, TaskTool Task, Guid? ProposedTask, bool PartialTodo);
    private sealed record SavedState(int Version, Guid[] Seen, Guid[] Calls, Guid[] Detached, SavedCall[] Pending, bool TurnActive);
    // Internal authenticated checkpoint format, contains opaque identities and enums only.
    internal byte[] CaptureState()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return JsonSerializer.SerializeToUtf8Bytes(new SavedState(1,
                // Arrival order, so that the restored window forgets the same identities.
                seen.Select(x => x.Value).ToArray(), knownCalls.Select(x => x.Value).ToArray(),
                detached.Select(x => x.Value).Order().ToArray(),
                pending.OrderBy(x => x.Key.Value).Select(x => new SavedCall(x.Key.Value, x.Value.Subagent,
                    x.Value.Task, x.Value.ProposedTask?.Value, x.Value.PartialTodo)).ToArray(), turnActive));
        }
    }
    // A rejected source range may hide a result or turn boundary. Do not
    // continue asserting active work, nor infer completion from missing bytes.
    internal ClaudeRowResult InvalidateGap(long start, long end, ClaudeGapKind kind)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var effects = new List<ClaudeEffect>();
            var range = FormattableString.Invariant($"{start}|{end}|{kind}");
            void Emit(ClaudeEffectKind effect, AtlasId? call = null)
                => effects.Add(new(Id("gap-effect", range + "|" + effects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    effect, null, call));
            foreach (var call in pending.Keys.OrderBy(x => x.Value))
                Emit(ClaudeEffectKind.ToolUnknown, call);
            foreach (var call in detached.OrderBy(x => x.Value))
                Emit(ClaudeEffectKind.SubagentUnknown, call);
            pending.Clear();
            detached.Clear();
            turnActive = false;
            Emit(ClaudeEffectKind.SourceGap);
            return new(RowStatus.Rejected, effects, "source-gap-" + kind);
        }
    }
    internal void RestoreState(byte[] bytes)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var state = JsonSerializer.Deserialize<SavedState>(bytes) ?? throw new InvalidDataException("Missing adapter state.");
            if (state.Version != 1 || state.Seen is null || state.Calls is null || state.Detached is null || state.Pending is null)
                throw new InvalidDataException("Unsupported adapter state format.");
            if (state.Seen.Length > MaxSeen || state.Calls.Length > MaxSeen || state.Detached.Length > MaxPending || state.Pending.Length > MaxPending)
                throw new InvalidDataException("Adapter state budget exceeded.");
            var rows = state.Seen.Select(x => new AtlasId(x)).ToHashSet();
            var calls = state.Calls.Select(x => new AtlasId(x)).ToHashSet();
            var children = state.Detached.Select(x => new AtlasId(x)).ToHashSet();
            var waiting = state.Pending.ToDictionary(x => new AtlasId(x.Id), x => new Pending(x.Subagent, x.Task,
                x.ProposedTask is Guid task ? new AtlasId(task) : null, x.PartialTodo));
            if (rows.Count != state.Seen.Length || calls.Count != state.Calls.Length || children.Count != state.Detached.Length ||
                !children.IsSubsetOf(calls) || waiting.Keys.Any(x => !calls.Contains(x) || children.Contains(x)) ||
                waiting.Values.Any(x => !Enum.IsDefined(x.Task)))
                throw new InvalidDataException("Inconsistent adapter state.");
            seen.Clear();
            foreach (var id in state.Seen)
                seen.Add(new(id));
            knownCalls.Clear();
            foreach (var id in state.Calls)
                knownCalls.Add(new(id));
            detached.Clear();
            detached.UnionWith(children);
            pending.Clear();
            foreach (var pair in waiting)
                pending.Add(pair.Key, pair.Value);
            turnActive = state.TurnActive;
        }
    }
}
