// Mirrors src/AgentRunAtlas.Contracts/Dashboard.cs. Null values are omitted by the server.
export interface SourceHealth { source: string; state: string; sessions: number; checkedAt?: string; detail?: string }
export interface SessionCounts { total: number; active: number; idle: number; unknown: number; ended: number; needsAttention: number }
export interface GitSummary { state: string; branch?: string; head?: string; changedEntries: number; branches: number; worktrees: number; checkedAt?: string }
export interface PlanSummary { state: string; title?: string; components: number; tasks: number; tasksDone: number; stale: boolean; error?: string; errorLine?: number }
export interface ProjectSummary {
  id: string; name: string; nodeId?: string; sequence: number; sessions: SessionCounts; lastActivityAt?: string;
  sources: SourceHealth[]; git?: GitSummary; plan?: PlanSummary;
}
export interface NodeInfo {
  id: string; name: string; state: string; lastSeenAt?: string; lastObservationAt?: string; clockSkewSeconds?: number;
  acknowledgedSequence: number; reportedSequence: number; lag: number; gaps: number; agentVersion?: string; reasons: string[];
}
export interface HostStatus {
  product: string; version: string; apiVersion: number; role: string; instanceId: string; platform: string;
  startedAt: string; now: string; projects: ProjectSummary[]; nodes: NodeInfo[];
}
export interface Work {
  kind: string; id: string; status: string; reportedStatus: string; tool?: string; turnId?: string; startedAt?: string;
  sourceAt?: string; observedAt: string; detached: boolean; inferred: boolean; files: string[]; unresolvedFiles: number;
}
export interface Session {
  id: string; provider: string; label: string; status: string; freshness: string; needsAttention: boolean; parentId?: string;
  forkedFromId?: string; lastActivityAt?: string; runningTools: number; failedTools: number; subagents: number; current: Work[];
  tasks?: { pending: number; inProgress: number; completed: number }; compactedWork: number; lateEvents: number; evidence: string;
}
export interface SessionDetail { session: Session; work: Work[]; omittedWork: number }
export interface ProjectSnapshot { project: ProjectSummary; sequence: number; sessions: Session[]; omittedSessions: number }
export interface Activity {
  sequence: number; sessionId: string; provider: string; signal: string; sourceAt?: string; observedAt: string;
  historical: boolean; tool?: string; callId?: string; files: string[];
}
export interface ActivityPage { floor: number; highWatermark: number; next: number; reset: boolean; items: Activity[] }
export interface TimelineSpan { kind: string; tool?: string; status: string; startedAt: string; endedAt?: string }
export interface TimelineLane { sessionId: string; label: string; status: string; spans: TimelineSpan[]; incomplete: boolean }
export interface Timeline { from: string; to: string; lanes: TimelineLane[]; omittedSessions: number }
export interface PlanTask { id: string; title: string; status: string; tech?: string; by?: string; origin: string }
export interface Trail { at: string; evidence: string; sessionId?: string; touches: number }
export interface Component {
  id: string; title: string; provenance: string; status?: string; tech?: string; by?: string; kind?: string; url?: string;
  tasks: PlanTask[]; needs: string[]; links: string[]; files: number; reportedTouches: number; observedTouches: number;
  lastTouchAt?: string; trail: Trail[];
}
export interface Handoff { componentId: string; fromSessionId: string; toSessionId: string; lastFrom: string; firstTo: string; sharedFiles: number }
export interface ComponentMap {
  plan: PlanSummary; components: Component[]; handoffCandidates: Handoff[]; decisions: string[];
  unmappedFiles: number; overlappingFiles: number; truncated: boolean;
}
export interface FileEntry {
  name: string; path: string; directory: boolean; files: number; size: number; lastWriteAt?: string;
  observedChanges: number; reportedWrites: number; componentId?: string;
}
export interface FilePage { prefix: string; entries: FileEntry[]; total: number; nextOffset?: number; complete: boolean; scannedAt?: string }
export interface FileChange { path: string; kind: string; at: string; evidence: string; sessionId?: string; componentId?: string }
export interface FileChanges { items: FileChange[]; truncated: boolean; coverage: string }
export interface GitBranch { name: string; commit: string; remote: boolean; mergedIntoHead: string }
export interface GitWorktree { id: string; current: boolean; branch?: string; commit?: string; detached: boolean; locked: boolean; prunable: boolean }
export interface GitDetail { summary: GitSummary; branches: GitBranch[]; worktrees: GitWorktree[]; historyIncomplete: boolean }

