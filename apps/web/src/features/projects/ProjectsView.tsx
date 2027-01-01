import { useState } from 'react';
import type { HostStatus, ProjectSummary } from '../../api/types';
import { projectPath } from '../../app/router';
import { Empty, Link, Status, Time } from '../../ui/components';
import { count, words } from '../../ui/format';

export function ProjectsView({ status }: { status: HostStatus }) {
  const [filter, setFilter] = useState('');
  const projects = status.projects.filter((p) => p.name.toLowerCase().includes(filter.trim().toLowerCase()));
  const nodes = new Map(status.nodes.map((n) => [n.id, n.name]));
  return (
    <>
      <div className="heading">
        <h1>Projects</h1>
        {status.projects.length > 5 && <input type="search" aria-label="Filter projects" placeholder="Filter" value={filter} onChange={(e) => setFilter(e.target.value)} />}
      </div>
      {status.projects.length === 0 ? <Empty title="No project yet">{status.role === 'hub' ? 'Projects appear when an approved node sends data.' : <>Run <code>agentrunatlas watch PATH</code> to approve a project.</>}</Empty>
        : projects.length === 0 ? <Empty title="No project matches the filter" />
        : <ul className="cards">{projects.map((p) => <ProjectCard key={p.id} project={p} node={p.nodeId ? nodes.get(p.nodeId) : undefined} />)}</ul>}
      <p className="foot">{status.product} {status.version} on {status.platform}. Started <Time value={status.startedAt} />.</p>
    </>
  );
}

function ProjectCard({ project, node }: { project: ProjectSummary; node: string | undefined }) {
  const { sessions } = project;
  const trouble = project.sources.filter((s) => ['incomplete', 'capacity', 'rotated', 'error'].includes(s.state));
  return (
    <li className="card">
      <Link to={projectPath(project.id)} className="cover"><h2>{project.name}</h2></Link>
      {node && <p className="muted">on {node}</p>}
      <p>{sessions.active > 0 ? <Status value="active" label={`${sessions.active} active`} /> : <Status value="idle" label="No active session" />}
        {sessions.needsAttention > 0 && <Status value="waiting" label={`${sessions.needsAttention} needs attention`} />}</p>
      <dl className="facts">
        <div><dt>Sessions</dt><dd>{sessions.total}</dd></div>
        <div><dt>Last activity</dt><dd><Time value={project.lastActivityAt} /></dd></div>
        {project.git?.branch && <div><dt>Branch</dt><dd className="clip" title={project.git.branch}>{project.git.branch}</dd></div>}
        {project.plan && project.plan.tasks > 0 && <div><dt>Plan tasks</dt><dd>{project.plan.tasksDone} of {project.plan.tasks} done</dd></div>}
      </dl>
      {trouble.length > 0 && <p className="muted"><span aria-hidden="true">▲</span> {count(trouble.length, 'source')} with a problem: {trouble.map((s) => `${s.source} ${words(s.state).toLowerCase()}`).join(', ')}</p>}
    </li>
  );
}
