import { createContext, useCallback, useContext, useEffect, useRef, useState, useSyncExternalStore } from 'react';
import { ApiError, type Client } from './client';
import type { Live } from './live';

export const ApiContext = createContext<{ client: Client; live: Live } | null>(null);
export function useApi() {
  const value = useContext(ApiContext);
  if (!value) throw new Error('ApiContext is missing.');
  return value;
}

export interface Resource<T> {
  data: T | undefined;
  error: ApiError | undefined;
  /** The data shown is older than the last attempt to read it. */
  stale: boolean;
  reload: () => void;
}

/** Reads a path, and reads it again when the project changes. After a failure the last data stays
 * visible and is marked stale. Data never crosses from one path to another. */
export function useResource<T>(path: string | null, project?: string): Resource<T> {
  const { client, live } = useApi();
  const revision = useSyncExternalStore(live.subscribe, () => live.revision(project));
  const [manual, setManual] = useState(0);
  const [result, setResult] = useState<{ path: string; data?: T; error?: ApiError } | null>(null);
  const busy = useRef<{ path: string; again: boolean } | null>(null);

  useEffect(() => {
    if (path === null) return;
    // Changes during a request cause one more request, not one each.
    if (busy.current?.path === path) {
      busy.current.again = true;
      return;
    }
    const current = { path, again: false };
    busy.current = current;
    const run = async () => {
      do {
        current.again = false;
        try {
          const data = await client.get<T>(path);
          if (busy.current === current) setResult({ path, data });
        } catch (reason) {
          const error = reason instanceof ApiError ? reason : new ApiError(0, 'unreachable', 'The host cannot be reached.');
          if (busy.current === current)
            setResult((old) => ({ path, error, ...(old?.path === path && old.data !== undefined && error.status !== 404 ? { data: old.data } : {}) }));
        }
      } while (busy.current === current && current.again);
      if (busy.current === current) busy.current = null;
    };
    void run();
  }, [client, path, revision, manual]);
  useEffect(() => () => { busy.current = null; }, [path]);

  const reload = useCallback(() => setManual((n) => n + 1), []);
  // Time passes without a notice: freshness is computed by the host, so read it again slowly.
  useEffect(() => {
    if (path === null) return;
    const timer = setInterval(() => {
      if (document.visibilityState === 'visible') reload();
    }, 30_000);
    return () => clearInterval(timer);
  }, [path, reload]);

  const own = result?.path === path ? result : null;
  return { data: own?.data, error: own?.error, stale: own?.data !== undefined && own.error !== undefined, reload };
}