// Mirrors src/AgentRunAtlas.Contracts/Insights.cs.
export interface SourceSpan { commit: string; path: string; blob: string; startLine: number; endLine: number }
export interface SymbolChange { kind: string; symbol: string; symbolKind: string; partial: boolean; before?: SourceSpan; after?: SourceSpan }
export interface FileAnalysis { kind: string; path: string; oldPath?: string; componentId?: string; analysis: string; symbols: SymbolChange[] }
export interface Impact { path: string; componentId?: string; names: string[]; ambiguousNames: boolean }
export interface ChangeAnalysis {
  state: string; against?: string; base?: string; head?: string; files: FileAnalysis[]; impact: Impact[]; filesTruncated: boolean; impactComplete: boolean;
}
export interface SessionRef { id: string; label: string }
export interface Conflict {
  kind: string; certainty: string; confidence: string; files: string[]; fileCount: number; sessions: SessionRef[]; branches: string[]; from?: string; to?: string; reasons: string[];
}
export interface ConflictReport { candidates: Conflict[]; missingEvidence: string[]; truncated: boolean }
export interface ToolMetrics { tool: string; calls: number; completed: number; failed: number; open: number; measured: number; totalSeconds: number; medianSeconds?: number; p95Seconds?: number }
export interface SessionMetrics {
  session: SessionRef; calls: number; failed: number; retriesAfterFailure: number; turns: number; medianTurnSeconds?: number; firstAt?: string; lastAt?: string;
  activeSeconds: number; idleSeconds: number; spanSeconds?: number;
}
export interface LongCall { session: SessionRef; tool?: string; startedAt: string; seconds: number; failed: boolean }
export interface MetricsCoverage { events: number; withoutTime: number; unpaired: number; clockAnomalies: number; sourceGaps: number; truncated: boolean }
export interface Metrics { tools: ToolMetrics[]; sessions: SessionMetrics[]; longest: LongCall[]; coverage: MetricsCoverage }
export interface Evidence {
  sequence: number; id: string; recordedAt: string; kind: string; state: string; provenance: string; commit: string; source: string; reference: string; subject: string;
  taskId?: string; attempt: number; author?: string; artifactSha256?: string; occurredAt?: string; url?: string;
}
export interface EvidencePage { intact: boolean; total: number; firstBadSequence?: number; items: Evidence[]; next?: number }
export interface GateFinding { code: string; subject: string; effect: string; receipt?: number }
export interface Gate { outcome: string; commit: string; taskId?: string; findings: GateFinding[] }
export interface CoordinatedTask {
  id: string; title: string; scope: string[]; state: string; revision: number; lease?: { agent: string; acquiredAt: string; expiresAt: string }; updatedAt: string;
}
export interface TaskHandoff {
  id: string; taskId: string; taskRevision: number; state: string; offeredAt: string; from: string; commit: string; receipts: number[]; blockers: string[]; nextAction: string;
  acceptedBy?: string; acceptedAt?: string;
}
export interface Proposal {
  id: string; taskId: string; state: string; agent: string; kind: string; target: string; reason: string; preview: string; proposedAt: string; approvalExpiresAt?: string; result?: string;
}
export interface Audit { sequence: number; at: string; event: string; subject: string; actor: string; detail?: string }
export interface Coordination { tasks: CoordinatedTask[]; handoffs: TaskHandoff[]; proposals: Proposal[]; allowedActions: string[]; audit: Audit[]; auditIntact: boolean }
