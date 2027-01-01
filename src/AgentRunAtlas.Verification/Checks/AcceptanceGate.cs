namespace AgentRunAtlas.Verification.Checks;

/// <param name="RequiredChecks">Names of checks that must pass. Empty: at least one verified check.</param>
/// <param name="RequiredArtifacts">Names of artifacts whose digest must be recorded.</param>
public sealed record AcceptancePolicy(IReadOnlyList<string> RequiredChecks, IReadOnlyList<string> RequiredArtifacts, bool RequireIndependentReview = true)
{
    public static AcceptancePolicy Default { get; } = new([], []);
}
public enum GateOutcome { Qualified, Pending, Rejected }
/// <param name="Code">Stable code, such as checkMissing, checkFailed or reviewNotIndependent.</param>
public sealed record GateFinding(string Code, string Subject, GateOutcome Effect, long? Receipt);
public sealed record GateResult(GateOutcome Outcome, string Commit, string? TaskId, IReadOnlyList<GateFinding> Findings);

/// <summary>Decides whether the evidence for one exact commit is complete. It never changes a task, and
/// "qualified" still leaves the decision to a person.</summary>
public static class AcceptanceGate
{
    public static GateResult Evaluate(AcceptancePolicy policy, string commit, string? task, IReadOnlyCollection<EvidenceReceipt> receipts)
    {
        // Evidence for another commit is never used, however recent it is. Evidence without a task covers
        // the whole commit; evidence of another task does not help this one.
        var relevant = receipts.Where(r => r.Evidence.Commit == commit && (r.Evidence.TaskId is null || task is null || r.Evidence.TaskId == task)).OrderBy(r => r.Sequence).ToArray();
        var findings = new List<GateFinding>();

        var checks = relevant.Where(r => r.Evidence.Kind == EvidenceKind.Check).GroupBy(r => r.Evidence.Subject, StringComparer.Ordinal).ToDictionary(g => g.Key, Latest, StringComparer.Ordinal);
        foreach (var name in policy.RequiredChecks.Distinct(StringComparer.Ordinal))
            if (!checks.ContainsKey(name))
                findings.Add(new("checkMissing", name, GateOutcome.Pending, null));
        if (policy.RequiredChecks.Count == 0 && checks.Count == 0)
            findings.Add(new("checkMissing", "any check", GateOutcome.Pending, null));
        foreach (var (name, latest) in checks.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            bool required = policy.RequiredChecks.Count == 0 || policy.RequiredChecks.Contains(name, StringComparer.Ordinal);
            if (latest.Evidence.State == EvidenceState.Failed)
                findings.Add(new("checkFailed", name, GateOutcome.Rejected, latest.Sequence));
            else if (required && latest.Evidence.State != EvidenceState.Passed)
                findings.Add(new(latest.Evidence.State == EvidenceState.Pending ? "checkPending" : "checkUnknown", name, GateOutcome.Pending, latest.Sequence));
            else if (required && latest.Evidence.Provenance != EvidenceProvenance.Verified)
                findings.Add(new("checkOnlyReported", name, GateOutcome.Pending, latest.Sequence));
            else if (required)
                findings.Add(new("checkPassed", name, GateOutcome.Qualified, latest.Sequence));
        }

        foreach (var name in policy.RequiredArtifacts.Distinct(StringComparer.Ordinal))
        {
            var digests = relevant.Where(r => r.Evidence.Kind == EvidenceKind.Artifact && r.Evidence.Subject == name && r.Evidence.Provenance != EvidenceProvenance.Reported).ToArray();
            if (digests.Length == 0)
                findings.Add(new("artifactMissing", name, GateOutcome.Pending, null));
            else if (digests.Select(d => d.Evidence.ArtifactSha256).Distinct(StringComparer.Ordinal).Count() > 1)
                findings.Add(new("artifactDigestsDiffer", name, GateOutcome.Rejected, digests[^1].Sequence));
            else
                findings.Add(new("artifactRecorded", name, GateOutcome.Qualified, digests[^1].Sequence));
        }

        if (policy.RequireIndependentReview)
        {
            var reviews = relevant.Where(r => r.Evidence.Kind == EvidenceKind.Review).GroupBy(r => r.Evidence.Subject, StringComparer.OrdinalIgnoreCase).Select(Latest).ToArray();
            foreach (var review in reviews.Where(r => r.Evidence.State == EvidenceState.Failed))
                findings.Add(new("reviewRequestsChanges", review.Evidence.Subject, GateOutcome.Rejected, review.Sequence));
            var approvals = reviews.Where(r => r.Evidence.State == EvidenceState.Passed).ToArray();
            // An unknown author cannot show that the reviewer is somebody else.
            var independent = approvals.FirstOrDefault(r => r.Evidence is { Provenance: EvidenceProvenance.Verified, Author: { } author } && !string.Equals(author, r.Evidence.Subject, StringComparison.OrdinalIgnoreCase));
            findings.Add(independent is not null ? new("reviewApproved", independent.Evidence.Subject, GateOutcome.Qualified, independent.Sequence)
                : approvals.Length != 0 ? new(approvals.Any(a => a.Evidence.Provenance == EvidenceProvenance.Verified) ? "reviewNotIndependent" : "reviewOnlyReported", approvals[^1].Evidence.Subject, GateOutcome.Pending, approvals[^1].Sequence)
                : new("reviewMissing", "independent review", GateOutcome.Pending, null));
        }
        var outcome = findings.Any(f => f.Effect == GateOutcome.Rejected) ? GateOutcome.Rejected : findings.Count == 0 || findings.Any(f => f.Effect == GateOutcome.Pending) ? GateOutcome.Pending : GateOutcome.Qualified;
        return new(outcome, commit, task, findings);
    }

    /// <summary>A re-run replaces the earlier attempt. Facts that Atlas verified outrank reports, so a
    /// reported success cannot hide a verified failure.</summary>
    private static EvidenceReceipt Latest(IEnumerable<EvidenceReceipt> receipts) => receipts.OrderBy(r => r.Evidence.Provenance == EvidenceProvenance.Verified).ThenBy(r => r.Evidence.Attempt).ThenBy(r => r.Sequence).Last();
}
