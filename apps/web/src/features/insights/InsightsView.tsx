import { useState } from 'react';
import type { ChangeAnalysis, Conflict, ConflictReport, FileAnalysis, GitDetail, Metrics } from '../../api/types';
import { useResource } from '../../api/useResource';
import { projectPath } from '../../app/router';
import { Empty, Link, Loaded, Panel, Provenance, Status, Time } from '../../ui/components';
import { count, span, words } from '../../ui/format';
import { say } from './text';

/** A hub has timing only, because file names and Git data stay on the project's computer. */
export function InsightsView({ project, hub }: { project: string; hub: boolean }) {
  return (
    <>
      <div className="heading"><h1>Insights</h1></div>
      <div className="stack wide">
        {!hub && <Conflicts project={project} />}
        {!hub && <Changes project={project} />}
        <Timing project={project} />
      </div>
    </>
  );
}

function Conflicts({ project }: { project: string }) {
  const report = useResource<ConflictReport>(`/projects/${project}/conflicts`, project);
  return (
    <Panel title="Possible conflicts">
      <Loaded resource={report} what="conflicts">{(data) => (
        <>
          {data.candidates.length === 0 ? <p>No possible conflict was found.</p> : <ul className="stack">{data.candidates.map((c, i) => <ConflictItem key={`${c.kind}:${i}`} project={project} conflict={c} />)}</ul>}
          {data.truncated && <p className="foot">More candidates exist than are listed.</p>}
          {data.missingEvidence.length > 0 && <p className="foot">Atlas cannot see everything: {data.missingEvidence.map(say).join('; ')}.</p>}
        </>
      )}</Loaded>
    </Panel>
  );
}

function ConflictItem({ project, conflict }: { project: string; conflict: Conflict }) {
  const confirmed = conflict.certainty === 'confirmed';
  return (
    <li className="item">
      <div className="row between wrap"><strong>{say(conflict.kind)}</strong><span>{confirmed ? <Status value="failed" label="Confirmed by Git" /> : <Status value="incomplete" label={`Inferred, ${conflict.confidence} confidence`} />}</span></div>
      <p className="muted">
        {conflict.sessions.map((s, i) => <span key={s.id}>{i > 0 && ' and '}<Link to={projectPath(project, 'sessions', s.id)}>{s.label}</Link></span>)}
        {conflict.branches.join(' and ')}{conflict.to && <> · <Time value={conflict.to} /></>}
        {conflict.reasons.length > 0 && ` · ${conflict.reasons.map((r) => words(r).toLowerCase()).join(', ')}`}
      </p>
      <p className="mono breaks">{conflict.files.join(', ')}{conflict.fileCount > conflict.files.length && ` and ${conflict.fileCount - conflict.files.length} more`}</p>
    </li>
  );
}

function Changes({ project }: { project: string }) {
  const [against, setAgainst] = useState('');
  const git = useResource<GitDetail>(`/projects/${project}/git`, project);
  const analysis = useResource<ChangeAnalysis>(`/projects/${project}/analysis${against ? `?against=${encodeURIComponent(against)}` : ''}`, project);
  const picker = git.data && git.data.branches.length > 1 && (
    <label className="picker"><span className="muted">Compare with </span>
      <select value={against} onChange={(event) => setAgainst(event.target.value)}><option value="">Default</option>{git.data.branches.map((b) => <option key={`${b.remote}:${b.name}`}>{b.name}</option>)}</select>
    </label>
  );
  return (
    <Panel title="Committed changes" aside={picker}>
      <Loaded resource={analysis} what="changes">{(data) => data.state !== 'ready' ? <Empty title="No comparison">{say(data.state)}</Empty> : (
        <>
          <p className="muted">{count(data.files.length, 'file')} changed since {data.against} (<span className="mono">{data.base?.slice(0, 10)}</span> to <span className="mono">{data.head?.slice(0, 10)}</span>). Uncommitted changes are not included.</p>
          <ChangedFiles files={data.files} />
          {data.filesTruncated && <p className="foot">The comparison is too large. Some files or symbols are not listed.</p>}
          <h3>May be affected <Provenance value="inferred" /></h3>
          {data.impact.length === 0 ? <p className="muted">No other C# file mentions a changed name.</p> : (
            <div className="scroll limited" tabIndex={0} role="region" aria-label="May be affected"><table>
              <thead><tr><th scope="col">File</th><th scope="col">Mentions</th></tr></thead>
              <tbody>{data.impact.map((i) => <tr key={i.path}><td className="mono breaks">{i.path}</td><td><span className="mono">{i.names.join(', ')}</span>{i.ambiguousNames && <span className="tag" title="More than one type declares this name">common name</span>}</td></tr>)}</tbody>
            </table></div>
          )}
          <p className="foot">A file is listed because it contains the same name. This is a reason to look, not proof of a dependency.{!data.impactComplete && ' The search stopped early, so files may be missing.'}</p>
        </>
      )}</Loaded>
    </Panel>
  );
}

