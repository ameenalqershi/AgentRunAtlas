using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentRunAtlas.Domain;

public enum EventKind
{
    Unknown, SessionStarted, SessionIdle, SessionStopped,
    RunStarted, RunCompleted, RunFailed, TurnStarted, TurnCompleted,
    ToolStarted, ToolCompleted, ToolFailed
}

// Verification requires the future evidence ledger; it cannot be asserted by a source event.
public enum EvidenceKind { Unknown, Reported, Observed, Inferred }
public enum SourceTimeKind { Unknown, ProviderReported, HostObserved }
public enum EventPrivacy { MetadataOnly }

public sealed record SchemaVersion
{
    public const int SupportedMajor = 1;
    public static SchemaVersion Current { get; } = new(1, 0);
    public int Major { get; }
    public int Minor { get; }

    public SchemaVersion(int major, int minor)
    {
        if (major != SupportedMajor || minor < 0)
            throw new ArgumentException("The event schema version is not supported.");
        (Major, Minor) = (major, minor);
    }
}

/// <summary>A source generation and record position within a fully scoped session.</summary>
public sealed record EventKey
{
    public SessionKey Session { get; }
    public AtlasId SourceId { get; }
    public long Position { get; }

    public EventKey(SessionKey session, AtlasId sourceId, long position)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sourceId);
        if (position < 0)
            throw new ArgumentOutOfRangeException(nameof(position));
        (Session, SourceId, Position) = (session, sourceId, position);
    }

    // Versioned canonical encoding: fixed UUID formats, numeric provider and invariant position.
    public string DedupeKey => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Create(CultureInfo.InvariantCulture,
            $"v1|{Session.DeviceId}|{Session.ProjectId}|{(int)Session.Provider}|{Session.SessionId}|{SourceId}|{Position}"))));
}

public sealed record EventTimes
{
    public DateTimeOffset? OccurredAt { get; }
    public DateTimeOffset IngestedAt { get; }
    public SourceTimeKind SourceKind { get; }

    public EventTimes(DateTimeOffset? occurredAt, DateTimeOffset ingestedAt, SourceTimeKind sourceKind)
    {
        if (!Enum.IsDefined(sourceKind))
            throw new ArgumentOutOfRangeException(nameof(sourceKind));
        if ((occurredAt is null) != (sourceKind == SourceTimeKind.Unknown))
            throw new ArgumentException("Source timestamp and its provenance must agree.");
        OccurredAt = occurredAt is { } timestamp ? Lifecycle.Timestamp(timestamp) : null;
        IngestedAt = Lifecycle.Timestamp(ingestedAt);
        SourceKind = sourceKind;
        if (sourceKind == SourceTimeKind.HostObserved && OccurredAt > IngestedAt)
            throw new ArgumentException("Host observation cannot follow ingestion.");
        // Provider clocks may be skewed. Never substitute ingestion time for missing source time.
    }
}

public sealed record EventEvidence
{
    public EvidenceKind Kind { get; }
    public double? Confidence { get; }

    public EventEvidence(EvidenceKind kind, double? confidence = null)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (confidence is { } value && (!double.IsFinite(value) || value is < 0 or > 1))
            throw new ArgumentOutOfRangeException(nameof(confidence));
        if (kind == EvidenceKind.Unknown && confidence is not null)
            throw new ArgumentException("Unknown evidence has no confidence score.");
        (Kind, Confidence) = (kind, confidence);
    }
}

/// <summary>Allowlisted metadata only: no prompt, output, arguments, path or raw payload slot.</summary>
public sealed record AgentEvent
{
    public SchemaVersion Version { get; }
    public EventKey Key { get; }
    public EventKind Kind { get; }
    public EventTimes Times { get; }
    public EventEvidence Evidence { get; }
    public EventPrivacy Privacy => EventPrivacy.MetadataOnly;
    public RunKey? Run { get; }
    public TurnKey? Turn { get; }
    public ToolCallKey? ToolCall { get; }
    public EventKey? Correlation { get; }
    public EventKey? Causation { get; }

    public AgentEvent(SchemaVersion version, EventKey key, EventKind kind, EventTimes times,
        EventEvidence evidence, RunKey? run = null, TurnKey? turn = null,
        ToolCallKey? toolCall = null, EventKey? correlation = null, EventKey? causation = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(times);
        ArgumentNullException.ThrowIfNull(evidence);
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (run is not null && run.Session != key.Session || turn is not null && turn.Run != run
            || toolCall is not null && toolCall.Turn != turn)
            throw new ArgumentException("Event context must belong to the same session, run and turn.");
        if (correlation is not null && correlation.Session != key.Session
            || causation is not null && causation.Session != key.Session)
            throw new ArgumentException("Event links cannot cross session boundaries.");
        if (causation == key)
            throw new ArgumentException("An event cannot cause itself.");
        if (kind is EventKind.RunStarted or EventKind.RunCompleted or EventKind.RunFailed && run is null)
            throw new ArgumentException("A run event requires run identity.");
        if (kind is EventKind.TurnStarted or EventKind.TurnCompleted && turn is null)
            throw new ArgumentException("A turn event requires turn identity.");
        if (kind is EventKind.ToolStarted or EventKind.ToolCompleted or EventKind.ToolFailed && toolCall is null)
            throw new ArgumentException("A tool event requires tool and call identity.");
        (Version, Key, Kind, Times, Evidence, Run, Turn, ToolCall, Correlation, Causation) =
            (version, key, kind, times, evidence, run, turn, toolCall, correlation, causation);
    }
}
