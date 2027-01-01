import { useSyncExternalStore } from 'react';

const listeners = new Set<() => void>();
const notify = () => listeners.forEach((listener) => listener());
if (typeof window !== 'undefined') window.addEventListener('popstate', notify);

export const TABS = ['sessions', 'tasks', 'map', 'files', 'insights', 'repository'] as const;
export type Tab = (typeof TABS)[number];
export type Route =
  | { page: 'projects' }
  | { page: 'fleet' }
  | { page: 'project'; project: string; tab: Tab; item: string | undefined }
  | { page: 'missing' };

export function parseRoute(path: string): Route {
  let parts: string[];
  try {
    parts = path.split('/').filter(Boolean).map(decodeURIComponent);
  } catch {
    return { page: 'missing' };
  }
  const [head, project, tab = 'sessions', item, ...rest] = parts;
  if (!head) return { page: 'projects' };
  if (head === 'fleet' && !project) return { page: 'fleet' };
  if (head === 'projects' && project && (TABS as readonly string[]).includes(tab) && !rest.length) return { page: 'project', project, tab: tab as Tab, item };
  return { page: 'missing' };
}

export const projectPath = (project: string, tab: Tab = 'sessions', item?: string) =>
  `/projects/${encodeURIComponent(project)}/${tab}${item ? `/${encodeURIComponent(item)}` : ''}`;

export function navigate(path: string, replace = false): void {
  if (path === location.pathname) return;
  history[replace ? 'replaceState' : 'pushState'](null, '', path);
  notify();
}
export function useRoute(): Route {
  const path = useSyncExternalStore((listener) => {
    listeners.add(listener);
    return () => listeners.delete(listener);
  }, () => location.pathname);
  return parseRoute(path);
}