const OPEN_BELOW = 30;
/** Grouped by component, with the groups that changed symbols first. */
function ChangedFiles({ files }: { files: FileAnalysis[] }) {
  const groups = new Map<string, FileAnalysis[]>();
  for (const file of files) {
    const name = file.componentId?.replace(/^area:/, '') ?? 'No component';
    groups.set(name, [...(groups.get(name) ?? []), file]);
  }
  const symbols = (group: FileAnalysis[]) => group.reduce((sum, f) => sum + f.symbols.length, 0);
  const sorted = [...groups].sort(([a, x], [b, y]) => symbols(y) - symbols(x) || y.length - x.length || a.localeCompare(b));
  return (
    <>
      <ul className="files">{sorted.map(([name, group]) => (
        <li key={name}><details open={files.length <= OPEN_BELOW}><summary><strong>{name}</strong> <span className="muted">{count(group.length, 'file')}{symbols(group) > 0 && `, ${count(symbols(group), 'symbol')}`}</span></summary>
          <ul className="files nested">{group.map((f) => <FileItem key={f.path} file={f} />)}</ul>
        </details></li>
      ))}</ul>
      {files.some((f) => f.analysis === 'notSupported') && <p className="foot">Symbols are compared in C# files only.</p>}
    </>
  );
}

const MARK: Record<string, string> = { added: '+', removed: '−', modified: '~', moved: '→' };
function FileItem({ file }: { file: FileAnalysis }) {
  const title = <><span className="mono breaks">{file.oldPath ? `${file.oldPath} → ${file.path}` : file.path}</span> <span className="tag">{words(file.kind)}</span></>;
  if (file.symbols.length === 0) return <li>{title}{file.analysis !== 'symbols' && file.analysis !== 'notSupported' && <span className="muted"> {say(file.analysis)}</span>}</li>;
  return (
    <li><details><summary>{title} <span className="muted">{count(file.symbols.length, 'symbol')}</span></summary>
      <ul className="symbols">{file.symbols.map((s) => {
        const at = s.after ?? s.before;
        return <li key={`${s.kind}:${s.symbolKind}:${s.symbol}`}><span title={words(s.kind)} className={`mark ${s.kind}`}><span aria-hidden="true">{MARK[s.kind]}</span><span className="sr">{words(s.kind)}</span></span> <span className="mono breaks">{s.symbol}</span> <span className="muted">{s.symbolKind}{at && `, line ${at.startLine}${at.endLine > at.startLine ? `–${at.endLine}` : ''}`}{s.kind === 'moved' && s.before && `, from ${s.before.path}`}</span></li>;
      })}</ul>
    </details></li>
  );
}

const time = (seconds: number | undefined) => seconds === undefined ? '–' : span(seconds * 1000);
function Timing({ project }: { project: string }) {
  const metrics = useResource<Metrics>(`/projects/${project}/metrics`, project);
  return (
    <Panel title="Timing" aside={<Provenance value="reported" />}>
      <Loaded resource={metrics} what="timing">{(data) => {
        if (data.coverage.events === 0) return <Empty title="No activity yet" />;
        const longest = Math.max(...data.tools.map((t) => t.totalSeconds), 0);
        const { unpaired, withoutTime, clockAnomalies, sourceGaps, truncated } = data.coverage;
        const gaps = [unpaired && `${count(unpaired, 'call')} without a start or an end`, withoutTime && `${count(withoutTime, 'event')} without a time`, clockAnomalies && `${count(clockAnomalies, 'call')} that end before the start`,
          sourceGaps && `${count(sourceGaps, 'gap')} in the log`, truncated && 'older events that were not read'].filter(Boolean);
        return (
          <>
            <div className="scroll" tabIndex={0} role="region" aria-label="Time by tool"><table>
              <thead><tr><th scope="col">Tool</th><th scope="col" className="wide-cell">Total time</th><th scope="col" className="num">Calls</th><th scope="col" className="num">Failed</th><th scope="col" className="num">Median</th><th scope="col" className="num">95th percentile</th></tr></thead>
              <tbody>{data.tools.map((t) => (
                <tr key={t.tool}><td className="mono">{t.tool}</td>
                  <td className="wide-cell">{t.measured === 0 ? <span className="muted">Not measured</span> : <span className="bar-cell" title={`${t.tool}: ${time(t.totalSeconds)} in ${count(t.measured, 'measured call')}`}><svg viewBox="0 0 100 10" preserveAspectRatio="none" aria-hidden="true"><rect width={longest > 0 && t.totalSeconds > 0 ? Math.max(1, t.totalSeconds / longest * 100) : 0} height="10" /></svg><span>{time(t.totalSeconds)}</span></span>}</td>
                  <td className="num">{t.calls.toLocaleString('en')}</td><td className="num">{t.failed}</td><td className="num">{time(t.medianSeconds)}</td><td className="num">{time(t.p95Seconds)}</td></tr>
              ))}</tbody>
            </table></div>
            <h3>Sessions</h3>
            <div className="scroll limited" tabIndex={0} role="region" aria-label="Time by session"><table>
              <thead><tr><th scope="col">Session</th><th scope="col" className="num">Working</th><th scope="col" className="num">Quiet</th><th scope="col" className="num">Turns</th><th scope="col" className="num">Median turn</th><th scope="col" className="num">Retries after failure</th></tr></thead>
              <tbody>{data.sessions.map((s) => <tr key={s.session.id}><td><Link to={projectPath(project, 'sessions', s.session.id)}>{s.session.label}</Link></td><td className="num">{time(s.activeSeconds)}</td><td className="num">{time(s.idleSeconds)}</td><td className="num">{s.turns}</td><td className="num">{time(s.medianTurnSeconds)}</td><td className="num">{s.retriesAfterFailure}</td></tr>)}</tbody>
            </table></div>
            <p className="foot">Times come from the agents' own logs. {gaps.length > 0 ? `Not included: ${gaps.join('; ')}.` : 'Every event had a usable time.'}</p>
          </>
        );
      }}</Loaded>
    </Panel>
  );
}
