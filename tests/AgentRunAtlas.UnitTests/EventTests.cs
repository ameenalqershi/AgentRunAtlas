using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using static AgentRunAtlas.UnitTests.DomainTests;

namespace AgentRunAtlas.UnitTests;

public sealed class EventTests
{
    private static AgentEventDto Fixture() => new()
    {
        SchemaMajor = 1,
        SchemaMinor = 0,
        Identity = new EventReferenceDto
        {
            Scope = new SessionScopeDto
            {
                DeviceId = Device.ToString(),
                ProjectId = Project.ToString(),
                Provider = "codex-cli",
                SessionId = Session.ToString()
            },
            SourceId = Other.ToString(),
            Position = 42
        },
        Kind = "session.started",
        OccurredAt = Time,
        IngestedAt = Time.AddSeconds(1),
        SourceTime = "provider",
        Evidence = "reported",
        Confidence = 0.75,
        Privacy = "metadata-only"
    };

    [Fact]
    public void Normalized_event_round_trips_with_explicit_provenance()
    {
        var first = EventNormalizer.Read(EventJson.Serialize(Fixture()));
        Assert.True(first.Accepted);
        var second = EventNormalizer.Read(EventJson.Serialize(EventNormalizer.ToContract(first.Event!)));
        Assert.True(second.Accepted);
        Assert.Equal(first.Event, second.Event);
        Assert.Equal(EvidenceKind.Reported, second.Event!.Evidence.Kind);
        Assert.Equal(EventPrivacy.MetadataOnly, second.Event.Privacy);
    }

    [Fact]
    public void Deduplication_is_stable_and_scoped_to_source_generation_and_position()
    {
        var key = new EventKey(Key(), Other, 42);
        var canonical = key.DedupeKey;
        Assert.Equal(64, key.DedupeKey.Length);
        Assert.Equal(key.DedupeKey, new EventKey(Key(), Other, 42).DedupeKey);
        Assert.NotEqual(key.DedupeKey, new EventKey(Key(AgentProvider.ClaudeCode), Other, 42).DedupeKey);
        Assert.NotEqual(key.DedupeKey, new EventKey(new SessionKey(Device, Other, AgentProvider.CodexCli, Session), Other, 42).DedupeKey);
        Assert.NotEqual(key.DedupeKey, new EventKey(new SessionKey(Other, Project, AgentProvider.CodexCli, Session), Other, 42).DedupeKey);
        Assert.NotEqual(key.DedupeKey, new EventKey(new SessionKey(Device, Project, AgentProvider.CodexCli, Other), Other, 42).DedupeKey);
        Assert.NotEqual(key.DedupeKey, new EventKey(Key(), Session, 42).DedupeKey);
        Assert.NotEqual(key.DedupeKey, new EventKey(Key(), Other, 43).DedupeKey);
        Assert.Throws<ArgumentOutOfRangeException>(() => new EventKey(Key(), Other, -1));
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            Assert.Equal(canonical, new EventKey(Key(), Other, 42).DedupeKey);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void Future_minor_fields_and_unknown_kinds_are_dropped_without_retaining_secrets()
    {
        const string marker = "SYNTHETIC_SECRET_DO_NOT_RETAIN";
        var node = JsonNode.Parse(EventJson.Serialize(Fixture()))!.AsObject();
        node["schemaMinor"] = 7;
        node["kind"] = "future.event";
        node["rawPayload"] = new JsonObject { ["prompt"] = marker };
        node["identity"]!["scope"]!["credentials"] = marker;
        var result = EventNormalizer.Read(Encoding.UTF8.GetBytes(node.ToJsonString()));
        Assert.True(result.Accepted);
        Assert.Equal(EventKind.Unknown, result.Event!.Kind);
        Assert.Equal(7, result.Event.Version.Minor);
        var output = Encoding.UTF8.GetString(EventJson.Serialize(EventNormalizer.ToContract(result.Event)));
        Assert.DoesNotContain(marker, output);
        Assert.DoesNotContain("rawPayload", output);
        Assert.DoesNotContain("future.event", output);
        Assert.Contains("\"kind\":\"unknown\"", output);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 0)]
    [InlineData(1, -1)]
    public void Unsupported_schema_is_explicitly_rejected(int major, int minor)
    {
        var result = EventNormalizer.FromContract(Fixture() with { SchemaMajor = major, SchemaMinor = minor });
        Assert.Equal(EventRejection.UnsupportedVersion, result.Rejection);
        Assert.Null(result.Event);
    }

