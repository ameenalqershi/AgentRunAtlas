using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Coordination;

public enum ProposalState { Proposed, Approved, Denied, Cancelled, Running, Executed, Failed }
/// <param name="Kind">Type of action, such as <c>task.complete</c>.</param>
/// <param name="Target">What the action changes.</param>
public sealed record ActionRequest(string Kind, string Target, IReadOnlyDictionary<string, string> Parameters);
/// <param name="Preview">What a dry run found that the action would do.</param>
public sealed record ActionProposal(string Id, string TaskId, long TaskRevision, ProposalState State, string Agent, ActionRequest Request, string Reason, string Preview, string Digest,
    DateTimeOffset ProposedAt, DateTimeOffset? DecidedAt, DateTimeOffset? ApprovalExpiresAt, string? Result);

/// <summary>One kind of action that Atlas can perform after approval.</summary>
public interface IControlledAction
{
    string Kind { get; }
    /// <summary>Checks the request and describes its effect without changing anything.</summary>
    Task<string> PreviewAsync(string task, ActionRequest request, CancellationToken cancellationToken);
    /// <returns>A short receipt, such as the address of what was created.</returns>
    Task<string> ExecuteAsync(string task, ActionRequest request, CancellationToken cancellationToken);
}

public sealed partial class CoordinationStore
{
    public static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Kinds that the owner permits in this project. The list is empty at first.</summary>
    public IReadOnlyList<string> AllowedActions()
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT kind FROM allowed_action ORDER BY kind");
        using var row = query.ExecuteReader();
        var kinds = new List<string>();
        while (row.Read())
            kinds.Add(row.GetString(0));
        return kinds;
    }
    public void Allow(string kind, bool allowed) => Write((db, tx) =>
    {
        int changed = allowed ? Execute(db, tx, "INSERT OR IGNORE INTO allowed_action VALUES($k)", ("$k", kind)) : Execute(db, tx, "DELETE FROM allowed_action WHERE kind=$k", ("$k", kind));
        if (changed != 0)
            Audit(db, tx, allowed ? "action.allowed" : "action.disallowed", kind, "owner", null);
        return changed;
    });

    internal ActionProposal Propose(string task, string token, ActionRequest request, string reason, string preview) => Write((db, tx) =>
    {
        var held = Held(db, tx, task, token);
        RequireAllowed(db, tx, request.Kind);
        var id = Guid.NewGuid().ToString("N");
        var content = JsonSerializer.Serialize(new Content(held.Lease!.Agent, request, Line(reason, 300, "reason"), preview), Json);
        Execute(db, tx, "INSERT INTO proposal(id,task,revision,state,content,digest,proposed) VALUES($i,$t,$r,0,$c,$d,$n)", ("$i", id), ("$t", task), ("$r", held.Revision), ("$c", content), ("$d", ActionDigest(id, task, held.Revision, content)), ("$n", Now));
        Audit(db, tx, "action.proposed", task, held.Lease.Agent, $"{id} {request.Kind} {request.Target}");
        return Proposal(db, tx, id);
    });

    /// <summary>Records the owner's decision. Callers must take it from a person at this computer. The
    /// digest proves that the person decided about this exact content.</summary>
    public ActionProposal Decide(string id, string digest, bool approve) => Write((db, tx) =>
    {
        var proposal = Proposal(db, tx, id);
        if (proposal.State != ProposalState.Proposed)
            throw new CoordinationException("proposal-decided", $"This proposal is already {proposal.State.ToString().ToLowerInvariant()}.");
        if (proposal.Digest != digest)
            throw new CoordinationException("proposal-mismatch", "The approval is for different content. Review the proposal again.");
        if (approve)
            RequireCurrent(db, tx, proposal);
        Execute(db, tx, "UPDATE proposal SET state=$s,decided=$n,expires=$e WHERE id=$i", ("$s", (int)(approve ? ProposalState.Approved : ProposalState.Denied)), ("$n", Now), ("$e", approve ? Now + (long)ApprovalLifetime.TotalMilliseconds : DBNull.Value), ("$i", id));
        Audit(db, tx, approve ? "action.approved" : "action.denied", proposal.TaskId, "owner", id);
        return Proposal(db, tx, id);
    });

    public ActionProposal Cancel(string id, string actor) => Write((db, tx) =>
    {
        var proposal = Proposal(db, tx, id);
        if (proposal.State is not (ProposalState.Proposed or ProposalState.Approved))
            throw new CoordinationException("proposal-decided", $"This proposal is already {proposal.State.ToString().ToLowerInvariant()}.");
        Execute(db, tx, "UPDATE proposal SET state=$s WHERE id=$i", ("$s", (int)ProposalState.Cancelled), ("$i", id));
        Audit(db, tx, "action.cancelled", proposal.TaskId, actor, id);
        return Proposal(db, tx, id);
    });

    /// <summary>Uses up an approval before the action starts. After a crash the action is not repeated;
    /// its state stays "running" and a person has to look.</summary>
    internal ActionProposal Begin(string id) => Write((db, tx) =>
    {
        var proposal = Proposal(db, tx, id);
        if (proposal.State != ProposalState.Approved)
            throw new CoordinationException("not-approved", proposal.State == ProposalState.Proposed ? "The owner has not approved this action." : $"This approval cannot be used: the proposal is {proposal.State.ToString().ToLowerInvariant()}.");
        if (proposal.ApprovalExpiresAt <= clock.GetUtcNow())
            throw new CoordinationException("approval-expired", "The approval expired. Propose the action again.");
        RequireAllowed(db, tx, proposal.Request.Kind);
        RequireCurrent(db, tx, proposal);
        Execute(db, tx, "UPDATE proposal SET state=$s WHERE id=$i", ("$s", (int)ProposalState.Running), ("$i", id));
        Audit(db, tx, "action.started", proposal.TaskId, proposal.Agent, id);
        return Proposal(db, tx, id);
    });
    internal ActionProposal Finish(string id, bool succeeded, string result) => Write((db, tx) =>
    {
        var proposal = Proposal(db, tx, id);
        result = result.Length > 500 ? result[..500] : result;
        Execute(db, tx, "UPDATE proposal SET state=$s,result=$r WHERE id=$i AND state=$x", ("$s", (int)(succeeded ? ProposalState.Executed : ProposalState.Failed)), ("$r", result), ("$i", id), ("$x", (int)ProposalState.Running));
        Audit(db, tx, succeeded ? "action.executed" : "action.failed", proposal.TaskId, proposal.Agent, $"{id} {result}");
        return Proposal(db, tx, id);
    });

    public IReadOnlyList<ActionProposal> Proposals()
    {
        using var db = Open();
        using var query = Command(db, null, ProposalColumns + " ORDER BY proposed DESC,rowid DESC LIMIT 500");
        using var row = query.ExecuteReader();
        var proposals = new List<ActionProposal>();
        while (row.Read())
            proposals.Add(ReadProposal(row));
        return proposals;
    }

    private sealed record Content(string Agent, ActionRequest Request, string Reason, string Preview);
    private const string ProposalColumns = "SELECT id,task,revision,state,content,digest,proposed,decided,expires,result FROM proposal";
    private ActionProposal Proposal(SqliteConnection db, SqliteTransaction tx, string id)
    {
        using var query = Command(db, tx, ProposalColumns + " WHERE id=$i", ("$i", id));
        using var row = query.ExecuteReader();
        return row.Read() ? ReadProposal(row) : throw new CoordinationException("proposal-not-found", "No such proposal exists.");
    }
    private ActionProposal ReadProposal(SqliteDataReader row)
    {
        var (id, task, revision, text, digest) = (row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetString(4), row.GetString(5));
        if (ActionDigest(id, task, revision, text) != digest)
            throw new InvalidDataException("A stored proposal was changed.");
        var content = JsonSerializer.Deserialize<Content>(text, Json)!;
        return new(id, task, revision, (ProposalState)row.GetInt32(3), content.Agent, content.Request, content.Reason, content.Preview, digest, Time(row.GetInt64(6)),
            row.IsDBNull(7) ? null : Time(row.GetInt64(7)), row.IsDBNull(8) ? null : Time(row.GetInt64(8)), row.IsDBNull(9) ? null : row.GetString(9));
    }
    private string ActionDigest(string id, string task, long revision, string content) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"action|{id}|{task}|{revision}|{content}")));
    private static void RequireAllowed(SqliteConnection db, SqliteTransaction tx, string kind)
    {
        if (Scalar(db, tx, "SELECT count(*) FROM allowed_action WHERE kind=$k", ("$k", kind)) != 1)
            throw new CoordinationException("action-not-allowed", $"The action {kind} is not on this project's allowlist.");
    }
    private void RequireCurrent(SqliteConnection db, SqliteTransaction tx, ActionProposal proposal)
    {
        // A new holder or scope means that the person would approve a different situation.
        var task = Get(db, tx, proposal.TaskId);
        if (task.State != TaskState.Open || task.Revision != proposal.TaskRevision || task.Lease?.Agent != proposal.Agent)
            throw new CoordinationException("proposal-stale", "The task, its scope or its holder changed after this proposal. Propose the action again.");
    }
}

