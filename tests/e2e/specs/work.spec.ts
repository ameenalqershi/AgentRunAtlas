import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { expect, result, test, use } from './atlas';

test('conflicts, changed symbols, timing, tasks and evidence are shown with their certainty', async ({ atlas, page }) => {
  const project = atlas.project('alpha', { 'src/store.cs': 'class Store { void Keep() { } }\n', 'src/user.cs': 'class User { void Go() => Keep(); }\n' });
  const git = (...args: string[]) => execFileSync('git', ['-c', 'user.name=Synthetic', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false', ...args], { cwd: project, encoding: 'utf8', stdio: 'pipe' });
  git('init', '-b', 'main');
  git('add', '-A');
  git('commit', '-m', 'Synthetic');
  git('checkout', '-b', 'feature');
  atlas.write(join(project, 'src/store.cs'), 'class Store { void Keep() { return; } void Added() { } }\n');
  git('commit', '-am', 'Synthetic');
  for (const session of [randomUUID(), randomUUID()]) {
    atlas.claude(project, session, 'user', 'PRIVATE_PROMPT');
    atlas.claude(project, session, 'assistant', use(`call-${session}`, 'Edit', { file_path: join(project, 'src/store.cs'), new_string: 'PRIVATE_EDIT' }));
    atlas.claude(project, session, 'user', result(`call-${session}`));
  }
  await atlas.cli('projects', 'add', project, '--logs', 'claude');
  await atlas.cli('tasks', 'add', 'API-1', '--title', 'Write the endpoint', '--scope', 'src/**');
  await atlas.start();
  await atlas.signIn(page);
  await page.getByRole('link', { name: 'alpha' }).click();

  await page.getByRole('link', { name: 'Insights' }).click();
  const conflicts = page.getByRole('region', { name: 'Possible conflicts' });
  await expect(conflicts).toContainText('Inferred', { timeout: 10_000 });
  await expect(conflicts).toContainText('src/store.cs');
  const changes = page.getByRole('region', { name: 'Committed changes' });
  await expect(changes).toContainText('1 file changed since main');
  await changes.getByText('src/store.cs').click();
  await expect(changes).toContainText('Store.Added()');
  await expect(changes.getByRole('region', { name: 'May be affected' })).toContainText('src/user.cs');
  await expect(page.getByRole('region', { name: 'Time by tool' }).getByRole('row').filter({ hasText: 'Edit' })).toContainText('2');

  // A command in a terminal reaches the open page without a reload.
  await page.getByRole('link', { name: 'Tasks' }).click();
  const task = page.locator('[data-task="API-1"]');
  await expect(task).toContainText('Free to claim');
  await atlas.cli('tasks', 'claim', 'API-1', '--agent', 'claude');
  await expect(task).toContainText('Held by claude');
  await atlas.cli('evidence', 'add', '--kind', 'check', '--subject', 'build', '--task', 'API-1');
  await task.getByRole('button').click();
  const gate = page.getByRole('region', { name: 'Acceptance of API-1' });
  await expect(gate).toContainText('Pending');
  await expect(gate).toContainText('only reported');
  await expect(page.getByRole('region', { name: 'Evidence', exact: true })).toContainText('Reported');
  // The page can show an approval, but never give one.
  await expect(page.getByRole('button', { name: /approve/i })).toHaveCount(0);
  await page.setViewportSize({ width: 380, height: 800 });
  for (const tab of ['Tasks', 'Insights']) {
    await page.getByRole('link', { name: tab }).click();
    await expect(page.getByRole('heading', { level: 1 })).toContainText(tab);
    await expect.poll(() => page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(380);
  }
  expect(await page.content()).not.toContain('PRIVATE_');
});
