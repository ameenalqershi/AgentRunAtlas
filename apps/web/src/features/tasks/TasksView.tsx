import { useState } from 'react';
import type { CoordinatedTask, Coordination, Evidence, EvidencePage, Gate, Proposal, TaskHandoff } from '../../api/types';
import { useResource } from '../../api/useResource';
import { Empty, Loaded, Panel, Provenance, Status, Time } from '../../ui/components';
import { count, words } from '../../ui/format';
import { say } from '../insights/text';

/** Shows coordination and evidence. Approval is not offered here: it needs the terminal. */
export function TasksView({ project }: { project: string }) {
  const coordination = useResource<Coordination>(`/projects/${project}/coordination`, project);
  const [task, setTask] = useState<string>();
  return (
    <>
      <div className="heading"><h1>Tasks and evidence</h1></div>
      <Loaded resource={coordination} what="tasks">{(data) => (
        <>
          {!data.auditIntact && <div className="notice critical" role="alert"><span aria-hidden="true">✕</span> The audit record was changed outside Atlas. Do not rely on it.</div>}
          <div className="split">
            <div className="stack">
              <Proposals items={data.proposals.filter((p) => p.state === 'proposed')} />
              <Panel title={count(data.tasks.length, 'task')}>
                {data.tasks.length === 0 ? <Empty title="No coordinated task yet">Add one with <code>agentrunatlas tasks add ID --title TEXT --scope PATTERN</code>.</Empty>
                  : <ul className="stack">{data.tasks.map((t) => <TaskItem key={t.id} task={t} selected={t.id === task} onSelect={() => setTask(t.id === task ? undefined : t.id)} handoffs={data.handoffs.filter((h) => h.taskId === t.id)} />)}</ul>}
              </Panel>
              <History data={data} />
            </div>
            <div className="stack">
              <GatePanel project={project} task={task} />
              <EvidencePanel key={task ?? ''} project={project} task={task} />
            </div>
          </div>
        </>
      )}</Loaded>
    </>
  );
}

function Proposals({ items }: { items: Proposal[] }) {
  if (items.length === 0) return null;
  return (
    <Panel title={`${count(items.length, 'action')} waiting for approval`}>
      <ul className="stack">{items.map((p) => (
        <li key={p.id} className="item"><strong className="breaks">{p.preview}</strong><p className="muted">{p.agent} for {p.taskId}: {p.reason}</p><p className="muted">To decide, run <code>agentrunatlas actions approve {p.id.slice(0, 8)}</code> or <code>agentrunatlas actions deny {p.id.slice(0, 8)}</code>.</p></li>
      ))}</ul>
    </Panel>
  );
}

function TaskItem({ task, selected, onSelect, handoffs }: { task: CoordinatedTask; selected: boolean; onSelect: () => void; handoffs: TaskHandoff[] }) {
  const open = handoffs.find((h) => h.state === 'offered');
  return (
    <li className="item" data-task={task.id}>
      <div className="row between wrap"><button type="button" className="text flush" aria-pressed={selected} onClick={onSelect}><strong>{task.id}</strong> {task.title}</button><Status value={task.state} /></div>
      <p className="muted">{task.lease ? <>Held by <strong>{task.lease.agent}</strong>, lease ends <Time value={task.lease.expiresAt} /></> : task.state === 'open' ? 'Free to claim' : <>Closed <Time value={task.updatedAt} /></>} · <span className="mono breaks">{task.scope.join(' ')}</span></p>
      {open && <div className="muted"><p>Handoff from <strong>{open.from}</strong> at <span className="mono">{open.commit.slice(0, 10)}</span>: {open.nextAction}</p>{open.blockers.length > 0 && <p>Blocked by: {open.blockers.join('; ')}</p>}</div>}
    </li>
  );
}