    [Fact]
    public void Tool_identity_and_links_round_trip_without_collapsing_run_turn_or_call()
    {
        var fixture = Fixture();
        var result = EventNormalizer.FromContract(fixture with
        {
            Kind = "tool.started",
            RunId = Device.ToString(),
            TurnId = Project.ToString(),
            ToolId = Session.ToString(),
            CallId = Other.ToString(),
            Correlation = fixture.Identity with { Position = 40 },
            Causation = fixture.Identity with { Position = 41 }
        });
        Assert.True(result.Accepted);
        var value = result.Event!;
        Assert.Equal(Device, value.Run!.RunId);
        Assert.Equal(Project, value.Turn!.TurnId);
        Assert.Equal(Session, value.ToolCall!.ToolId);
        Assert.Equal(Other, value.ToolCall.CallId);
        Assert.Equal(value, EventNormalizer.Read(EventJson.Serialize(EventNormalizer.ToContract(value))).Event);
    }

    [Theory]
    [InlineData("run.started")]
    [InlineData("run.completed")]
    [InlineData("run.failed")]
    [InlineData("turn.started")]
    [InlineData("turn.completed")]
    [InlineData("tool.started")]
    [InlineData("tool.completed")]
    [InlineData("tool.failed")]
    public void Contextual_event_requires_its_identity(string kind) =>
        Assert.Equal(EventRejection.InvalidMetadata, EventNormalizer.FromContract(Fixture() with { Kind = kind }).Rejection);

    [Fact]
    public void Orphan_context_cross_session_links_and_self_causation_are_rejected()
    {
        var fixture = Fixture();
        var foreign = fixture.Identity with { Scope = fixture.Identity.Scope with { SessionId = Other.ToString() } };
        var invalid = new[]
        {
            fixture with { TurnId = Other.ToString() },
            fixture with { ToolId = Other.ToString() },
            fixture with { CallId = Other.ToString() },
            fixture with { ToolId = Other.ToString(), CallId = Session.ToString() },
            fixture with { Correlation = foreign }, fixture with { Causation = foreign },
            fixture with { Causation = fixture.Identity },
            fixture with { Identity = fixture.Identity with { Scope = null! } },
            fixture with { Identity = null! }
        };
        foreach (var dto in invalid)
            Assert.Equal(EventRejection.InvalidMetadata, EventNormalizer.FromContract(dto).Rejection);
        var key = new EventKey(Key(), Other, 42);
        var run = new RunKey(Key(AgentProvider.ClaudeCode), Other);
        Assert.Throws<ArgumentException>(() => new AgentEvent(SchemaVersion.Current, key, EventKind.Unknown,
            new EventTimes(null, Time, SourceTimeKind.Unknown), new EventEvidence(EvidenceKind.Unknown), run));
        var localRun = new RunKey(Key(), Other);
        Assert.Throws<ArgumentException>(() => new AgentEvent(SchemaVersion.Current, key, EventKind.Unknown,
            new EventTimes(null, Time, SourceTimeKind.Unknown), new EventEvidence(EvidenceKind.Unknown), localRun,
            new TurnKey(new RunKey(Key(), Session), Device)));
    }

    [Fact]
    public void Timestamp_provenance_preserves_missing_time_and_provider_clock_skew()
    {
        var fixture = Fixture();
        var missing = EventNormalizer.FromContract(fixture with { OccurredAt = null, SourceTime = "unknown" });
        Assert.True(missing.Accepted);
        Assert.Null(missing.Event!.Times.OccurredAt);
        var skewed = EventNormalizer.FromContract(fixture with { OccurredAt = Time.AddDays(1) });
        Assert.True(skewed.Accepted);
        Assert.Equal(Time.AddDays(1), skewed.Event!.Times.OccurredAt);
        var utc = EventNormalizer.FromContract(fixture with { OccurredAt = Time.ToOffset(TimeSpan.FromHours(3)) });
        Assert.Equal(TimeSpan.Zero, utc.Event!.Times.OccurredAt!.Value.Offset);
        Assert.Equal(EventRejection.InvalidMetadata, EventNormalizer.FromContract(fixture with { SourceTime = "unknown" }).Rejection);
        Assert.Equal(EventRejection.InvalidMetadata, EventNormalizer.FromContract(fixture with { OccurredAt = null }).Rejection);
        Assert.Equal(EventRejection.InvalidMetadata, EventNormalizer.FromContract(fixture with { OccurredAt = Time.AddDays(1), SourceTime = "host" }).Rejection);
        Assert.Equal(EventRejection.InvalidMetadata, EventNormalizer.FromContract(fixture with { IngestedAt = default }).Rejection);
    }

