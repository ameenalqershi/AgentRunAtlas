import { useState } from 'react';
import type { ActivityPage, ProjectSnapshot, Session, SourceHealth, Work } from '../../api/types';
import { useResource } from '../../api/useResource';
import { navigate, projectPath } from '../../app/router';
import { Empty, Link, Loaded, Panel, Status, Time } from '../../ui/components';
import { count, provider, words } from '../../ui/format';
import { ActivityList } from './ActivityList';
import { SessionDetailView } from './SessionDetailView';
import { TimelineView } from './TimelineView';

const FILTERS = ['all', 'active', 'attention', 'idle', 'unknown', 'ended'] as const;
type Filter = (typeof FILTERS)[number];
const MEANING: Record<Filter, string> = {
  all: 'Every session in retention', active: 'The agent reported work that has not ended', attention: 'The agent waits for a person',
  idle: 'The last turn stopped. The session did not report its end.', unknown: 'No recent report. The agent may have stopped without saying so.', ended: 'The session reported its end',
};
const matches = (session: Session, filter: Filter) => filter === 'all' || (filter === 'attention' ? session.needsAttention : filter === 'idle' ? session.status === 'idle' || session.status === 'discovered' : session.status === filter);

export function SessionsView({ project, selected }: { project: string; selected: string | undefined }) {
  const snapshot = useResource<ProjectSnapshot>(`/projects/${project}/snapshot`, project);
  const [filter, setFilter] = useState<Filter>('all');
  return (
    <Loaded resource={snapshot} what="sessions">
      {(data) => {
        const counts = data.project.sessions;
        const numbers: Record<Filter, number> = { all: counts.total, active: counts.active, attention: counts.needsAttention, idle: counts.idle, unknown: counts.unknown, ended: counts.ended };
        const sessions = data.sessions.filter((s) => matches(s, filter));
        return (
          <>
            <div className="heading"><h1>{data.project.name}</h1><Sources sources={data.project.sources} /></div>
            <div className="tiles" role="group" aria-label="Filter sessions">
              {FILTERS.map((name) => (
                <button type="button" key={name} className="tile" aria-pressed={filter === name} title={MEANING[name]} onClick={() => setFilter(name)}>
                  <span>{name === 'attention' ? 'Needs attention' : words(name)}</span><strong>{numbers[name]}</strong>
                </button>
              ))}
            </div>
            {data.sessions.length > 0 && <TimelineView project={project} />}
            <div className={`split ${selected ? 'selected' : ''}`}>
              <div className="sessions">
                {data.sessions.length === 0 ? <NoSessions sources={data.project.sources} />
                  : sessions.length === 0 ? <Empty title={`No session: ${filter === 'attention' ? 'needs attention' : filter}`}><button type="button" onClick={() => setFilter('all')}>Show all</button></Empty>
                  : <ul className="stack">{sessions.map((s) => <SessionCard key={s.id} project={project} session={s} selected={s.id === selected} />)}</ul>}
                {data.omittedSessions > 0 && <p className="foot">{count(data.omittedSessions, 'older session')} not shown.</p>}
              </div>
              {selected
                ? <SessionDetailView key={selected} project={project} id={selected} onClose={() => navigate(projectPath(project))} />
                : <LatestActivity project={project} sequence={data.sequence} sessions={data.sessions} />}
            </div>
          </>
        );
      }}
    </Loaded>
  );
}

function Sources({ sources }: { sources: SourceHealth[] }) {
  return (
    <details className="sources">
      <summary>{sources.some((s) => ['incomplete', 'capacity', 'rotated', 'error'].includes(s.state)) ? <Status value="incomplete" label="Source problem" /> : <Status value={agentLogs(sources).some((s) => s.state === 'watching') ? 'watching' : 'notFound'} label="Sources" />}</summary>
      <ul>{sources.map((s) => <li key={s.source}><strong>{provider(s.source)}</strong> <Status value={s.state} /> {s.checkedAt && <span className="muted">checked <Time value={s.checkedAt} /></span>}{s.detail && <p className="muted">{s.detail}</p>}</li>)}</ul>
    </details>
  );
}

const agentLogs = (sources: SourceHealth[]) => sources.filter((s) => s.source === 'claude' || s.source === 'codex');

function NoSessions({ sources }: { sources: SourceHealth[] }) {
  const logs = agentLogs(sources);
  return (
    <Empty title="No session yet">
      {logs.length > 0 && logs.every((s) => s.state === 'notApproved')
        ? <>No agent log is approved for this project. Run <code>agentrunatlas projects logs NAME --logs claude,codex</code>.</>
        : <>A session appears when an approved agent works in this project or below it. {logs.map((s) => s.detail).filter(Boolean).join(' ')}</>}
    </Empty>
  );
}

function SessionCard({ project, session, selected }: { project: string; session: Session; selected: boolean }) {
  const tools = session.current.filter((w) => w.kind === 'tool');
  const tasks = session.tasks;
  const total = tasks ? tasks.pending + tasks.inProgress + tasks.completed : 0;
  return (
    <li className={`card session ${selected ? 'current' : ''}`} data-session={session.id}>
      <div className="row between">
        <Link to={projectPath(project, 'sessions', session.id)} className="cover" aria-current={selected ? 'page' : undefined}><h3>{session.label}</h3></Link>
        <span><Status value={session.status} />{session.needsAttention && <Status value="waiting" label="Needs attention" />}</span>
      </div>
      <p className="muted">
        Last report <Time value={session.lastActivityAt} />
        {session.parentId && ' · subagent session'}
        {session.subagents > 0 && ` · ${count(session.subagents, 'subagent')} running`}
        {session.failedTools > 0 && ` · ${count(session.failedTools, 'failed tool')}`}
        {session.freshness === 'clockUncertain' && ' · clock uncertain'}
      </p>
      {tools.length > 0 && <ul className="tools" aria-label="Running tools">{tools.slice(0, 4).map((w) => <ToolLine key={w.id} work={w} />)}{tools.length > 4 && <li className="muted">and {tools.length - 4} more</li>}</ul>}
      {tasks && total > 0 && (
        <div className="progress" title="Reported by the agent, not checked">
          <progress max={total} value={tasks.completed} aria-label="Reported tasks completed" /><span>{tasks.completed} of {total} tasks reported done</span>
        </div>
      )}
    </li>
  );
}

function ToolLine({ work }: { work: Work }) {
  return <li><code>{work.tool ?? 'tool'}</code> <span className="clip" title={work.files.join('\n')}>{work.files[0] ?? (work.unresolvedFiles > 0 ? 'file outside the current index' : '')}{work.files.length > 1 && ` +${work.files.length - 1}`}</span> {work.startedAt && <span className="muted"><Time value={work.startedAt} /></span>}</li>;
}

function LatestActivity({ project, sequence, sessions }: { project: string; sequence: number; sessions: Session[] }) {
  // The snapshot position is part of the path, so the feed always reaches the state shown beside it.
  const page = useResource<ActivityPage>(`/projects/${project}/activity?after=${Math.max(0, sequence - 60)}&limit=100`, project);
  return (
    <Panel title="Latest activity">
      <Loaded resource={page} what="activity">{(data) => <ActivityList items={data.items} sessions={sessions} project={project} />}</Loaded>
    </Panel>
  );
}
