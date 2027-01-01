import type { HostStatus } from '../api/types';

export interface Alert { key: string; title: string; body: string; path: string }

/** Alerts contain the project name and a count: no session content, tool or file name.
 * The first status after opening sets the baseline, so old states never alert. */
export class AlertRules {
  #previous: Map<string, { attention: number; active: number }> | null = null;

  next(status: HostStatus): Alert[] {
    const before = this.#previous;
    const alerts: Alert[] = [];
    const current = new Map<string, { attention: number; active: number }>();
    for (const project of status.projects) {
      const { needsAttention: attention, active } = project.sessions;
      current.set(project.id, { attention, active });
      const old = before?.get(project.id);
      if (!old) continue;
      const path = `/projects/${encodeURIComponent(project.id)}/sessions`;
      if (attention > old.attention)
        alerts.push({ key: `${project.id}:attention`, title: project.name, body: attention === 1 ? 'A session needs your attention.' : `${attention} sessions need your attention.`, path });
      else if (active === 0 && old.active > 0)
        alerts.push({ key: `${project.id}:quiet`, title: project.name, body: 'No session is active now.', path });
    }
    this.#previous = current;
    return alerts;
  }
}
