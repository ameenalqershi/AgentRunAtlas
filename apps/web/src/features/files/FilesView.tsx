import { useMemo, useState } from 'react';
import type { FileChanges, FileEntry, FilePage } from '../../api/types';
import { useApi, useResource } from '../../api/useResource';
import { navigate, projectPath } from '../../app/router';
import { Empty, Link, Loaded, Panel, Provenance, Time } from '../../ui/components';
import { bytes, count, words } from '../../ui/format';
import { HeatLegend } from '../graph/MapView';
import { heat } from '../graph/layout';
import { constellation } from './constellation';

const PAGE = 200;
const touches = (e: FileEntry) => e.observedChanges + e.reportedWrites;

export function FilesView({ project, prefix }: { project: string; prefix: string }) {
  const page = useResource<FilePage>(`/projects/${project}/files?prefix=${encodeURIComponent(prefix)}&limit=${PAGE}`, project);
  const changes = useResource<FileChanges>(`/projects/${project}/changes?limit=100`, project);
  const [view, setView] = useState<'list' | 'stars'>('list');
  return (
    <>
      <div className="heading"><h1>Files</h1><button type="button" aria-pressed={view === 'stars'} onClick={() => setView(view === 'list' ? 'stars' : 'list')}>{view === 'list' ? 'Show constellation' : 'Show list'}</button></div>
      <Crumbs project={project} prefix={prefix} />
      <div className="split">
        <div>
          <Loaded resource={page} what="files">{(data) => <Entries key={prefix} project={project} page={data} view={view} />}</Loaded>
        </div>
        <Panel title="Recent writes">
          <Loaded resource={changes} what="changes">{(data) => <Changes project={project} changes={data} />}</Loaded>
        </Panel>
      </div>
    </>
  );
}

function Crumbs({ project, prefix }: { project: string; prefix: string }) {
  const parts = prefix.split('/').filter(Boolean);
  return (
    <nav aria-label="Directory" className="crumbs mono">
      <Link to={projectPath(project, 'files')}>root</Link>
      {parts.map((part, i) => <span key={i}> / {i === parts.length - 1 ? <span aria-current="page">{part}</span> : <Link to={projectPath(project, 'files', parts.slice(0, i + 1).join('/'))}>{part}</Link>}</span>)}
    </nav>
  );
}

function Entries({ project, page, view }: { project: string; page: FilePage; view: 'list' | 'stars' }) {
  const { client } = useApi();
  const [more, setMore] = useState<{ base: FilePage; entries: FileEntry[]; next: number | undefined } | null>(null);
  const [error, setError] = useState('');
  // A newer first page replaces everything: mixing two scans could repeat or lose entries.
  const extra = more?.base === page ? more : null;
  const entries = useMemo(() => [...page.entries, ...(extra?.entries ?? [])], [page, extra]);
  const next = extra ? extra.next : page.nextOffset;
  const load = async () => {
    setError('');
    try {
      const following = await client.get<FilePage>(`/projects/${project}/files?prefix=${encodeURIComponent(page.prefix)}&offset=${next}&limit=${PAGE}`);
      setMore({ base: page, entries: [...(extra?.entries ?? []), ...following.entries], next: following.nextOffset });
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'The next page failed to load.');
    }
  };
  if (page.total === 0) return <Empty title={page.scannedAt ? 'No file here' : 'The first scan is running'}>{page.scannedAt && 'Dependency, build and .git directories are not listed.'}</Empty>;
  const max = Math.max(0, ...entries.map(touches));
  return (
    <>
      {!page.complete && <p className="notice warning"><span aria-hidden="true">▲</span> The last scan did not finish, so files may be missing.</p>}
      {view === 'stars' ? <Constellation project={project} entries={entries} max={max} /> : (
        <div className="scroll" tabIndex={0} role="region" aria-label="Files">
          <table>
            <thead><tr><th scope="col">Name</th><th scope="col" className="num">Touches</th><th scope="col" className="num">Size</th><th scope="col">Modified</th></tr></thead>
            <tbody>{entries.map((e) => (
              <tr key={e.path}>
                <td className="mono">{e.directory ? <Link to={projectPath(project, 'files', e.path)}>{e.name}/</Link> : e.name}{e.directory && <span className="muted"> {count(e.files, 'file')}</span>}</td>
                <td className="num" title={`${e.reportedWrites} reported by agents, ${e.observedChanges} observed on disk`}><span className={`swatch heat-${heat(touches(e), max)}`} aria-hidden="true" /> {touches(e)}</td>
                <td className="num">{bytes(e.size)}</td><td><Time value={e.lastWriteAt} /></td>
              </tr>
            ))}</tbody>
          </table>
        </div>
      )}
      <HeatLegend />
      <p className="foot">{entries.length} of {count(page.total, 'entry', 'entries')}. Scanned <Time value={page.scannedAt} />. Atlas never reads file contents. {next !== undefined && <button type="button" onClick={() => void load()}>Load more</button>}</p>
      {error && <p role="alert" className="notice critical">{error}</p>}
    </>
  );
}