/// <summary>Runs approved actions. A kind without a registered implementation, or outside the
/// project's allowlist, is always refused.</summary>
public sealed class ActionGate(CoordinationStore store, IEnumerable<IControlledAction> actions)
{
    private const int MaxParameters = 10;
    private readonly Dictionary<string, IControlledAction> actions = actions.ToDictionary(a => a.Kind, StringComparer.Ordinal);
    public IReadOnlyCollection<string> Kinds => actions.Keys;

    public async Task<ActionProposal> ProposeAsync(string task, string token, ActionRequest request, string reason, CancellationToken cancellationToken = default)
    {
        var action = Find(request.Kind);
        CoordinationStore.Line(request.Target, 300, "target");
        if (request.Parameters.Count > MaxParameters)
            throw new CoordinationException("action-invalid", "The action has too many parameters.");
        foreach (var (name, value) in request.Parameters)
        {
            CoordinationStore.Line(name, 40, "parameter name");
            CoordinationStore.Line(value, 1000, name);
        }
        // Check the allowlist before the dry run, which may contact another system.
        if (!store.AllowedActions().Contains(request.Kind))
            throw new CoordinationException("action-not-allowed", $"The action {request.Kind} is not on this project's allowlist.");
        return store.Propose(task, token, request, reason, await action.PreviewAsync(task, request, cancellationToken));
    }

    public async Task<ActionProposal> ExecuteAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var proposal = store.Begin(id);
        try
        {
            var result = await Find(proposal.Request.Kind).ExecuteAsync(proposal.TaskId, proposal.Request, cancellationToken);
            return store.Finish(id, true, result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The approval is used up in every case, so a failure cannot turn into a silent retry.
            return store.Finish(id, false, ex is CoordinationException known ? $"{known.Code}: {known.Message}" : ex is OperationCanceledException ? "cancelled; the effect is unknown" : ex.GetType().Name);
        }
    }
    private IControlledAction Find(string kind) => actions.GetValueOrDefault(kind) ?? throw new CoordinationException("action-unknown", $"Atlas has no action named {kind}.");
}
