import type { FileEntry } from '../../api/types';

export interface Star { entry: FileEntry; x: number; y: number; r: number }
const GAP = 4, GOLDEN = Math.PI * (3 - Math.sqrt(5));

/** Places circles outward along a golden-angle spiral without overlap. Area follows size on a
 * logarithmic scale. The same entries always give the same picture. */
export function constellation(entries: readonly FileEntry[], limit = 300): { stars: Star[]; size: number } {
  const radius = (e: FileEntry) => Math.min(34, 4 + Math.sqrt(Math.log2(1 + e.size)) * (e.directory ? 6.2 : 4.4));
  const sorted = [...entries].sort((a, b) => radius(b) - radius(a) || (a.path < b.path ? -1 : 1)).slice(0, limit);
  const stars: Star[] = [];
  let size = 60;
  for (const entry of sorted) {
    const r = radius(entry);
    for (let step = 0; ; step++) {
      const distance = 3.2 * Math.sqrt(step), angle = step * GOLDEN;
      const x = distance * Math.cos(angle) * 1.25, y = distance * Math.sin(angle) * 0.9;
      if (stars.every((s) => (s.x - x) ** 2 + (s.y - y) ** 2 >= (s.r + r + GAP + (s.r > 20 || r > 20 ? 14 : 0)) ** 2)) {
        stars.push({ entry, x, y, r });
        size = Math.max(size, Math.abs(x) + r + 24, Math.abs(y) + r + 24);
        break;
      }
    }
  }
  return { stars, size };
}
