using System.Text;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Graph;
using AgentRunAtlas.Providers.Generic;
using AgentRunAtlas.Runtime.Monitoring;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Host.Tests;

public sealed class ComponentTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("atlas-components-").FullName;

    [Theory]
    [InlineData("src/**", "src/a/b.cs", true)]
    [InlineData("src/**", "srcs/a.cs", false)]
    [InlineData("src", "src/a/b.cs", true)]
    [InlineData("**/*.ts", "a/b/c.ts", true)]
    [InlineData("**/*.ts", "c.ts", true)]
    [InlineData("src/*/x?.cs", "src/a/x1.cs", true)]
    [InlineData("src/*/x?.cs", "src/a/b/x1.cs", false)]
    [InlineData("a/**/z/**/q", "a/b/z/c/d/q", true)]
    [InlineData("*.md", "docs/a.md", false)]
    public void Globs_match_whole_segments(string pattern, string path, bool expected) => Assert.Equal(expected, new GlobPattern(pattern).IsMatch(path));

    [Fact]
    public void Hostile_glob_finishes_and_patterns_cannot_leave_the_project()
    {
        Assert.False(new GlobPattern(string.Concat(Enumerable.Repeat("*a", 200)) + "b").IsMatch(new string('a', 4000)));
        Assert.Throws<ArgumentException>(() => new GlobPattern("../other/**"));
    }

    [Fact]
    public void Ownership_prefers_specific_claims_and_handoffs_stay_candidates()
    {
        var mapper = new ComponentMapper([new("api", "API", ["src/**"]), new("auth", "Auth", ["src/auth/**"]), new("docs", "Docs", [])]);
        var now = DateTimeOffset.UnixEpoch.AddDays(20000);
        var map = mapper.Compose(["src/a.cs", "src/auth/b.cs", "other.txt"],
        [
            new("src/auth/b.cs", now, TouchEvidence.Reported, "one"), new("src/auth/b.cs", now.AddMinutes(5), TouchEvidence.Observed),
            new("src/auth/b.cs", now.AddMinutes(10), TouchEvidence.Reported, "two"), new("src/a.cs", now.AddDays(3), TouchEvidence.Reported, "two"),
            new("../outside", now, TouchEvidence.Reported, "one")
        ], TimeSpan.FromHours(1));
        Assert.Equal("auth", mapper.OwnerOf("src/auth/b.cs"));
        Assert.Equal((1, 1), (map.UnmappedFiles, map.OverlappingFiles));
        var handoff = Assert.Single(map.Handoffs);
        Assert.Equal(("auth", "one", "two", 1), (handoff.AreaId, handoff.FromActor, handoff.ToActor, handoff.SharedFiles));
        Assert.Null(map.Areas.Single(a => a.Id == "auth").Trail.Single(t => t.Evidence == TouchEvidence.Observed).Actor);
        // Without a declared file pattern the map falls back to directories and says so.
        var inferred = new ComponentMapper([]).Compose(["src/a.cs", "README.md"], [], TimeSpan.FromHours(1));
        Assert.Equal(["area:(root)", "area:src"], inferred.Areas.Select(a => a.Id));
        Assert.All(inferred.Areas, a => Assert.Equal(AreaProvenance.Inferred, a.Provenance));
    }

    [Theory]
    [InlineData("""{"schema":1,"provider":"generic","session":"s","event":"e","kind":"turn.started"}""", "missing-identifier")]
    [InlineData("""{"schema":2,"provider":"generic","session":"s","event":"e","kind":"session.started"}""", "unsupported-schema")]
    [InlineData("""{"schema":1,"provider":"claudeCode","session":"s","event":"e","kind":"session.started"}""", "unsupported-provider")]
    [InlineData("""{"schema":1,"provider":"pi","session":"s","event":"e","kind":"run.everything"}""", "unsupported-kind")]
    [InlineData("""{"schema":1,"provider":"pi","session":"s","event":"e","kind":"session.started","prompt":"x"}""", "unknown-field")]
    [InlineData("""{"schema":1,"provider":"pi","session":"s","session":"t","event":"e","kind":"session.started"}""", "duplicate-field")]
    [InlineData("""{"schema":1,"provider":"pi","session":"s","event":"e","kind":"session.started","at":"yesterday"}""", "invalid-time")]
    [InlineData("""{"schema":1,"provider":"pi","session":"s","event":"e","kind":"session.started","parent":"s"}""", "invalid-parent")]
    [InlineData("""{"schema":1,"provider":"pi","session":"s","event":"e","kind":"task.updated","task":"t","taskStatus":"great"}""", "invalid-task")]
    [InlineData("""{"schema":1.5,"provider":"pi"}""", "unsupported-schema")]
    [InlineData("nope", "invalid-json")]
    public void Generic_events_are_rejected_with_a_stable_code(string json, string code) => Assert.Equal((null, code), IngressEnvelope.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Ingress_is_durable_bounded_scoped_and_private()
    {
        var (device, project, key) = (new AtlasId(Guid.NewGuid()), new AtlasId(Guid.NewGuid()), new byte[32]);
        var path = Path.Combine(directory, "ingress.sqlite");
        using var normalizer = new IngressNormalizer(device, project, directory, key);
        IngressObservation Event(string id, IngressKind kind, string session = "PRIVATE_SESSION") => normalizer.Normalize(new(AgentProvider.Pi, session, id, kind, null, null, "PRIVATE_CALL", "secret_tool", null, null, null, null));
        SessionKey session;
        using (var journal = new IngressJournal(path, device, project, key, capacity: 2))
        {
            var started = Event("1", IngressKind.ToolStarted);
            session = started.Session;
            Assert.Equal("other", started.Event.Tool);
            Assert.Equal(IngressCommit.Committed, journal.Append(started));
            Assert.Equal(IngressCommit.Replayed, journal.Append(started));
            Assert.Equal(IngressCommit.Conflict, journal.Append(Event("1", IngressKind.ToolFailed)));
            Assert.Equal(IngressCommit.Committed, journal.Append(Event("2", IngressKind.ToolCompleted)));
            Assert.Equal(IngressCommit.Capacity, journal.Append(Event("3", IngressKind.SessionEnded)));
            Assert.Throws<UnauthorizedAccessException>(() => journal.Append(started with { Session = new(device, new(Guid.NewGuid()), AgentProvider.Pi, session.SessionId) }));
        }
        using var reopened = new IngressJournal(path, device, project, key);
        Assert.Equal(session, Assert.Single(reopened.ReadSessions()));
        var page = reopened.ReadCommitted(session, 0);
        Assert.Equal([MonitorSignal.ToolStarted, MonitorSignal.ToolCompleted], page.Events.Select(e => e.Signal));
        Assert.Equal(page.Next, reopened.ReadCommitted(session, page.Next).Next);
        Assert.DoesNotContain("PRIVATE_", Encoding.Latin1.GetString(File.ReadAllBytes(path)));
        using var wrong = new IngressJournal(path, device, project, Enumerable.Repeat((byte)1, 32).ToArray());
        Assert.Throws<InvalidDataException>(() => wrong.ReadCommitted(session, 0));
    }

    [Fact]
    public void Access_sessions_expire_renew_to_a_limit_and_keep_their_scope()
    {
        var clock = new Clock();
        var access = new AccessRegistry(clock);
        var (session, token) = access.Issue(AccessRights.Read, "one");
        Assert.True(session.Allows(AccessRights.Read, "one"));
        Assert.False(session.Allows(AccessRights.Read, "two"));
        Assert.False(session.Allows(AccessRights.Read, null));
        Assert.False(session.Allows(AccessRights.Read | AccessRights.Delete, "one"));
        for (int hour = 0; hour < 11; hour++)
        {
            clock.Now += TimeSpan.FromMinutes(59);
            Assert.NotNull(access.Renew(token));
        }
        clock.Now += TimeSpan.FromMinutes(59);
        Assert.NotNull(access.Authenticate(token));
        clock.Now += TimeSpan.FromMinutes(13);
        Assert.Null(access.Renew(token));
        var code = access.IssueLaunchCode();
        clock.Now += AccessRegistry.LaunchLifetime;
        Assert.Null(access.Redeem(code, AccessRights.Read));
        Assert.Null(access.Authenticate("zz"));
        Assert.False(OwnerProof.Verify(new byte[32], "b", OwnerProof.Create(new byte[32], "a")));
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(50);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public void Dispose() => Directory.Delete(directory, true);
}