    [Fact]
    public void Invalid_metadata_never_becomes_verified_evidence_or_raw_content()
    {
        var fixture = Fixture();
        var invalid = new[]
        {
            fixture with { Evidence = "verified" }, fixture with { Evidence = "future" },
            fixture with { Evidence = "unknown", Confidence = 1 }, fixture with { Privacy = "raw" },
            fixture with { Confidence = double.NaN }, fixture with { Confidence = double.PositiveInfinity },
            fixture with { Confidence = -0.01 }, fixture with { Confidence = 1.01 },
            fixture with { Kind = "<script>" }, fixture with { Kind = new string('a', 65) },
            fixture with { Kind = null! }, fixture with { SourceTime = "future" },
            fixture with { Identity = fixture.Identity with { Position = -1 } },
            fixture with { Identity = fixture.Identity with { SourceId = "SYNTHETIC_SECRET" } },
            fixture with { Identity = fixture.Identity with { Scope = fixture.Identity.Scope with { Provider = "future" } } }
        };
        foreach (var dto in invalid)
        {
            var result = EventNormalizer.FromContract(dto);
            Assert.False(result.Accepted);
            Assert.Null(result.Event);
            Assert.Equal(EventRejection.InvalidMetadata, result.Rejection);
            Assert.DoesNotContain("SYNTHETIC_SECRET", result.ToString());
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{invalid}")]
    [InlineData("{\"schemaMajor\":1,\"schemaMajor\":2}")]
    public void Malformed_or_missing_required_json_is_rejected(string json) =>
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(Encoding.UTF8.GetBytes(json)).Rejection);

    [Fact]
    public void Duplicate_properties_missing_required_fields_and_offsetless_times_are_rejected()
    {
        var json = Encoding.UTF8.GetString(EventJson.Serialize(Fixture()));
        var duplicate = json.Replace("\"position\":42", "\"position\":41,\"position\":42", StringComparison.Ordinal);
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(Encoding.UTF8.GetBytes(duplicate)).Rejection);
        var missing = JsonNode.Parse(json)!.AsObject();
        missing.Remove("schemaMinor");
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(Encoding.UTF8.GetBytes(missing.ToJsonString())).Rejection);
        var timestamp = JsonNode.Parse(json)!;
        timestamp["occurredAt"] = "2026-12-11T00:00:00";
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(Encoding.UTF8.GetBytes(timestamp.ToJsonString())).Rejection);
    }

    [Fact]
    public void Input_bytes_and_nesting_are_bounded_before_normalization()
    {
        Assert.Equal(EventRejection.InputTooLarge, EventNormalizer.Read(new byte[EventJson.MaxBytes + 1]).Rejection);
        var json = Encoding.UTF8.GetString(EventJson.Serialize(Fixture()));
        var nested = json[..^1] + ",\"extra\":" + new string('[', 20) + "0" + new string(']', 20) + "}";
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(Encoding.UTF8.GetBytes(nested)).Rejection);
        var bytes = EventJson.Serialize(Fixture());
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(bytes.AsMemory(0, bytes.Length - 1)).Rejection);
    }

    [Theory]
    [InlineData("{\"\\uD800\":0}")]
    [InlineData("{\"kind\":\"\\uDC00\"}")]
    public void Invalid_unicode_does_not_escape_the_rejection_boundary(string json) =>
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(Encoding.UTF8.GetBytes(json)).Rejection);

    [Fact]
    public void Invalid_utf8_and_deterministic_corruptions_do_not_crash_normalization()
    {
        byte[] invalid = [(byte)'{', (byte)'"', 0xff, (byte)'"', (byte)':', (byte)'0', (byte)'}'];
        Assert.Equal(EventRejection.InvalidJson, EventNormalizer.Read(invalid).Rejection);
        var fixture = EventJson.Serialize(Fixture());
        var random = new Random(42);
        for (var i = 0; i < 256; i++)
        {
            var corrupted = (byte[])fixture.Clone();
            corrupted[random.Next(corrupted.Length)] = (byte)random.Next(256);
            var result = EventNormalizer.Read(corrupted);
            Assert.True(result.Accepted || result.Event is null);
        }
    }
}
