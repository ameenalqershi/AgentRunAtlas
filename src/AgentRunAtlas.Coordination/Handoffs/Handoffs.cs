using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Coordination;

public enum HandoffState { Offered, Accepted, Superseded }
/// <summary>What the next agent needs in order to continue. References only: no file content, prompt or
/// agent memory.</summary>
/// <param name="Receipts">Sequence numbers in the project's evidence ledger.</param>
/// <param name="NextAction">The next step that is safe to take.</param>
public sealed record HandoffContent(string From, string Commit, IReadOnlyList<long> Receipts, IReadOnlyList<string> Blockers, string NextAction);
public sealed record Handoff(string Id, string TaskId, long TaskRevision, HandoffState State, DateTimeOffset OfferedAt, HandoffContent Content, string? AcceptedBy, DateTimeOffset? AcceptedAt);

public sealed partial class CoordinationStore
{
    /// <summary>Saves a checkpoint of held work. It replaces an older open offer; the older one stays in
    /// the history.</summary>
    public Handoff Offer(string id, string token, string commit, IReadOnlyList<long> receipts, IReadOnlyList<string> blockers, string nextAction)
    {
        if (!CommitPattern().IsMatch(commit) || receipts.Count > 100 || receipts.Any(r => r < 1) || blockers.Count > 20)
            throw new CoordinationException("handoff-invalid", "A handoff needs a complete commit identifier and valid receipt numbers.");
        foreach (var blocker in blockers)
            Line(blocker, 300, "blocker");
        Line(nextAction, 500, "next action");
        return Write((db, tx) =>
        {
            var task = Held(db, tx, id, token);
            var handoff = new Handoff(Guid.NewGuid().ToString("N"), id, task.Revision, HandoffState.Offered, Time(Now), new(task.Lease!.Agent, commit, [.. receipts], [.. blockers], nextAction), null, null);
            Execute(db, tx, "UPDATE handoff SET state=$s WHERE task=$t AND state=$o", ("$s", (int)HandoffState.Superseded), ("$t", id), ("$o", (int)HandoffState.Offered));
            Execute(db, tx, "INSERT INTO handoff(id,task,revision,state,offered,content) VALUES($i,$t,$r,$s,$n,$c)", ("$i", handoff.Id), ("$t", id), ("$r", handoff.TaskRevision), ("$s", (int)handoff.State), ("$n", Now),
                ("$c", JsonSerializer.Serialize(handoff.Content, Json)));
            Audit(db, tx, "handoff.offered", id, task.Lease.Agent, handoff.Id);
            return handoff;
        });
    }

    /// <summary>Gives the work to another agent. The caller states the commit that it has, so it cannot
    /// continue from different code by mistake. An offer can be accepted once.</summary>
    public (Handoff Handoff, LeaseGrant Lease) Accept(string handoffId, string agent, string commit, TimeSpan duration, IReadOnlyCollection<long> knownReceipts)
    {
        Line(agent, 80, "agent");
        CheckDuration(duration);
        return Write((db, tx) =>
        {
            var handoff = Handoffs(db, tx, null).FirstOrDefault(h => h.Id == handoffId) ?? throw new CoordinationException("handoff-not-found", "No such handoff exists.");
            if (handoff.State != HandoffState.Offered)
                throw new CoordinationException(handoff.State == HandoffState.Accepted ? "handoff-accepted" : "handoff-superseded", handoff.State == HandoffState.Accepted ? $"{handoff.AcceptedBy} already accepted this handoff." : "A newer handoff replaced this one.");
            var task = Current(db, tx, handoff.TaskId, null);
            if (task.Revision != handoff.TaskRevision)
                throw new CoordinationException("handoff-stale", "The task changed after this handoff was offered. Ask for a new one.");
            if (!string.Equals(commit, handoff.Content.Commit, StringComparison.Ordinal))
                throw new CoordinationException("commit-mismatch", $"The handoff is for commit {handoff.Content.Commit[..12]}. Check out that commit first.");
            if (handoff.Content.Receipts.Except(knownReceipts).ToArray() is { Length: > 0 } missing)
                throw new CoordinationException("evidence-missing", $"The handoff refers to evidence that does not exist here: {string.Join(", ", missing)}.");
            // The offer is the holder's consent, so its lease ends here and not at its expiry.
            Execute(db, tx, "UPDATE task SET agent=NULL,token=NULL,acquired=NULL,expires=NULL WHERE id=$i", ("$i", task.Id));
            Execute(db, tx, "UPDATE handoff SET state=$s,accepted_by=$a,accepted=$n WHERE id=$i", ("$s", (int)HandoffState.Accepted), ("$a", agent), ("$n", Now), ("$i", handoffId));
            Audit(db, tx, "handoff.accepted", task.Id, agent, handoffId);
            var grant = Grant(db, tx, Get(db, tx, task.Id), agent, duration, "lease.transferred");
            return (handoff with { State = HandoffState.Accepted, AcceptedBy = agent, AcceptedAt = Time(Now) }, grant);
        });
    }

    public IReadOnlyList<Handoff> Handoffs(string? task = null)
    {
        using var db = Open();
        return Handoffs(db, null, task);
    }
    private static List<Handoff> Handoffs(SqliteConnection db, SqliteTransaction? tx, string? task)
    {
        using var query = Command(db, tx, "SELECT id,task,revision,state,offered,content,accepted_by,accepted FROM handoff WHERE $t IS NULL OR task=$t ORDER BY offered DESC,rowid DESC LIMIT 1000", ("$t", (object?)task ?? DBNull.Value));
        using var row = query.ExecuteReader();
        var handoffs = new List<Handoff>();
        while (row.Read())
            handoffs.Add(new(row.GetString(0), row.GetString(1), row.GetInt64(2), (HandoffState)row.GetInt32(3), Time(row.GetInt64(4)), JsonSerializer.Deserialize<HandoffContent>(row.GetString(5), Json)!,
                row.IsDBNull(6) ? null : row.GetString(6), row.IsDBNull(7) ? null : Time(row.GetInt64(7))));
        return handoffs;
    }
    [GeneratedRegex("^(?:[0-9a-f]{40}|[0-9a-f]{64})\\z")]
    private static partial Regex CommitPattern();
}
