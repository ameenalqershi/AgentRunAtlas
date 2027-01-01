import type { TimelineSpan } from '../../api/types';

export interface Bar { span: TimelineSpan; x: number; width: number; open: boolean }
export const WIDTH = 1000;
/** A call of some milliseconds in a range of hours still needs a mark that can be seen and hit. */
const MINIMUM = 2.5;

const live = (span: TimelineSpan) => span.endedAt === undefined && (span.status === 'running' || span.status === 'waiting');

/** Places spans on a fixed scale. Work whose end nobody stated is a short mark at its start, never a guess. */
export function bars(spans: readonly TimelineSpan[], from: number, to: number): Bar[] {
  const scale = WIDTH / (to - from);
  return spans.flatMap((span) => {
    const start = Date.parse(span.startedAt);
    const open = live(span);
    const end = span.endedAt ? Date.parse(span.endedAt) : open ? to : start;
    if (end < from || start > to) return [];
    const width = Math.max(MINIMUM, (Math.min(end, to) - Math.max(start, from)) * scale);
    return [{ span, x: Math.min((Math.max(start, from) - from) * scale, WIDTH - width), width, open }];
  });
}

/** The bar at a position, or the nearest one within reach. Calls win over the turn that contains them, and short calls over long ones. */
export function at(all: readonly Bar[], x: number, reach = 8): Bar | undefined {
  let best: Bar | undefined, rank = Infinity;
  for (const bar of all) {
    const distance = Math.max(bar.x - x, x - bar.x - bar.width, 0);
    if (distance > (bar.span.kind === 'turn' ? 0 : reach)) continue;
    const value = (bar.span.kind === 'turn' ? 1e9 : 0) + distance * 1e4 + bar.width;
    if (value < rank) [best, rank] = [bar, value];
  }
  return best;
}
