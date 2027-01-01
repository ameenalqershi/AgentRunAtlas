using AgentRunAtlas.Api.Dashboard;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Coordination;
using AgentRunAtlas.Domain;
using AgentRunAtlas.FileSystem;
using AgentRunAtlas.Git;
using AgentRunAtlas.Graph;
using AgentRunAtlas.Host.Insights;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Monitoring;
using AgentRunAtlas.Planning;
using AgentRunAtlas.Providers.Generic;
using AgentRunAtlas.Runtime.Monitoring;
using AgentRunAtlas.Security.Redaction;
using AgentRunAtlas.Verification;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Host.Monitoring;

/// <summary>Everything that observes one approved project. Loops are independent, so an unreadable
/// log does not stop file, plan or Git observation. All access to the project is read-only.</summary>
public sealed partial class ProjectRuntime : IAsyncDisposable
{
    private const int MaxRecentChanges = 2000, MaxPathNames = 250_000;
    private readonly RuntimeOptions options;
    private readonly byte[] ownerKey;
    private readonly string directory;
    private readonly SessionMonitorStore store;
    private readonly IngressJournal ingress;
    private readonly IngressNormalizer normalizer;
    private readonly ProjectPathIdentity identities;
    private readonly PlanCheckpoint planCheckpoint;
    private readonly PlanMonitor plans;
    private readonly ProjectFileMonitor files;
    private readonly FileActivityJournal fileJournal;
    private readonly ReadOnlyGit? git;
    private readonly AtlasState state;
    private readonly EvidenceLedger evidence;
    private readonly CoordinationStore coordination;
    private readonly SourceWatcher[] watchers;
    private readonly SemaphoreSlim sourceGate = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly Dictionary<SessionKey, SessionProjectionState> sessions = [];
    private readonly HashSet<string> retired;
    private readonly Dictionary<AtlasId, string> pathNames = [];
    private readonly Queue<(string Path, FileChangeKind Kind, DateTimeOffset At)> changes = [];
    private Dictionary<string, AtlasId> pathIds = new(StringComparer.Ordinal);
    private IReadOnlyList<ObservedFile>? currentFiles;
    private WatchRefresh? lastRefresh;
    private DateTimeOffset? filesScannedAt, lastFileChange, gitCheckedAt;
    private PlanView? plan;
    private GitObservation? gitView;
    private string gitState = "pending";
    private long sequence;
    private string? runtimeError;
    private Task[] loops = [];

    public ProjectRegistration Registration { get; }
    public string Id => Registration.Id.ToString("D");
    public event Action<ProjectChange>? Changed;

    public ProjectRuntime(ProjectRegistration registration, AtlasState state, RuntimeOptions options, string? gitExecutable)
    {
        (Registration, this.options, this.state) = (registration, options, state);
        ownerKey = state.CopyOwnerKey();
        directory = state.ProjectDirectory(registration.ProjectId);
        var created = new Stack<IDisposable>();
        T Own<T>(T value) where T : IDisposable
        { created.Push(value); return value; }
        try
        {
            store = Own(new SessionMonitorStore(PrivateFiles.Reserve(Path.Combine(directory, "monitor.sqlite")), ownerKey));
            ingress = Own(new IngressJournal(IngressPath(directory), state.DeviceId, registration.ProjectId, ownerKey));
            normalizer = Own(new IngressNormalizer(state.DeviceId, registration.ProjectId, registration.Root, ownerKey));
            identities = Own(new ProjectPathIdentity(ownerKey, state.DeviceId, registration.ProjectId, registration.Root));
            planCheckpoint = Own(new PlanCheckpoint(PrivateFiles.Reserve(Path.Combine(directory, "plan.sqlite")), registration.Id, registration.Root, ownerKey));
            plans = Own(new PlanMonitor(registration.Id, registration.Root, planCheckpoint));
            // Larger trees are scanned by interval. A watcher per directory would exhaust the
            // per-user limit that other tools need.
            files = Own(new ProjectFileMonitor(registration.Root, new WatchPolicy(4096, 200_000, 64,
                [".venv", "venv", "__pycache__", ".tox", ".gradle", ".idea", "target", "coverage", "TestResults", ".mypy_cache", ".pytest_cache", ".terraform", ".turbo", "Pods"], watcherBudget: 64)));
            fileJournal = Own(new FileActivityJournal(PrivateFiles.Reserve(Path.Combine(directory, "files.sqlite")), registration.Id, ownerKey));
            evidence = Own(ProjectStores.Evidence(state, registration.Id, options.Clock));
            coordination = ProjectStores.Coordination(state, registration.Id, options.Clock);
            git = gitExecutable is null ? null : new ReadOnlyGit(gitExecutable);
            retired = ReadRetired();
            watchers = registration.Logs.Select(log => Own(new SourceWatcher(log, registration, state.DeviceId, ownerKey,
                Path.Combine(directory, "journals"), store, options, IsRetired))).ToArray();
            var snapshot = store.ReadSnapshot();
            sequence = snapshot.Sequence;
            foreach (var session in snapshot.Sessions)
                sessions[session.Session] = session;
        }
        catch
        {
            while (created.TryPop(out var item))
                item.Dispose();
            throw;
        }
    }