function GatePanel({ project, task }: { project: string; task: string | undefined }) {
  const gate = useResource<Gate>(`/projects/${project}/gate${task ? `?task=${encodeURIComponent(task)}` : ''}`, project);
  return (
    <Panel title={task ? `Acceptance of ${task}` : 'Acceptance'}>
      {gate.error?.status === 404 ? <p className="muted">There is no current commit to check.</p> : <Loaded resource={gate} what="acceptance">{(data) => (
        <>
          <p><Status value={data.outcome === 'qualified' ? 'passed' : data.outcome} label={words(data.outcome)} /> <span className="muted">for commit <span className="mono">{data.commit.slice(0, 12)}</span></span></p>
          <ul className="plain">{data.findings.map((f, i) => <li key={i}><Status value={f.effect === 'satisfies' ? 'passed' : f.effect === 'rejects' ? 'failed' : 'pending'} label={say(f.code)} /> {!say(f.code).includes(f.subject) && <span className="muted">{f.subject}</span>}</li>)}</ul>
          <p className="foot">Only evidence of this exact commit counts. This result never closes a task.</p>
        </>
      )}</Loaded>}
    </Panel>
  );
}

function EvidencePanel({ project, task }: { project: string; task: string | undefined }) {
  const [before, setBefore] = useState<number>();
  const page = useResource<EvidencePage>(`/projects/${project}/evidence?limit=25${task ? `&task=${encodeURIComponent(task)}` : ''}${before ? `&before=${before}` : ''}`, project);
  return (
    <Panel title="Evidence">
      <Loaded resource={page} what="evidence">{(data) => !data.intact ? <div className="notice critical" role="alert"><span aria-hidden="true">✕</span> The evidence ledger was changed at receipt {data.firstBadSequence}. Nothing in it can be trusted.</div>
        : data.items.length === 0 ? <Empty title="No evidence">Add it with <code>agentrunatlas evidence add</code> or <code>agentrunatlas evidence sync</code>.</Empty> : (
          <>
            <ul className="activity">{data.items.map((e) => <EvidenceItem key={e.sequence} item={e} />)}</ul>
            <div className="actions">{before && <button type="button" onClick={() => setBefore(undefined)}>Newest</button>}{data.next && <button type="button" onClick={() => setBefore(data.next)}>Older</button>}</div>
          </>
        )}</Loaded>
    </Panel>
  );
}

function EvidenceItem({ item }: { item: Evidence }) {
  return (
    <li>
      <div><Status value={item.state} /> {item.url ? <a href={item.url} target="_blank" rel="noreferrer">{item.subject}</a> : <span className="breaks">{item.subject}</span>}<Provenance value={item.provenance} /></div>
      <span className="muted">{words(item.kind)} · <span className="mono">{item.commit.slice(0, 10)}</span>{item.taskId && ` · ${item.taskId}`} · {item.source} · <Time value={item.occurredAt ?? item.recordedAt} /></span>
      {item.artifactSha256 && <span className="muted mono breaks">sha256 {item.artifactSha256}</span>}
    </li>
  );
}

function History({ data }: { data: Coordination }) {
  const decided = data.proposals.filter((p) => p.state !== 'proposed');
  if (decided.length + data.audit.length === 0) return null;
  return (
    <Panel title="History">
      <p className="muted">{data.allowedActions.length === 0 ? 'Agents cannot propose any action.' : `Agents can propose: ${data.allowedActions.join(', ')}.`}</p>
      {decided.length > 0 && <ul className="plain">{decided.slice(0, 10).map((p) => <li key={p.id}><Status value={p.state === 'executed' ? 'passed' : p.state} label={words(p.state)} /> <span className="breaks">{p.preview}</span></li>)}</ul>}
      <div className="scroll limited" tabIndex={0} role="region" aria-label="Audit"><table>
        <thead><tr><th scope="col">When</th><th scope="col">Event</th><th scope="col">Subject</th><th scope="col">By</th></tr></thead>
        <tbody>{data.audit.map((a) => <tr key={a.sequence}><td><Time value={a.at} /></td><td>{a.event.replace('.', ' ')}</td><td className="mono breaks">{a.subject}{a.detail && <div className="muted">{a.detail}</div>}</td><td>{a.actor}</td></tr>)}</tbody>
      </table></div>
    </Panel>
  );
}
