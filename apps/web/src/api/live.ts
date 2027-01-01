import { HttpTransportType, HubConnectionBuilder, LogLevel, type HubConnection } from '@microsoft/signalr';
import type { Client } from './client';

export type LiveState = 'connecting' | 'live' | 'offline';
interface Change { projectId: string; sequence: number }

/** Keeps one notification channel open. A notice only says that a project changed; views then read
 * committed data again. Every reconnect counts as a change, because notices may have been missed. */
export class Live {
  state: LiveState = 'connecting';
  #revisions = new Map<string, number>();
  #epoch = 0;
  #listeners = new Set<() => void>();
  #connection: HubConnection | null = null;
  #retry: ReturnType<typeof setTimeout> | undefined;
  #attempt = 0;

  constructor(private readonly client: Client) {}

  subscribe = (listener: () => void): (() => void) => {
    this.#listeners.add(listener);
    return () => this.#listeners.delete(listener);
  };
  getState = (): LiveState => this.state;
  revision = (project?: string): string =>
    `${this.#epoch}.${project ? (this.#revisions.get(project) ?? 0) : [...this.#revisions.values()].reduce((a, b) => a + b, 0)}`;

  start(): () => void {
    const connection = new HubConnectionBuilder()
      .withUrl('/api/v1/live', {
        transport: HttpTransportType.LongPolling,
        withCredentials: false,
        // Header only: a token in a URL would reach logs and history.
        headers: { authorization: `Bearer ${this.client.token}` },
      })
      .configureLogging(LogLevel.None)
      .build();
    connection.serverTimeoutInMilliseconds = 45_000;
    connection.on('changed', (changes: Change[]) => {
      for (const { projectId } of changes) this.#revisions.set(projectId, (this.#revisions.get(projectId) ?? 0) + 1);
      this.#emit();
    });
    connection.onclose(() => this.#lost(connection));
    this.#connection = connection;
    void this.#connect(connection);
    const wake = () => {
      if (this.state === 'offline' && document.visibilityState === 'visible') void this.#connect(connection);
    };
    window.addEventListener('online', wake);
    document.addEventListener('visibilitychange', wake);
    return () => {
      window.removeEventListener('online', wake);
      document.removeEventListener('visibilitychange', wake);
      clearTimeout(this.#retry);
      this.#connection = null;
      void connection.stop();
    };
  }

  async #connect(connection: HubConnection): Promise<void> {
    clearTimeout(this.#retry);
    if (this.#connection !== connection || connection.state !== 'Disconnected') return;
    try {
      await connection.start();
      if (this.#connection !== connection) return;
      this.#attempt = 0;
      this.#epoch++;
      this.state = 'live';
      this.#emit();
    } catch {
      this.#lost(connection);
    }
  }
  #lost(connection: HubConnection): void {
    if (this.#connection !== connection) return;
    this.state = 'offline';
    this.#emit();
    const delay = Math.min(30_000, 1_000 * 2 ** this.#attempt++) * (0.75 + Math.random() / 2);
    this.#retry = setTimeout(() => void this.#connect(connection), delay);
  }
  #emit(): void {
    this.#listeners.forEach((listener) => listener());
  }
}