    public static string IngressPath(string projectDirectory) => PrivateFiles.Reserve(Path.Combine(projectDirectory, "ingress.sqlite"));
    public SessionMonitorStore Store => store;

    public void Start()
    {
        if (loops.Length != 0)
            throw new InvalidOperationException("The project runtime already started.");
        loops = [RunAsync(AdvanceSourcesAsync), RunAsync(ObserveFilesAsync), RunAsync(ObserveGitAsync), RunAsync(ApplyRetentionAsync)];
    }

    private Task RunAsync(Func<CancellationToken, Task<TimeSpan>> step) => Task.Run(async () =>
    {
        while (!stopping.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await step(stopping.Token);
                SetRuntimeError(step, null);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Keep the other loops running and make the failure visible without its message,
                // which could contain a path.
                SetRuntimeError(step, ex.GetType().Name);
                delay = TimeSpan.FromSeconds(5);
            }
            try
            { await Task.Delay(delay, options.Clock, stopping.Token); }
            catch (OperationCanceledException) { return; }
        }
    });

    private readonly Dictionary<string, string> loopErrors = [];
    private void SetRuntimeError(Delegate step, string? error)
    {
        lock (gate)
        {
            if (error is null)
                loopErrors.Remove(step.Method.Name);
            else
                loopErrors[step.Method.Name] = error;
            runtimeError = loopErrors.Count == 0 ? null : string.Join(", ", loopErrors.Values.Distinct().Order(StringComparer.Ordinal));
        }
    }

    private async Task<TimeSpan> AdvanceSourcesAsync(CancellationToken cancellationToken)
    {
        bool more = false;
        await sourceGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var watcher in watchers)
                more |= await watcher.AdvanceAsync(OnCommitted, cancellationToken);
            DrainIngress(cancellationToken);
        }
        finally { sourceGate.Release(); }
        return more ? TimeSpan.FromMilliseconds(1) : options.SourceInterval;
    }

    private void DrainIngress(CancellationToken cancellationToken)
    {
        foreach (var session in ingress.ReadSessions())
        {
            if (IsRetired(session))
                continue;
            var scheduler = new MonitorScheduler(store, [CommittedProviderFeed.Generic(ingress, session)]);
            if (scheduler.Drain(options.Clock.GetUtcNow(), 64, historical: false, cancellationToken).PagesCommitted != 0)
                OnCommitted(session);
        }
    }

    // Only the holder of sourceGate writes to the store, so the state and the sequence agree.
    private void OnCommitted(SessionKey session)
    {
        var state = store.ReadState(session);
        var high = store.ReadActivity(long.MaxValue - 1, 1).HighWatermark;
        lock (gate)
        {
            sessions[session] = state;
            sequence = high;
        }
        Notify();
    }

    private Task<TimeSpan> ObserveFilesAsync(CancellationToken cancellationToken)
    {
        var now = options.Clock.GetUtcNow();
        bool due;
        lock (gate)
            due = filesScannedAt is not { } last || lastRefresh is not { Complete: true } || files.NeedsRefresh ||
                now - last >= (lastRefresh.Coverage == WatchCoverage.NativeHints ? options.FileReconcileInterval : options.FilePollInterval);
        bool changed = false;
        if (due)
        {
            var refresh = files.Refresh();
            if (refresh.Activities.Count != 0)
                _ = RecordFileBatch(refresh);
            var list = refresh.Complete ? files.ReadFiles() : null;
            var ids = list is null ? null : IndexPaths(list);
            lock (gate)
            {
                lastRefresh = refresh;
                filesScannedAt = now;
                if (list is not null)
                {
                    currentFiles = list;
                    pathIds = ids!;
                }
                foreach (var activity in refresh.Activities)
                {
                    changes.Enqueue((activity.RelativePath, activity.Kind, now));
                    if (changes.Count > MaxRecentChanges)
                        changes.Dequeue();
                }
                if (refresh.Activities.Count != 0)
                    lastFileChange = now;
            }
            changed = refresh.Activities.Count != 0;
        }
        var view = plans.Refresh(now, lastFileChange);
        lock (gate)
        {
            changed |= plan is null || plan.Revision != view.Revision || plan.Availability != view.Availability || plan.Stale != view.Stale || plan.Error != view.Error;
            plan = view;
        }
        if (changed)
            Notify();
        return Task.FromResult(options.FileInterval);
    }

    private bool RecordFileBatch(WatchRefresh refresh)
    {
        try
        { return fileJournal.Write(refresh) != JournalWrite.Conflict; }
        catch (SqliteException) { return false; }
    }

    private Dictionary<string, AtlasId> IndexPaths(IReadOnlyList<ObservedFile> list)
    {
        var prior = pathIds;
        var next = new Dictionary<string, AtlasId>(list.Count, StringComparer.Ordinal);
        foreach (var file in list)
            next[file.RelativePath] = prior.TryGetValue(file.RelativePath, out var id) ? id : identities.Create(file.RelativePath);
        lock (gate)
        {
            // Names of deleted files stay known for this run, so an older write can still be shown.
            if (pathNames.Count + next.Count > MaxPathNames)
                pathNames.Clear();
            foreach (var (path, id) in next)
                pathNames[id] = path;
        }
        return next;
    }

    private async Task<TimeSpan> ObserveGitAsync(CancellationToken cancellationToken)
    {
        string state;
        GitObservation? view = null;
        if (git is null)
            state = "gitNotFound";
        else if (!Path.Exists(Path.Combine(Registration.Root, ".git")))
            state = "notRepository";
        else
            try
            {
                view = await git.DiscoverAsync(Registration.Root, Registration.Id, ownerKey, cancellationToken);
                state = "ready";
            }
            catch (GitDiscoveryException) { state = "unavailable"; }
        bool changed;
        lock (gate)
        {
            changed = state != gitState || view?.Head != gitView?.Head || view?.Branch != gitView?.Branch || view?.ChangedEntries != gitView?.ChangedEntries;
            // A failed attempt keeps the last observation, and the state says that it is not current.
            (gitState, gitView, gitCheckedAt) = (state, view ?? (state == "unavailable" ? gitView : null), options.Clock.GetUtcNow());
        }
        if (changed)
            Notify();
        return options.GitInterval;
    }

    private async Task<TimeSpan> ApplyRetentionAsync(CancellationToken cancellationToken)
    {
        var limit = options.Clock.GetUtcNow() - TimeSpan.FromDays(Registration.RetentionDays);
        SessionKey[] expired;
        lock (gate)
            expired = sessions.Values.Where(s => s.LastObservedAt < limit).Select(s => s.Session).ToArray();
        foreach (var session in expired)
            await ForgetAsync(session, retire: false, cancellationToken);
        return options.RetentionInterval;
    }

    /// <summary>Deletes everything that Atlas derived from a session and stops following it. The
    /// provider's own log is not changed. A retired session stays hidden if its log grows again; an
    /// expired one comes back when it becomes active.</summary>
    public async Task<bool> ForgetAsync(SessionKey session, bool retire, CancellationToken cancellationToken = default)
    {
        await sourceGate.WaitAsync(cancellationToken);
        try
        {
            string[] hidden;
            lock (gate)
            {
                if (!sessions.ContainsKey(session))
                    return false;
                if (retire)
                    retired.Add(RetiredKey(session));
                hidden = [.. retired.Order(StringComparer.Ordinal)];
            }
            // Record the decision first. After a crash the session stays hidden and deletion can repeat.
            if (retire)
                PrivateFiles.WriteJson(RetiredPath, hidden);
            store.Delete(session);
            ingress.Delete(session);
            foreach (var watcher in watchers)
                watcher.Forget(session);
            lock (gate)
                sessions.Remove(session);
        }
        finally { sourceGate.Release(); }
        Notify();
        return true;
    }

    public (IngestResult Result, string? Error) Ingest(ReadOnlyMemory<byte> utf8)
    {
        var (envelope, error) = IngressEnvelope.Parse(utf8);
        if (envelope is null)
            return (IngestResult.Accepted, error);
        var observation = normalizer.Normalize(envelope);
        if (IsRetired(observation.Session))
            return (IngestResult.Accepted, "session-deleted");
        return (ingress.Append(observation) switch
        {
            IngressCommit.Committed => IngestResult.Accepted,
            IngressCommit.Replayed => IngestResult.Replayed,
            IngressCommit.Conflict => IngestResult.Conflict,
            _ => IngestResult.Capacity
        }, null);
    }

    private string RetiredPath => Path.Combine(directory, "retired.json");
    private HashSet<string> ReadRetired() => new(PrivateFiles.ReadJson<string[]>(RetiredPath) ?? [], StringComparer.Ordinal);
    private static string RetiredKey(SessionKey session) => $"{session.Provider}|{session.SessionId}";
    private bool IsRetired(SessionKey session)
    {
        lock (gate)
            return retired.Contains(RetiredKey(session));
    }
    private void Notify()
    {
        long current;
        lock (gate)
            current = sequence;
        Changed?.Invoke(new(Id, current));
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        await Task.WhenAll(loops);
        foreach (var watcher in watchers)
            watcher.Dispose();
        fileJournal.Dispose();
        files.Dispose();
        plans.Dispose();
        planCheckpoint.Dispose();
        identities.Dispose();
        normalizer.Dispose();
        ingress.Dispose();
        store.Dispose();
        evidence.Dispose();
        sourceGate.Dispose();
        stopping.Dispose();
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(ownerKey);
    }
}
