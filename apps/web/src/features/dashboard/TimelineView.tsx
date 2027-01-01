import { useEffect, useState, type PointerEvent } from 'react';
import type { Timeline, TimelineLane } from '../../api/types';
import { useResource } from '../../api/useResource';
import { projectPath } from '../../app/router';
import { Link, Loaded, Panel, Status } from '../../ui/components';
import { count, duration, words } from '../../ui/format';
import { at, bars, WIDTH, type Bar } from './timeline';

const RANGES: [number, string][] = [[15, '15 min'], [60, '1 h'], [360, '6 h'], [1440, '24 h']];
const TICKS = [0, 0.25, 0.5, 0.75, 1];
const clock = (ms: number, seconds = false) => new Date(ms).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit', ...(seconds ? { second: '2-digit' } : {}) });

export function TimelineView({ project }: { project: string }) {
  const [minutes, setMinutes] = useState(60);
  const timeline = useResource<Timeline>(`/projects/${project}/timeline?minutes=${minutes}`, project);
  const ranges = (
    <div className="ranges" role="group" aria-label="Time range">
      {RANGES.map(([value, name]) => <button type="button" key={value} aria-pressed={value === minutes} onClick={() => setMinutes(value)}>{name}</button>)}
    </div>
  );
  return <Panel title="Timeline" className="timeline" aside={ranges}><Loaded resource={timeline} what="timeline">{(data) => <Lanes project={project} data={data} />}</Loaded></Panel>;
}

function Lanes({ project, data }: { project: string; data: Timeline }) {
  const [received, setReceived] = useState({ data, at: Date.now() });
  if (received.data !== data) setReceived({ data, at: Date.now() });
  const [, tick] = useState(0);
  useEffect(() => {
    const timer = setInterval(() => tick((n) => n + 1), 5_000);
    return () => clearInterval(timer);
  }, []);
  if (data.lanes.length === 0) return <p className="muted">No work was reported in this range.</p>;
  // Host time plus the time since the answer: running work grows without trusting this computer's clock.
  const passed = Math.max(0, Date.now() - received.at);
  const from = Date.parse(data.from) + passed, to = Date.parse(data.to) + passed;
  return (
    <>
      <div className="lanes">
        {data.lanes.map((lane) => <Lane key={lane.sessionId} project={project} lane={lane} from={from} to={to} />)}
        <div className="axis" aria-hidden="true">{TICKS.map((t) => <span key={t}>{t === 1 ? 'now' : clock(from + (to - from) * t)}</span>)}</div>
      </div>
      <p className="legend keys"><span className="key turn" />Turn<span className="key tool" />Tool call<span className="key failed" />Failed call<span className="key subagent" />Subagent
        {data.lanes.some((l) => l.incomplete) && <span>* Older work in this range is not listed.</span>}{data.omittedSessions > 0 && <span>{count(data.omittedSessions, 'more session')} not shown.</span>}</p>
    </>
  );
}

/** Vertical position and height tell the kinds apart, so colour is not the only sign. */
const SHAPE: Record<string, { y: number; height: number }> = { turn: { y: 12, height: 8 }, tool: { y: 6, height: 20 }, failed: { y: 0, height: 32 }, subagent: { y: 27, height: 5 } };
const shape = ({ span }: Bar) => span.status === 'failed' && span.kind === 'tool' ? 'failed' : span.kind in SHAPE ? span.kind : 'tool';
const ORDER = ['turn', 'tool', 'subagent', 'failed'];

function Lane({ project, lane, from, to }: { project: string; lane: TimelineLane; from: number; to: number }) {
  const [x, setX] = useState<number>();
  const all = bars(lane.spans, from, to);
  const hit = x === undefined ? undefined : at(all, x);
  const point = (event: PointerEvent<SVGSVGElement>) => {
    const box = event.currentTarget.getBoundingClientRect();
    setX((event.clientX - box.left) / box.width * WIDTH);
  };
  const calls = all.filter((b) => b.span.kind === 'tool'), failed = calls.filter((b) => b.span.status === 'failed').length;
  return (
    <div className="lane">
      <span className="name"><Link to={projectPath(project, 'sessions', lane.sessionId)}>{lane.label}</Link>{lane.incomplete && '*'}</span>
      <div className="track">
        <svg viewBox={`0 0 ${WIDTH} 32`} preserveAspectRatio="none" role="img" aria-label={`${lane.label}: ${count(calls.length, 'tool call')}, ${failed} failed. Open the session for a table.`}
          onPointerMove={point} onPointerDown={point} onPointerLeave={() => setX(undefined)}>
          {ORDER.flatMap((kind) => all.filter((b) => shape(b) === kind).map((b, i) => <rect key={`${kind}:${i}`} className={`${kind} ${b.open ? 'open' : ''} ${b === hit ? 'hit' : ''}`} x={b.x} width={b.width} {...SHAPE[kind]} />))}
        </svg>
        {hit && <div className="bubble" role="presentation" style={{ left: `clamp(80px, ${(hit.x + hit.width / 2) / WIDTH * 100}%, calc(100% - 80px))` }}>
          <strong>{hit.span.kind === 'tool' ? hit.span.tool ?? 'Tool' : words(hit.span.kind)}</strong> <Status value={hit.span.status} />
          <div className="muted">{clock(Date.parse(hit.span.startedAt), true)}{hit.open ? ', still running' : hit.span.endedAt ? `, ${duration(hit.span.startedAt, hit.span.endedAt)}` : ', end not reported'}</div>
        </div>}
      </div>
    </div>
  );
}
