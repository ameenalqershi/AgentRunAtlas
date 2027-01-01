import { Background, Controls, Handle, MarkerType, Position, ReactFlow, type Edge, type Node, type NodeProps } from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import { memo, useMemo, useState } from 'react';
import type { Component, ComponentMap } from '../../api/types';
import { useResource } from '../../api/useResource';
import { navigate, projectPath } from '../../app/router';
import { Empty, Link, Loaded, Panel, Provenance, Status, Time } from '../../ui/components';
import { count } from '../../ui/format';
import { edgesOf, heat, hiddenBy, layout, NODE_HEIGHT, NODE_WIDTH } from './layout';

type MapNode = Node<{ component: Component; heat: number; dependents: number; collapsed: boolean; toggle: (id: string) => void }, 'component'>;
const touches = (c: Component) => c.reportedTouches + c.observedTouches;

export function MapView({ project, selected }: { project: string; selected: string | undefined }) {
  const map = useResource<ComponentMap>(`/projects/${project}/map`, project);
  return <Loaded resource={map} what="components">{(data) => <MapContent project={project} map={data} selected={selected} />}</Loaded>;
}

function MapContent({ project, map, selected }: { project: string; map: ComponentMap; selected: string | undefined }) {
  const [filter, setFilter] = useState('');
  const [asList, setAsList] = useState(() => matchMedia('(max-width: 720px)').matches);
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(new Set());
  const { nodes, edges, hidden } = useMemo(() => {
    const all = edgesOf(map.components);
    const hidden = hiddenBy(map.components, all, collapsed);
    const text = filter.trim().toLowerCase();
    const shown = new Map(map.components.filter((c) => !hidden.has(c.id) && (!text || `${c.id} ${c.title} ${c.tech ?? ''}`.toLowerCase().includes(text))).map((c) => [c.id, c]));
    const max = Math.max(0, ...map.components.map(touches));
    const toggle = (id: string) => setCollapsed((old) => {
      const next = new Set(old);
      if (!next.delete(id)) next.add(id);
      return next;
    });
    // Areas without edges form a plain grid. Four columns keep its text readable at the first zoom level.
    const nodes = layout(map.components, all, all.length === 0 ? 4 : 6).filter((p) => shown.has(p.id)).map((p): MapNode => {
      const component = shown.get(p.id)!;
      return {
        id: p.id, type: 'component', position: { x: p.x, y: p.y }, width: NODE_WIDTH, height: NODE_HEIGHT, selected: p.id === selected,
        ariaLabel: `${component.title}, ${component.status ?? 'no status'}, ${count(touches(component), 'recent file touch', 'recent file touches')}`,
        data: { component, heat: heat(touches(component), max), collapsed: collapsed.has(p.id), toggle, dependents: all.filter((e) => e.to === p.id && e.kind === 'needs' && !e.cyclic).length },
      };
    });
    const edges = all.filter((e) => shown.has(e.from) && shown.has(e.to)).map((e): Edge => ({
      id: `${e.kind}:${e.from}>${e.to}`, source: e.kind === 'needs' ? e.to : e.from, target: e.kind === 'needs' ? e.from : e.to,
      className: `${e.kind} ${e.cyclic ? 'cyclic' : ''}`, markerEnd: { type: MarkerType.ArrowClosed, color: 'var(--ink-2)' }, ...(e.cyclic ? { label: 'cycle' } : {}),
    }));
    return { nodes, edges, hidden };
  }, [map, filter, collapsed, selected]);
  const component = map.components.find((c) => c.id === selected);
  const open = (id: string) => navigate(projectPath(project, 'map', id));
  const plan = map.plan;

  return (
    <>
      <div className="heading">
        <h1>{plan.title ?? 'Component map'}</h1>
        <div className="row wrap">
          <input type="search" aria-label="Filter components" placeholder="Filter components" value={filter} onChange={(e) => setFilter(e.target.value)} />
          <button type="button" aria-pressed={asList} onClick={() => setAsList(!asList)}>{asList ? 'Show map' : 'Show list'}</button>
          {collapsed.size > 0 && <button type="button" onClick={() => setCollapsed(new Set())}>Expand all ({hidden.size} hidden)</button>}
        </div>
      </div>
      {plan.state === 'invalid' && <p className="notice critical" role="status"><span aria-hidden="true">✕</span> PLAN.md has an error{plan.errorLine ? ` on line ${plan.errorLine}` : ''}: {plan.error}. {plan.stale && 'The last valid plan is shown.'}</p>}
      {plan.stale && plan.state !== 'invalid' && plan.state !== 'missing' && <p className="notice warning" role="status"><span aria-hidden="true">▲</span> Files changed after PLAN.md was last updated. The plan may be out of date.</p>}
      {plan.state === 'missing' && <p className="notice">There is no PLAN.md. These areas are inferred from directories. Run <code>agentrunatlas init</code> to preview a starter plan.</p>}
      {map.truncated && <p className="notice warning"><span aria-hidden="true">▲</span> The project is larger than the map limit. Counts are partial.</p>}
      <div className={`split wide ${component ? 'selected' : ''}`}>
        <div>
          {map.components.length === 0 ? <Empty title="No component">The project has no files or plan yet.</Empty>
            : nodes.length === 0 ? <Empty title="No component matches the filter" />
            : asList ? <ComponentList project={project} components={nodes.map((n) => n.data.component)} max={Math.max(0, ...map.components.map(touches))} />
            : (
              <div className="canvas" data-testid="map">
                <ReactFlow nodes={nodes} edges={edges} nodeTypes={NODE_TYPES} onNodeClick={(_, node) => open(node.id)} nodesDraggable={false} nodesConnectable={false} deleteKeyCode={null}
                  onKeyDown={(event) => {
                    const id = (event.target as HTMLElement).closest<HTMLElement>('.react-flow__node')?.dataset.id;
                    if (id && event.key === 'Enter' && (event.target as HTMLElement).tagName !== 'BUTTON') open(id);
                  }}
                  fitView fitViewOptions={{ padding: '24px', maxZoom: 1 }} minZoom={0.1} maxZoom={2} onlyRenderVisibleElements={nodes.length > 200}>
                  <Background gap={24} color="var(--grid)" />
                  <Controls showInteractive={false} />
                </ReactFlow>
              </div>
            )}
          <HeatLegend />
          <p className="foot">Arrows go from a component to those that need it. {map.unmappedFiles > 0 && `${count(map.unmappedFiles, 'file')} without a component. `}{map.overlappingFiles > 0 && `${count(map.overlappingFiles, 'file')} claimed by more than one component; the most specific pattern wins.`}</p>
        </div>
        {component ? <ComponentDetail project={project} component={component} map={map} /> : <Handoffs project={project} map={map} />}
      </div>
    </>
  );
}

