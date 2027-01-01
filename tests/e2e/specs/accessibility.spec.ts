import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { join } from 'node:path';
import { expect, result, test, use } from './atlas';

const axe = readFileSync(createRequire(import.meta.url).resolve('axe-core/axe.min.js'), 'utf8');
interface Violation { id: string; nodes: { html: string }[] }

test('no view has a violation that the axe rules can find', async ({ atlas, page }) => {
  const project = atlas.project('alpha', { 'PLAN.md': '# Shop\n\n## API {#api}\nfiles: [src/**]\n- [~] Orders {#orders}\n', 'src/main.cs': 'class A { }\n' });
  const git = (...args: string[]) => execFileSync('git', ['-c', 'user.name=Synthetic', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false', ...args], { cwd: project, stdio: 'pipe' });
  git('init', '-b', 'main');
  git('add', '-A');
  git('commit', '-m', 'Synthetic');
  const session = randomUUID();
  atlas.claude(project, session, 'user', 'x');
  atlas.claude(project, session, 'assistant', use('a', 'Edit', { file_path: join(project, 'src/main.cs') }));
  atlas.claude(project, session, 'user', result('a', true));
  atlas.claude(project, session, 'assistant', use('b', 'Bash'));
  await atlas.cli('projects', 'add', project, '--logs', 'claude');
  await atlas.start();

  await page.goto((await atlas.address()).href);
  await check('sign-in');
  await atlas.signIn(page);
  await expect(page.getByRole('link', { name: 'alpha' })).toBeVisible();
  await check('projects');
  await page.getByRole('link', { name: 'alpha' }).click();
  for (const colorScheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme });
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 800 });
      for (const view of ['Tasks', 'Map', 'Files', 'Insights', 'Repository', 'Sessions']) {
        await page.getByRole('navigation', { name: 'Views' }).getByRole('link', { name: view }).click();
        await expect(page.getByText(/^Loading/)).toHaveCount(0);
        await check(`${view}, ${colorScheme}, ${width}`);
        expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), `${view} at ${width} scrolls sideways`).toBeLessThanOrEqual(0);
      }
      await page.locator('[data-session]').getByRole('link').click();
      await expect(page.getByRole('button', { name: 'Delete data' })).toBeVisible();
      await check(`session, ${colorScheme}, ${width}`);
    }
  }

  async function check(where: string): Promise<void> {
    await page.evaluate(axe);
    const violations = await page.evaluate(async () => (await (globalThis as unknown as { axe: { run: () => Promise<{ violations: Violation[] }> } }).axe.run()).violations);
    expect(violations.map((v) => `${v.id}: ${v.nodes[0]?.html}`), where).toEqual([]);
  }
});
