import type { HostStatus } from '../../api/types';
import { Empty, Status, Time } from '../../ui/components';
import { count } from '../../ui/format';

export function FleetView({ status }: { status: HostStatus }) {
  return (
    <>
      <div className="heading"><h1>Fleet</h1></div>
      {status.nodes.length === 0 ? <Empty title="No node yet">Create a code with <code>agentrunatlas hub enroll</code>, then run <code>agentrunatlas node join</code> on the other computer.</Empty> : (
        <div className="scroll" tabIndex={0} role="region" aria-label="Nodes"><table>
          <thead><tr><th scope="col">Node</th><th scope="col">State</th><th scope="col">Last contact</th><th scope="col">Last observation</th><th scope="col" className="num">Events behind</th><th scope="col" className="num">Gaps</th><th scope="col" className="num">Clock offset</th></tr></thead>
          <tbody>{status.nodes.map((n) => (
            <tr key={n.id} data-node={n.name}>
              <td><strong>{n.name}</strong><div className="muted">{count(status.projects.filter((p) => p.nodeId === n.id).length, 'project')}{n.agentVersion && ` · ${n.agentVersion}`}</div></td>
              <td><Status value={n.state} />{n.reasons.length > 0 && <div className="muted">{n.reasons.join('. ')}</div>}</td>
              <td><Time value={n.lastSeenAt} /></td><td><Time value={n.lastObservationAt} /></td>
              <td className="num">{n.lag.toLocaleString('en')}</td><td className="num">{n.gaps}</td><td className="num">{n.clockSkewSeconds === undefined ? '–' : `${n.clockSkewSeconds.toFixed(1)} s`}</td>
            </tr>
          ))}</tbody>
        </table></div>
      )}
      <p className="foot">State comes from signed contact with the hub. A quiet node is not assumed to be healthy.</p>
    </>
  );
}