const ComponentNode = memo(({ data, selected }: NodeProps<MapNode>) => {
  const c = data.component;
  return (
    <div className={`node heat-${data.heat} ${selected ? 'selected' : ''} ${c.provenance}`}>
      <Handle type="target" position={Position.Top} isConnectable={false} />
      <strong className="clip" title={c.title}>{c.title}</strong>
      <span className="row between">{c.status ? <Status value={c.status} /> : <span className="muted">Inferred area</span>}{c.tasks.length > 0 && <span className="muted">{c.tasks.filter((t) => t.status === 'done').length}/{c.tasks.length}</span>}</span>
      <span className="muted">{touches(c) > 0 ? <>{count(touches(c), 'touch', 'touches')} · <Time value={c.lastTouchAt} /></> : count(c.files, 'file')}</span>
      {data.dependents > 0 && <button type="button" className="fold nodrag nokey" onKeyDown={(event) => {
          // The canvas handles Enter and Space itself, so the button must act on them directly.
          event.stopPropagation();
          if (event.key !== 'Enter' && event.key !== ' ') return;
          event.preventDefault();
          data.toggle(c.id);
        }} aria-expanded={!data.collapsed} aria-label={`${data.collapsed ? 'Expand' : 'Collapse'} dependents of ${c.title}`} onClick={(event) => { event.stopPropagation(); data.toggle(c.id); }}>{data.collapsed ? '+' : '−'}</button>}
      <Handle type="source" position={Position.Bottom} isConnectable={false} />
    </div>
  );
});
const NODE_TYPES = { component: ComponentNode };

export function HeatLegend() {
  return <p className="legend" aria-label="Recent file touches, from none to most"><span>No touch</span>{[0, 1, 2, 3, 4, 5, 6].map((n) => <span key={n} className={`swatch heat-${n}`} />)}<span>Most touches</span></p>;
}

