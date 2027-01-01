import { useState } from 'react';
import type { SessionDetail, Work } from '../../api/types';
import { useApi, useResource } from '../../api/useResource';
import { Dialog, Empty, Loaded, Panel, Provenance, Status, Time } from '../../ui/components';
import { count, duration, provider, words } from '../../ui/format';

const DONE = ['completed', 'failed', 'interrupted', 'ended'];

export function SessionDetailView({ project, id, onClose }: { project: string; id: string; onClose: () => void }) {
  const detail = useResource<SessionDetail>(`/projects/${project}/sessions/${encodeURIComponent(id)}`, project);
  return (
    <Panel title={detail.data?.session.label ?? 'Session'} className="detail" aside={<button type="button" className="text" onClick={onClose}>Close</button>}>
      <Loaded resource={detail} what="session">
        {({ session, work, omittedWork }) => (
          <>
            <p className="row wrap"><Status value={session.status} />{session.needsAttention && <Status value="waiting" label="Needs attention" />}<Provenance value={session.evidence} /></p>
            <dl className="facts">
              <div><dt>Provider</dt><dd>{provider(session.provider)}</dd></div>
              <div><dt>Last report</dt><dd><Time value={session.lastActivityAt} /></dd></div>
              <div><dt>Failed tools</dt><dd>{session.failedTools}</dd></div>
              {session.tasks && <div><dt>Reported tasks</dt><dd>{session.tasks.completed} done, {session.tasks.inProgress} in progress, {session.tasks.pending} pending</dd></div>}
              {session.lateEvents > 0 && <div><dt>Late events</dt><dd>{session.lateEvents}</dd></div>}
            </dl>
            {work.length === 0 ? <Empty title="No recorded work" /> : (
              <div className="scroll" tabIndex={0} role="region" aria-label="Work">
                <table>
                  <thead><tr><th scope="col">Work</th><th scope="col">State</th><th scope="col" className="num">Duration</th><th scope="col">When</th></tr></thead>
                  <tbody>{work.map((w) => <Row key={`${w.kind}:${w.id}`} work={w} />)}</tbody>
                </table>
              </div>
            )}
            {(omittedWork > 0 || session.compactedWork > 0) && <p className="foot">{count(omittedWork + session.compactedWork, 'older item')} not listed. Totals include them in the activity history.</p>}
            <Actions project={project} id={id} label={session.label} onDeleted={onClose} />
          </>
        )}
      </Loaded>
    </Panel>
  );
}

function Row({ work }: { work: Work }) {
  const ended = DONE.includes(work.reportedStatus);
  return (
    <tr>
      <td>{work.kind === 'tool' ? <code>{work.tool ?? 'tool'}</code> : words(work.kind)}{work.detached && <span className="tag">background</span>}{work.inferred && work.kind !== 'tool' && <span className="tag" title="The log gave no identifier">inferred</span>}
        {work.files.length > 0 && <div className="mono clip" title={work.files.join('\n')}>{work.files[0]}{work.files.length > 1 && ` +${work.files.length - 1}`}</div>}</td>
      <td><Status value={work.status} /></td>
      <td className="num">{(ended && duration(work.startedAt, work.sourceAt)) || '–'}</td>
      <td><Time value={work.sourceAt ?? work.observedAt} /></td>
    </tr>
  );
}

function Actions({ project, id, label, onDeleted }: { project: string; id: string; label: string; onDeleted: () => void }) {
  const { client } = useApi();
  const [asking, setAsking] = useState(false);
  const [message, setMessage] = useState('');
  const path = `/projects/${project}`;
  const exportSession = async () => {
    setMessage('');
    try {
      const response = await client.request('GET', `${path}/export?session=${encodeURIComponent(id)}`);
      const url = URL.createObjectURL(await response.blob());
      const link = document.createElement('a');
      link.href = url;
      link.download = `atlas-session-${id.slice(0, 8)}.json`;
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 10_000);
    } catch (reason) {
      setMessage(reason instanceof Error ? reason.message : 'The export failed.');
    }
  };
  const remove = async () => {
    try {
      await client.request('DELETE', `${path}/sessions/${encodeURIComponent(id)}`);
      onDeleted();
    } catch (reason) {
      setAsking(false);
      setMessage(reason instanceof Error ? reason.message : 'The deletion failed.');
    }
  };
  return (
    <div className="actions">
      <button type="button" onClick={() => void exportSession()}>Export</button>
      <button type="button" onClick={() => setAsking(true)}>Delete data</button>
      {message && <p role="alert" className="notice critical">{message}</p>}
      <Dialog title={`Delete the data of ${label}?`} open={asking} onClose={() => setAsking(false)}>
        <p>Atlas removes its records of this session and does not read it again. The agent's own log stays unchanged. This cannot be undone.</p>
        <div className="actions"><button type="button" onClick={() => setAsking(false)}>Keep</button><button type="button" className="danger" onClick={() => void remove()}>Delete data</button></div>
      </Dialog>
    </div>
  );
}
