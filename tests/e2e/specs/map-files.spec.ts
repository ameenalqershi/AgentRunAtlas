import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { expect, test, use } from './atlas';

const PLAN = `# Shop

## API {#api}
files: [src/api/**]
needs: [store]
- [x] Routes {#routes}
- [~] Limits {#limits}

## Store {#store}
files: [src/store/**]
links: [api]
- [ ] Schema {#schema}

## Web {#web}
files: [src/web/**]
needs: [api]
- [ ] Pages {#pages}
`;

test('the map shows a plan with a loop, attributes touches and folds', async ({ atlas, page }) => {
  const project = atlas.project('shop', { 'PLAN.md': PLAN, 'src/api/a.cs': '1', 'src/store/s.cs': '1', 'src/web/w.ts': '1', });
  const session = randomUUID();
  atlas.claude(project, session, 'user', 'x');
  atlas.claude(project, session, 'assistant', use('c', 'Edit', { file_path: join(project, 'src/api/a.cs') }));
  await atlas.cli('projects', 'add', project, '--logs', 'claude');
  await atlas.start();
  await atlas.signIn(page);
  await page.getByRole('link', { name: 'shop' }).click();
  await page.getByRole('link', { name: 'Map' }).click();
  const node = (id: string) => page.locator(`.react-flow__node[data-id="${id}"]`);
  await expect(page.locator('.react-flow__node')).toHaveCount(3);
  await expect(page.locator('.react-flow__edge')).toHaveCount(3);
  await expect(page.locator('.react-flow__edge.link')).toHaveCount(1);
  await expect(node('api')).toContainText('1 touch');

  for (const width of [320, 721, 956, 960, 1280]) {
    await page.setViewportSize({ width, height: 800 });
    await expect(node('api')).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), `no sideways scroll at ${width}`).toBeLessThanOrEqual(0);
  }
  const viewport = page.locator('.react-flow__viewport');
  const before = await viewport.getAttribute('style');
  await page.getByRole('button', { name: /zoom in/i }).click();
  await expect(viewport).not.toHaveAttribute('style', before!);
  const zoomed = await viewport.getAttribute('style');
  const box = (await page.getByTestId('map').boundingBox())!;
  await page.mouse.move(box.x + 12, box.y + 12);
  await page.mouse.down();
  await page.mouse.move(box.x + 90, box.y + 60, { steps: 4 });
  await page.mouse.up();
  await expect(viewport).not.toHaveAttribute('style', zoomed!);

  await page.getByRole('button', { name: 'Collapse dependents of API' }).press('Enter');
  await expect(node('web')).toHaveCount(0);
  await page.getByRole('button', { name: /Expand all/ }).click();
  await expect(node('web')).toHaveCount(1);
  await page.getByLabel('Filter components').fill('store');
  await expect(page.locator('.react-flow__node')).toHaveCount(1);
  await page.getByLabel('Filter components').fill('');
  await node('api').focus();
  await page.keyboard.press('Enter');
  const detail = page.getByRole('region', { name: 'API' });
  await expect(detail).toContainText('1 reported by agents');
  await expect(detail.getByText('Reported', { exact: true })).toBeVisible();
  await expect(detail.getByText('Routes')).toBeVisible();

  // An invalid edit keeps the last valid plan and names the line.
  atlas.write(join(project, 'PLAN.md'), PLAN.replace('{#store}', '{#api}'));
  await expect(page.getByText(/PLAN.md has an error on line/)).toBeVisible();
  await expect(page.locator('.react-flow__node')).toHaveCount(3);
});

test('the explorer pages through a large directory and never guesses an actor', async ({ atlas, page }) => {
  const files = Object.fromEntries(Array.from({ length: 450 }, (_, i) => [`data/f${String(i).padStart(3, '0')}.txt`, 'x'.repeat(i)]));
  const project = atlas.project('big', { ...files, 'node_modules/p/i.js': '1' });
  await atlas.cli('projects', 'add', project, '--logs', 'none');
  await atlas.start();
  await atlas.signIn(page);
  await page.getByRole('link', { name: 'big' }).click();
  await page.getByRole('link', { name: 'Files' }).click();
  await expect(page.getByRole('link', { name: 'data/' })).toBeVisible();
  await expect(page.getByRole('main')).not.toContainText('node_modules');
  await page.getByRole('link', { name: 'data/' }).click();
  await expect(page.getByText('200 of 450 entries')).toBeVisible();
  await page.getByRole('button', { name: 'Load more' }).click();
  await page.getByRole('button', { name: 'Load more' }).click();
  await expect(page.getByText('450 of 450 entries')).toBeVisible();
  await expect(page.getByText('f449.txt')).toBeVisible();

  atlas.write(join(project, 'data/new file.txt'), 'hello');
  const writes = page.getByRole('region', { name: 'Recent writes' });
  await expect(writes).toContainText('data/new file.txt');
  await expect(writes).toContainText('actor unknown');
  await page.getByRole('button', { name: 'Show constellation' }).click();
  await expect(page.locator('.star').first()).toBeVisible();
  await page.reload();
  await expect(page.getByRole('navigation', { name: 'Directory' })).toContainText('data');
});
