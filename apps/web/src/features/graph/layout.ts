import type { Component } from '../../api/types';

export interface Placed { id: string; x: number; y: number; layer: number }
export interface MapEdge { from: string; to: string; kind: 'needs' | 'link'; cyclic: boolean }
export const NODE_WIDTH = 220, NODE_HEIGHT = 92;

/** Edges between known components. `needs` edges that close a cycle are marked, not dropped. */
export function edgesOf(components: readonly Component[]): MapEdge[] {
  const ids = new Set(components.map((c) => c.id));
  const needs = new Map(components.map((c) => [c.id, c.needs.filter((n) => ids.has(n) && n !== c.id)]));
  const state = new Map<string, 'open' | 'done'>();
  const back = new Set<string>();
  // Iterative depth-first walk: a long chain must not exhaust the stack.
  for (const root of components) {
    if (state.has(root.id)) continue;
    const stack = [{ id: root.id, next: 0 }];
    state.set(root.id, 'open');
    while (stack.length) {
      const top = stack[stack.length - 1]!;
      const target = needs.get(top.id)![top.next++];
      if (target === undefined) {
        state.set(top.id, 'done');
        stack.pop();
      } else if (state.get(target) === 'open') back.add(`${top.id}\n${target}`);
      else if (!state.has(target)) {
        state.set(target, 'open');
        stack.push({ id: target, next: 0 });
      }
    }
  }
  return components.flatMap((c) => [
    ...needs.get(c.id)!.map((to): MapEdge => ({ from: c.id, to, kind: 'needs', cyclic: back.has(`${c.id}\n${to}`) })),
    ...c.links.filter((to) => ids.has(to) && to !== c.id).map((to): MapEdge => ({ from: c.id, to, kind: 'link', cyclic: false })),
  ]);
}

/** Layers by dependency depth: a component stands below everything that it needs. The result
 * depends only on identifiers and edges, so activity never moves a component. */
export function layout(components: readonly Component[], edges: readonly MapEdge[], columns = 6): Placed[] {
  const needs = new Map<string, string[]>(components.map((c) => [c.id, []]));
  for (const edge of edges) if (edge.kind === 'needs' && !edge.cyclic) needs.get(edge.from)!.push(edge.to);
  const depth = new Map<string, number>();
  for (const root of components) {
    const stack = [root.id];
    while (stack.length) {
      const id = stack[stack.length - 1]!;
      const waiting = needs.get(id)!.filter((n) => !depth.has(n));
      if (waiting.length) {
        stack.push(...waiting);
        continue;
      }
      stack.pop();
      depth.set(id, Math.max(-1, ...needs.get(id)!.map((n) => depth.get(n)!)) + 1);
    }
  }
  const layers: Component[][] = [];
  for (const component of components) (layers[depth.get(component.id)!] ??= []).push(component);
  const order = new Map<string, number>();
  const placed: Placed[] = [];
  let y = 0;
  layers.forEach((layer, index) => {
    const weight = (c: Component) => {
      const above = needs.get(c.id)!.map((n) => order.get(n)!);
      return above.length ? above.reduce((a, b) => a + b, 0) / above.length : Number.MAX_SAFE_INTEGER;
    };
    const sorted = layer.map((c) => ({ c, w: weight(c) })).sort((a, b) => a.w - b.w || (a.c.id < b.c.id ? -1 : 1));
    sorted.forEach(({ c }, position) => {
      const row = Math.floor(position / columns), column = position % columns;
      const inRow = Math.min(columns, sorted.length - row * columns);
      const x = (column - (inRow - 1) / 2) * (NODE_WIDTH + 48);
      order.set(c.id, x);
      placed.push({ id: c.id, x, y: y + row * (NODE_HEIGHT + 36), layer: index });
    });
    y += Math.ceil(sorted.length / columns) * (NODE_HEIGHT + 36) + 44;
  });
  return placed;
}

/** Components hidden because every path to them starts at a collapsed component. */
export function hiddenBy(components: readonly Component[], edges: readonly MapEdge[], collapsed: ReadonlySet<string>): Set<string> {
  if (collapsed.size === 0) return new Set();
  const dependents = new Map<string, string[]>();
  const roots = new Set(components.map((c) => c.id));
  for (const edge of edges) {
    if (edge.kind !== 'needs' || edge.cyclic) continue;
    dependents.set(edge.to, [...(dependents.get(edge.to) ?? []), edge.from]);
    roots.delete(edge.from);
  }
  const visible = new Set<string>();
  const queue = [...roots];
  while (queue.length) {
    const id = queue.pop()!;
    if (visible.has(id)) continue;
    visible.add(id);
    if (!collapsed.has(id)) queue.push(...(dependents.get(id) ?? []));
  }
  return new Set(components.filter((c) => !visible.has(c.id)).map((c) => c.id));
}

/** Seven steps of one hue. Zero has no fill. Square root keeps small counts apart. */
export function heat(value: number, max: number): number {
  return value <= 0 || max <= 0 ? 0 : Math.max(1, Math.min(6, Math.ceil(Math.sqrt(value / max) * 6)));
}