function ComponentList({ project, components, max }: { project: string; components: Component[]; max: number }) {
  return (
    <div className="scroll" tabIndex={0} role="region" aria-label="Components">
      <table>
        <thead><tr><th scope="col">Component</th><th scope="col">State</th><th scope="col" className="num">Files</th><th scope="col" className="num">Touches</th><th scope="col">Last</th></tr></thead>
        <tbody>{components.map((c) => (
          <tr key={c.id}><td><Link to={projectPath(project, 'map', c.id)}>{c.title}</Link></td><td>{c.status ? <Status value={c.status} /> : <Provenance value={c.provenance} />}</td><td className="num">{c.files}</td>
            <td className="num"><span className={`swatch heat-${heat(touches(c), max)}`} aria-hidden="true" /> {touches(c)}</td><td><Time value={c.lastTouchAt} /></td></tr>
        ))}</tbody>
      </table>
    </div>
  );
}

function ComponentDetail({ project, component: c, map }: { project: string; component: Component; map: ComponentMap }) {
  const names = new Map(map.components.map((x) => [x.id, x.title]));
  const jump = (ids: string[]) => ids.map((id, i) => <span key={id}>{i > 0 && ', '}{names.has(id) ? <Link to={projectPath(project, 'map', id)}>{names.get(id)}</Link> : <>{id} (not in the plan)</>}</span>);
  const needed = map.components.filter((x) => x.needs.includes(c.id)).map((x) => x.id);
  return (
    <Panel title={c.title} className="detail" aside={<button type="button" className="text" onClick={() => navigate(projectPath(project, 'map'))}>Close</button>}>
      <p className="row wrap">{c.status && <Status value={c.status} />}<Provenance value={c.provenance} /></p>
      <dl className="facts">
        {c.tech && <div><dt>Technology</dt><dd>{c.tech}</dd></div>}
        {c.by && <div><dt>By</dt><dd>{c.by}</dd></div>}
        {c.kind && <div><dt>Kind</dt><dd>{c.kind}</dd></div>}
        {c.url && <div><dt>Link</dt><dd>{/^https?:\/\//i.test(c.url) ? <a href={c.url} target="_blank" rel="noreferrer noopener">{c.url}</a> : c.url}</dd></div>}
        {c.needs.length > 0 && <div><dt>Needs</dt><dd>{jump(c.needs)}</dd></div>}
        {needed.length > 0 && <div><dt>Needed by</dt><dd>{jump(needed)}</dd></div>}
        {c.links.length > 0 && <div><dt>Related</dt><dd>{jump(c.links)}</dd></div>}
        <div><dt>Files</dt><dd>{c.files}</dd></div>
        <div><dt>Touches</dt><dd>{c.reportedTouches} reported by agents, {c.observedTouches} observed on disk</dd></div>
      </dl>
      {c.tasks.length > 0 && <><h3>Tasks in PLAN.md</h3><ul className="plain">{c.tasks.map((t) => <li key={t.id}><Status value={t.status} /> {t.title}{t.by && <span className="muted"> · {t.by}</span>}</li>)}</ul></>}
      <h3>Who touched it</h3>
      {c.trail.length === 0 ? <p className="muted">No touch in the recent window.</p> : <ol className="activity">{c.trail.map((t, i) => <li key={i}><span>{t.sessionId ? <Link to={projectPath(project, 'sessions', t.sessionId)}>Session {t.sessionId.slice(0, 4).toUpperCase()}</Link> : 'Unknown actor'} <Provenance value={t.evidence} /></span><span className="muted">{count(t.touches, 'touch', 'touches')} · <Time value={t.at} /></span></li>)}</ol>}
    </Panel>
  );
}

function Handoffs({ project, map }: { project: string; map: ComponentMap }) {
  const names = new Map(map.components.map((c) => [c.id, c.title]));
  return (
    <Panel title="Possible handoffs">
      {map.handoffCandidates.length === 0 ? <Empty title="None seen">Two sessions that touch the same files of a component one after the other appear here.</Empty> : (
        <>
          <ol className="activity">{map.handoffCandidates.map((h, i) => (
            <li key={i}><span><Link to={projectPath(project, 'map', h.componentId)}>{names.get(h.componentId) ?? h.componentId}</Link></span>
              <span className="muted">Session {h.fromSessionId.slice(0, 4).toUpperCase()} then {h.toSessionId.slice(0, 4).toUpperCase()} · {count(h.sharedFiles, 'shared file')} · <Time value={h.firstTo} /></span></li>
          ))}</ol>
          <p className="foot">Inferred from file times. Overlap does not prove that work was handed over.</p>
        </>
      )}
      {map.decisions.length > 0 && <><h3>Decisions in PLAN.md</h3><ul className="plain">{map.decisions.map((d, i) => <li key={i}>{d}</li>)}</ul></>}
    </Panel>
  );
}
