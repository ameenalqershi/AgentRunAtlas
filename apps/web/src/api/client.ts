/** Access to the host. The credential stays in this tab's session storage, goes only into the
 * Authorization header, and is renewed while the tab is open. */
const PREFIX = '/api/v1';
const STORAGE = 'atlas.session';

interface StoredSession { token: string; expiresAt: string; renewableUntil: string }

export class ApiError extends Error {
  constructor(readonly status: number, readonly code: string, message: string) {
    super(message);
  }
}

export class Client {
  #session: StoredSession | null;
  #listeners = new Set<() => void>();
  #renewal: ReturnType<typeof setTimeout> | undefined;

  constructor(private readonly storage: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>) {
    this.#session = read(storage);
    this.#schedule();
  }

  get signedIn(): boolean {
    return this.#session !== null;
  }
  get token(): string {
    return this.#session?.token ?? '';
  }
  subscribe = (listener: () => void): (() => void) => {
    this.#listeners.add(listener);
    return () => this.#listeners.delete(listener);
  };
  isSignedIn = (): boolean => this.signedIn;

  async redeem(code: string): Promise<void> {
    const response = await fetch(`${PREFIX}/auth/redeem`, {
      method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ code }), credentials: 'omit',
    });
    if (!response.ok) throw await problem(response);
    this.#set((await response.json()) as StoredSession);
  }

  async signOut(): Promise<void> {
    try {
      await this.request('POST', '/auth/logout');
    } catch {
      // The local copy is discarded even when the host cannot be reached.
    }
    this.#set(null);
  }

  get<T>(path: string, signal?: AbortSignal): Promise<T> {
    return this.request('GET', path, signal).then((response) => response.json() as Promise<T>);
  }

  async request(method: string, path: string, signal?: AbortSignal): Promise<Response> {
    const session = this.#session;
    if (!session) throw new ApiError(401, 'sign-in-required', 'Sign in again.');
    const response = await fetch(PREFIX + path, {
      method, headers: { authorization: `Bearer ${session.token}` }, credentials: 'omit', cache: 'no-store', ...(signal ? { signal } : {}),
    });
    if (response.ok) return response;
    const error = await problem(response);
    if (response.status === 401 && this.#session === session) this.#set(null);
    throw error;
  }

  async #renew(): Promise<void> {
    const session = this.#session;
    if (!session) return;
    try {
      const response = await this.request('POST', '/auth/renew');
      this.#set({ token: session.token, ...((await response.json()) as Omit<StoredSession, 'token'>) });
    } catch {
      // A 401 already signed out. Otherwise the host is unreachable: try again shortly.
      if (this.#session) this.#renewal = setTimeout(() => void this.#renew(), 30_000);
    }
  }
  #set(session: StoredSession | null): void {
    this.#session = session;
    if (session) this.storage.setItem(STORAGE, JSON.stringify(session));
    else this.storage.removeItem(STORAGE);
    this.#schedule();
    this.#listeners.forEach((listener) => listener());
  }
  #schedule(): void {
    clearTimeout(this.#renewal);
    if (!this.#session) return;
    const remaining = Date.parse(this.#session.expiresAt) - Date.now();
    this.#renewal = setTimeout(() => void this.#renew(), Math.max(1_000, remaining / 2));
  }
}

function read(storage: Pick<Storage, 'getItem'>): StoredSession | null {
  try {
    const value = JSON.parse(storage.getItem(STORAGE) ?? 'null') as StoredSession | null;
    return value && typeof value.token === 'string' && Date.parse(value.expiresAt) > Date.now() ? value : null;
  } catch {
    return null;
  }
}

async function problem(response: Response): Promise<ApiError> {
  try {
    const body = (await response.json()) as { code?: string; message?: string };
    return new ApiError(response.status, body.code ?? 'error', body.message ?? `The host answered ${response.status}.`);
  } catch {
    return new ApiError(response.status, 'error', `The host answered ${response.status}.`);
  }
}
