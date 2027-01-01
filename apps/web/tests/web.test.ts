import { afterEach, describe, expect, it, vi } from 'vitest';
import { Client } from '../src/api/client';
import type { Component, FileEntry, HostStatus } from '../src/api/types';
import { AlertRules } from '../src/app/alertRules';
import { parseRoute, projectPath } from '../src/app/router';
import { constellation } from '../src/features/files/constellation';
import { edgesOf, heat, hiddenBy, layout } from '../src/features/graph/layout';
import { say } from '../src/features/insights/text';
import { ago, bytes, duration, words } from '../src/ui/format';

const component = (id: string, needs: string[] = [], links: string[] = []): Component => ({
  id, title: id, provenance: 'declared', tasks: [], needs, links, files: 0, reportedTouches: 0, observedTouches: 0, trail: [],
});

describe('component layout', () => {
  it('marks the edge that closes a cycle and still places every component', () => {
    const items = [component('a', ['b']), component('b', ['c']), component('c', ['a']), component('d', ['a', 'missing', 'd'], ['b'])];
    const edges = edgesOf(items);
    expect(edges.filter((e) => e.cyclic)).toHaveLength(1);
    expect(edges).toHaveLength(5);
    const placed = layout(items, edges);
    expect(placed.map((p) => p.id).sort()).toEqual(['a', 'b', 'c', 'd']);
    expect(new Set(placed.map((p) => `${p.x},${p.y}`)).size).toBe(4);
  });
  it('puts dependencies above and ignores the input order and activity', () => {
    const items = [component('web', ['api']), component('api', ['db']), component('db'), component('docs')];
    const layer = (list: Component[]) => Object.fromEntries(layout(list, edgesOf(list)).map((p) => [p.id, [p.x, p.y, p.layer]]));
    expect(layer(items)).toEqual(layer([...items].reverse().map((c) => ({ ...c, reportedTouches: 9 }))));
    expect(layer(items).db![2]).toBe(0);
    expect(layer(items).web![2]).toBe(2);
  });
  it('handles a chain of 4000 components', () => {
    const items = Array.from({ length: 4000 }, (_, i) => component(`n${i}`, i ? [`n${i - 1}`] : []));
    expect(layout(items, edgesOf(items)).at(-1)!.layer).toBe(3999);
  });
  it('hides a component only when every path to it is collapsed', () => {
    const items = [component('a'), component('b'), component('both', ['a', 'b']), component('only', ['a']), component('deep', ['only'])];
    expect([...hiddenBy(items, edgesOf(items), new Set(['a']))]).toEqual(['only', 'deep']);
  });
  it('gives zero no heat and any activity some', () => {
    expect([heat(0, 10), heat(1, 1000), heat(10, 10), heat(3, 0)]).toEqual([0, 1, 6, 0]);
  });
});

describe('constellation', () => {
  it('is stable, bounded and without overlap', () => {
    const entries = Array.from({ length: 400 }, (_, i): FileEntry => ({ name: `${i}`, path: `${i}`, directory: i % 7 === 0, files: 0, size: i * i * 50, observedChanges: 0, reportedWrites: 0 }));
    const { stars } = constellation(entries);
    expect(stars).toHaveLength(300);
    expect(constellation([...entries].reverse()).stars.map((s) => s.entry.path)).toEqual(stars.map((s) => s.entry.path));
    for (const [i, a] of stars.entries()) for (const b of stars.slice(i + 1)) expect(Math.hypot(a.x - b.x, a.y - b.y)).toBeGreaterThanOrEqual(a.r + b.r);
  });
});

describe('format', () => {
  it('does not invent a duration from skewed clocks', () => {
    expect(duration('2026-01-01T00:00:05Z', '2026-01-01T00:00:00Z')).toBeNull();
    expect(duration('2026-01-01T00:00:00Z', undefined)).toBeNull();
    expect(duration('2026-01-01T00:00:00Z', '2026-01-01T00:02:05Z')).toBe('2 min 5 s');
  });
  it('formats times, sizes and names', () => {
    expect(ago(undefined)).toBe('never');
    expect(ago('nonsense')).toBe('unknown');
    expect(ago('2026-01-01T00:00:00Z', Date.parse('2026-01-01T02:10:00Z'))).toMatch(/^2 h/);
    expect([bytes(0), bytes(1536), bytes(5_000_000)]).toEqual(['0 B', '1.5 KB', '4.8 MB']);
    expect(words('notApproved')).toBe('Not approved');
  });
});

