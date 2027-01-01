import type { Activity, Session } from '../../api/types';
import { projectPath } from '../../app/router';
import { Empty, Link, Time } from '../../ui/components';
import { words } from '../../ui/format';

const SIGNALS: Record<string, string> = {
  turnStarted: 'Turn started', turnStopped: 'Turn stopped', turnFailed: 'Turn failed', turnInterrupted: 'Turn interrupted',
  toolStarted: 'Tool started', toolCompleted: 'Tool completed', toolFailed: 'Tool failed', toolInterrupted: 'Tool interrupted',
  sessionStarted: 'Session started', sessionEnded: 'Session ended', attentionRequested: 'Needs attention',
};

export function ActivityList({ items, sessions, project }: { items: Activity[]; sessions?: Session[]; project: string }) {
  if (items.length === 0) return <Empty title="No activity yet" />;
  const names = new Map(sessions?.map((s) => [s.id, s.label]));
  return (
    <ol className="activity">
      {[...items].reverse().map((item) => (
        <li key={item.sequence} className={/Failed|Interrupted/.test(item.signal) ? 'bad' : ''}>
          <span>{SIGNALS[item.signal] ?? words(item.signal)}{item.tool && <> <code>{item.tool}</code></>}</span>
          <span className="muted">{sessions && <><Link to={projectPath(project, 'sessions', item.sessionId)}>{names.get(item.sessionId) ?? 'Session'}</Link> · </>}<Time value={item.sourceAt ?? item.observedAt} />{item.historical && ' · from history'}</span>
          {item.files.length > 0 && <span className="clip mono" title={item.files.join('\n')}>{item.files[0]}{item.files.length > 1 && ` +${item.files.length - 1}`}</span>}
        </li>
      ))}
    </ol>
  );
}
