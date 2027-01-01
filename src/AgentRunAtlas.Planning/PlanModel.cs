namespace AgentRunAtlas.Planning;

public enum PlanStatus { Pending, Active, Blocked, Done }
public enum PlanOrigin { Unspecified, Agent, Roadmap }
public enum PlanAvailability { Missing, Invalid, Declared }
public enum PlanEvidence { Declared, Inferred }
public sealed record PlanTask(string Id, string Title, PlanStatus Status, string? Tech, string? By, PlanOrigin Origin);
public sealed record PlanComponent(string Id, string Title, PlanStatus Status, IReadOnlyList<PlanTask> Tasks,
    IReadOnlyList<string> Needs, IReadOnlyList<string> Links, IReadOnlyList<string> Files, string? Tech, string? By,
    PlanOrigin Origin, string? Kind, string? Url);
public sealed record PlanDiagnostic(string Code, int Line);
public sealed record PlanDocument(int Version, string Title, IReadOnlyList<PlanComponent> Components,
    IReadOnlyList<string> Decisions, IReadOnlyList<PlanDiagnostic> Warnings);
public sealed record PlanRead(PlanDocument? Document, PlanDiagnostic? Error);
public sealed record PlanView(Guid ProjectId, PlanAvailability Availability, long Revision, PlanDocument? LastValid,
    PlanDiagnostic? Error, bool Stale, PlanEvidence? Evidence, DateTimeOffset? LastAcceptedAt);