describe('routes', () => {
  it('keeps nested directories in one segment', () => {
    expect(parseRoute(projectPath('p', 'files', 'src/a b/%'))).toEqual({ page: 'project', project: 'p', tab: 'files', item: 'src/a b/%' });
    expect(parseRoute('/')).toEqual({ page: 'projects' });
    for (const path of ['/projects/p/unknown', '/projects/p/files/a/b', '/%E0%A4%A', '/nope']) expect(parseRoute(path)).toEqual({ page: 'missing' });
  });
});

describe('alerts', () => {
  const status = (attention: number, active: number) => ({ projects: [{ id: 'p', name: 'Shop', sessions: { needsAttention: attention, active } }] }) as unknown as HostStatus;
  it('starts silent, fires on change and never repeats', () => {
    const rules = new AlertRules();
    expect(rules.next(status(1, 1))).toEqual([]);
    expect(rules.next(status(1, 1))).toEqual([]);
    expect(rules.next(status(2, 1))).toEqual([{ key: 'p:attention', title: 'Shop', body: '2 sessions need your attention.', path: '/projects/p/sessions' }]);
    expect(rules.next(status(0, 1))).toEqual([]);
    expect(rules.next(status(0, 0)).map((a) => a.key)).toEqual(['p:quiet']);
    expect(rules.next(status(0, 0))).toEqual([]);
  });
});

describe('client', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });
  const storage = () => {
    const values = new Map<string, string>();
    return { getItem: (k: string) => values.get(k) ?? null, setItem: (k: string, v: string) => void values.set(k, v), removeItem: (k: string) => void values.delete(k), values };
  };
  const session = (minutes: number) => ({ token: 't'.repeat(8), expiresAt: new Date(Date.now() + minutes * 60_000).toISOString(), renewableUntil: new Date(Date.now() + 9e6).toISOString() });

  it('renews before expiry, signs out on 401 and stays signed in when the host is away', async () => {
    vi.useFakeTimers();
    const store = storage();
    const answers = vi.fn<(url: string, init: RequestInit) => Promise<Response>>();
    vi.stubGlobal('fetch', answers);
    answers.mockResolvedValueOnce(Response.json(session(60)));
    const client = new Client(store);
    await client.redeem('c');
    expect(client.signedIn).toBe(true);
    answers.mockRejectedValueOnce(new TypeError('offline')).mockResolvedValueOnce(Response.json(session(60)));
    await vi.advanceTimersByTimeAsync(30 * 60_000);
    expect(client.signedIn).toBe(true);
    await vi.advanceTimersByTimeAsync(30_000);
    expect(answers).toHaveBeenCalledTimes(3);
    for (const [url] of answers.mock.calls) expect(url).not.toContain('tttt');
    answers.mockResolvedValueOnce(Response.json({ code: 'sign-in-required', message: 'm' }, { status: 401 }));
    await expect(client.get('/status')).rejects.toMatchObject({ status: 401, code: 'sign-in-required' });
    expect(client.signedIn).toBe(false);
    expect(store.values.size).toBe(0);
  });
  it('ignores an expired or damaged stored session', () => {
    const store = storage();
    store.setItem('atlas.session', JSON.stringify(session(-1)));
    expect(new Client(store).signedIn).toBe(false);
    store.setItem('atlas.session', '{');
    expect(new Client(store).signedIn).toBe(false);
  });
});

describe('host codes', () => {
  it('explains known codes and keeps an unknown one readable', () => {
    expect(say('reviewNotIndependent')).toBe('Reviewer is not known to be independent');
    expect(say('somethingNewer')).toBe('Something newer');
  });
});
