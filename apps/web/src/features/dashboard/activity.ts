import type { Activity } from '../../api/types';

export interface Entry { item: Activity; tool: string | undefined; files: string[]; startedAt: string | undefined }
const TOOL = /^tool/;

/** Newest first. The start and the end of one call become one entry, at the place of its last event. */
export function entries(items: readonly Activity[]): Entry[] {
  const calls = new Map<string, Entry>();
  const result: Entry[] = [];
  for (let i = items.length - 1; i >= 0; i--) {
    const item = items[i]!;
    const key = TOOL.test(item.signal) && item.callId ? `${item.sessionId}:${item.callId}` : undefined;
    const later = key ? calls.get(key) : undefined;
    if (later) {
      later.tool ??= item.tool;
      if (later.files.length === 0) later.files = item.files;
      if (item.signal === 'toolStarted') later.startedAt = item.sourceAt;
      continue;
    }
    const entry: Entry = { item, tool: item.tool, files: item.files, startedAt: undefined };
    if (key) calls.set(key, entry);
    result.push(entry);
  }
  return result;
}
