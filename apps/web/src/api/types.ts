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
