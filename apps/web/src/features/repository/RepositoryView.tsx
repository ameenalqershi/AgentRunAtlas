import type { GitDetail } from '../../api/types';
import { useResource } from '../../api/useResource';
import { Empty, Loaded, Panel, Status, Time } from '../../ui/components';
import { count, words } from '../../ui/format';

const PROBLEMS: Record<string, string> = {
  notRepository: 'This project is not a Git repository.',
  unavailable: 'Git is not installed, or its version is not supported.',
};
const MERGED: Record<string, string> = { reachable: 'In current commit', notReachable: 'Not in current commit', unknown: 'Not known' };

export function RepositoryView({ project }: { project: string }) {
  const git = useResource<GitDetail>(`/projects/${project}/git`, project);
  return (
    <>
      <div className="heading"><h1>Repository</h1></div>
      <Loaded resource={git} what="repository data">
        {({ summary, branches, worktrees, historyIncomplete }) => summary.state !== 'ready' ? <Empty title={summary.state === 'notRepository' ? 'No repository' : words(summary.state)}>{PROBLEMS[summary.state] ?? 'Atlas could not read the repository.'}</Empty> : (
          <>
            <dl className="facts card">
              <div><dt>Branch</dt><dd className="mono">{summary.branch ?? 'Detached commit'}</dd></div>
              <div><dt>Commit</dt><dd className="mono">{summary.head?.slice(0, 12) ?? 'No commit yet'}</dd></div>
              <div><dt>Working tree</dt><dd>{summary.changedEntries === 0 ? 'Clean' : count(summary.changedEntries, 'changed entry', 'changed entries')}</dd></div>
              <div><dt>Checked</dt><dd><Time value={summary.checkedAt} /></dd></div>
            </dl>
            <div className="split">
              <Panel title={count(branches.length, 'branch', 'branches')}>
                <div className="scroll" tabIndex={0} role="region" aria-label="Branches"><table>
                  <thead><tr><th scope="col">Branch</th><th scope="col">Commit</th><th scope="col">History</th></tr></thead>
                  <tbody>{branches.map((b) => <tr key={`${b.remote}:${b.name}`}><td className="mono">{b.name}{b.remote && <span className="tag">remote</span>}</td><td className="mono">{b.commit.slice(0, 10)}</td><td className="nowrap">{MERGED[b.mergedIntoHead] ?? 'Not known'}</td></tr>)}</tbody>
                </table></div>
                <p className="foot">Remote branches show the last fetch. Atlas never fetches.{historyIncomplete && ' History is partial, so some relations are not known.'}</p>
              </Panel>
              <Panel title={count(worktrees.length, 'worktree')}>
                <ul className="plain">{worktrees.map((w) => <li key={w.id}><span className="mono">{w.branch ?? (w.detached ? 'detached' : 'no branch')}</span> {w.current && <Status value="active" label="This project" />}{w.locked && <span className="tag">locked</span>}{w.prunable && <span className="tag">prunable</span>}<div className="muted mono">{w.commit?.slice(0, 10)}</div></li>)}</ul>
              </Panel>
            </div>
          </>
        )}
      </Loaded>
    </>
  );
}
