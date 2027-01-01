using System.Security.Cryptography;
using System.Text;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.Monitoring;
using AgentRunAtlas.Security.Redaction;

namespace AgentRunAtlas.Providers.Generic;

public sealed record IngressObservation(SessionKey Session, MonitorEvent Event);

/// <summary>Replaces every caller identifier with a keyed identity scoped to one device, project,
/// provider and session. Nothing the caller sent leaves this type in readable form.</summary>
public sealed class IngressNormalizer : IDisposable
{
    private readonly byte[] key;
    private readonly AtlasId device, project;
    private readonly ProjectPathIdentity paths;
    private readonly string root;

    public IngressNormalizer(AtlasId device, AtlasId project, string approvedRoot, ReadOnlySpan<byte> ownerKey)
    {
        paths = new(ownerKey, device, project, approvedRoot);
        (this.device, this.project, root) = (device, project, approvedRoot);
        key = HMACSHA256.HashData(ownerKey, "atlas-ingress-v1"u8);
    }

    public IngressObservation Normalize(IngressEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Validate() is { } error)
            throw new ArgumentException(error, nameof(envelope));
        var session = Session(envelope.Provider, envelope.Session);
        AtlasId? Scoped(string domain, string? value) => value is null ? null : Id(envelope.Provider, $"{envelope.Session.Length}|{envelope.Session}|{domain}|{value}");
        var changed = ToolVocabulary.WritesFiles(ToolVocabulary.Normalize(envelope.Tool)) ? paths.Identify(envelope.Path, root) : null;
        return new(session, new(Scoped("event", envelope.EventId)!, envelope.Kind switch
        {
            IngressKind.SessionStarted => MonitorSignal.SessionObserved,
            IngressKind.SessionResumed => MonitorSignal.SessionResumed,
            IngressKind.SessionEnded => MonitorSignal.SessionEnded,
            IngressKind.TurnStarted => MonitorSignal.TurnStarted,
            IngressKind.TurnCompleted => MonitorSignal.TurnCompleted,
            IngressKind.TurnFailed => MonitorSignal.TurnFailed,
            IngressKind.TurnInterrupted => MonitorSignal.TurnInterrupted,
            IngressKind.ToolStarted => MonitorSignal.ToolStarted,
            IngressKind.ToolCompleted => MonitorSignal.ToolCompleted,
            IngressKind.ToolFailed => MonitorSignal.ToolFailed,
            IngressKind.SubagentStarted => MonitorSignal.SubagentStarted,
            IngressKind.SubagentEnded => MonitorSignal.SubagentEnded,
            IngressKind.AttentionRequested => MonitorSignal.AttentionRequested,
            IngressKind.TaskUpdated => MonitorSignal.TaskReported,
            _ => MonitorSignal.Unknown
        }, envelope.At, TurnId: Scoped("turn", envelope.Turn), CallId: Scoped("call", envelope.Call),
            Parent: envelope.Parent is null ? null : Session(envelope.Provider, envelope.Parent),
            Tool: ToolVocabulary.Normalize(envelope.Tool), Paths: changed is null ? null : [changed],
            TaskId: Scoped("task", envelope.Task), TaskStatus: envelope.Kind != IngressKind.TaskUpdated ? null : envelope.TaskStatus switch
            {
                "pending" => ReportedTaskStatus.Pending,
                "in_progress" => ReportedTaskStatus.InProgress,
                "completed" => ReportedTaskStatus.Completed,
                _ => ReportedTaskStatus.Deleted
            }));
    }

    private SessionKey Session(AgentProvider provider, string value) => new(device, project, provider, Id(provider, "session|" + value));
    private AtlasId Id(AgentProvider provider, string value) => new(new Guid(HMACSHA256.HashData(key,
        Encoding.UTF8.GetBytes($"{device}|{project}|{provider}|{value}")).AsSpan(0, 16)));
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(key);
        paths.Dispose();
    }
}