function Constellation({ project, entries, max }: { project: string; entries: FileEntry[]; max: number }) {
  const { stars, size } = useMemo(() => constellation(entries), [entries]);
  const [hover, setHover] = useState<string>();
  const active = stars.find((s) => s.entry.path === hover);
  return (
    <div className="stars">
      <svg viewBox={`${-size} ${-size} ${size * 2} ${size * 2}`} role="group" aria-label="Files by size and recent touches">
        {stars.map(({ entry, x, y, r }) => {
          const open = () => entry.directory && navigate(projectPath(project, 'files', entry.path));
          return (
            <g key={entry.path} tabIndex={0} role={entry.directory ? 'link' : 'img'} aria-label={`${entry.name}, ${count(touches(entry), 'touch', 'touches')}, ${bytes(entry.size)}`} className={entry.directory ? 'directory' : ''}
              onPointerEnter={() => setHover(entry.path)} onPointerLeave={() => setHover(undefined)} onFocus={() => setHover(entry.path)} onBlur={() => setHover(undefined)} onClick={open} onKeyDown={(e) => e.key === 'Enter' && open()}>
              <circle cx={x} cy={y} r={Math.max(r, 9)} className="hit" />
              <circle cx={x} cy={y} r={r} className={`star heat-${heat(touches(entry), max)}`} />
              {r > 20 && <text x={x} y={y + r + 13}>{entry.name.length > 18 ? `${entry.name.slice(0, 17)}…` : entry.name}</text>}
            </g>
          );
        })}
      </svg>
      <p className="tip mono" aria-live="polite">{active ? <>{active.entry.path} · {count(touches(active.entry), 'touch', 'touches')} · {bytes(active.entry.size)}</> : 'Size shows bytes. Shade shows recent touches. A ring marks a directory.'}</p>
    </div>
  );
}

function Changes({ project, changes }: { project: string; changes: FileChanges }) {
  if (changes.items.length === 0) return <Empty title="No write seen">Writes appear here from the moment monitoring starts.</Empty>;
  return (
    <>
      <ol className="activity">{changes.items.map((c, i) => {
        const directory = c.path.split('/').slice(0, -1).join('/');
        return (
          <li key={i}><Link to={projectPath(project, 'files', directory || undefined)} className="clip mono" title={`Show ${c.path}`}>{c.path}</Link>
            <span className="muted">{words(c.kind)} · <Time value={c.at} /> · {c.sessionId ? <Link to={projectPath(project, 'sessions', c.sessionId)}>session {c.sessionId.slice(0, 4).toUpperCase()}</Link> : 'actor unknown'} <Provenance value={c.evidence} /></span></li>
        );
      })}</ol>
      <p className="foot">{changes.truncated && 'Older writes are not listed. '}{changes.coverage === 'pollingOnly' && 'Changes come from periodic scans, so a short-lived file can be missed.'}</p>
    </>
  );
}
