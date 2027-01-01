import type { Activity, Session } from '../../api/types';
import { projectPath } from '../../app/router';
import { Empty, Link, Time } from '../../ui/components';
import { duration, words } from '../../ui/format';
import { entries } from './activity';

const SIGNALS: Record<string, string> = {
  turnStarted: 'Turn started', turnStopped: 'Turn stopped', turnFailed: 'Turn failed', turnInterrupted: 'Turn interrupted',
  sessionStarted: 'Session started', sessionEnded: 'Session ended', attentionRequested: 'Needs attention',
};
const CALLS: Record<string, string> = { toolStarted: 'started', toolCompleted: 'completed', toolFailed: 'failed', toolUnknown: 'has no clear result' };

export function ActivityList({ items, sessions, project }: { items: Activity[]; sessions?: Session[]; project: string }) {
  if (items.length === 0) return <Empty title="No activity yet" />;
  const names = new Map(sessions?.map((s) => [s.id, s.label]));
  return (
    <ol className="activity">
      {entries(items).map(({ item, tool, files, startedAt }) => {
        const call = CALLS[item.signal];
        const took = item.signal === 'toolStarted' ? null : duration(startedAt, item.sourceAt);
        return (
          <li key={item.sequence} className={/Failed|Interrupted/.test(item.signal) ? 'bad' : ''}>
            <span>{call ? <>{tool ? <code>{tool}</code> : 'Tool'} {call}</> : SIGNALS[item.signal] ?? words(item.signal)}{took && <span className="muted"> in {took}</span>}</span>
            <span className="muted">{sessions && <><Link to={projectPath(project, 'sessions', item.sessionId)}>{names.get(item.sessionId) ?? 'Session'}</Link> · </>}<Time value={item.sourceAt ?? item.observedAt} />{item.historical && ' · from history'}</span>
            {files.length > 0 && <span className="clip mono" title={files.join('\n')}>{files[0]}{files.length > 1 && ` +${files.length - 1}`}</span>}
          </li>
        );
      })}
    </ol>
  );
}
