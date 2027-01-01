import { randomUUID } from 'node:crypto';
import { Atlas, expect, test, use } from './atlas.ts';

test('a hub shows two computers, their sessions and a lost connection', async ({ page, atlas: hub }) => {
  test.slow();
  const computers = [new Atlas(), new Atlas()];
  try {
    await hub.startHub();
    for (const [index, computer] of computers.entries()) {
      const name = ['laptop', 'server'][index]!;
      const project = computer.project(`${name}-app`);
      computer.claude(project, randomUUID(), 'assistant', use('a', 'Edit', { file_path: `${project}/src/main.cs` }), 'tool_use');
      await computer.cli('projects', 'add', project, '--logs', 'claude');
      const ticket = /atlas-join-1\.\S+/.exec(await hub.cli('hub', 'enroll'))![0];
      await computer.cli('node', 'join', ticket, '--name', name, '--yes');
      await computer.cli('node', 'share', `${name}-app`, '--yes');
      await hub.cli('hub', 'approve', name, '--yes');
      await computer.start();
    }
    await hub.signIn(page, 'hub');
    await page.getByRole('link', { name: 'Fleet' }).click();
    const laptop = page.locator('[data-node=laptop]');
    await expect(laptop).toContainText('Online', { timeout: 20_000 });
    await expect(page.locator('[data-node=server]')).toContainText('Online');

    await page.getByLabel('Project').selectOption({ label: 'laptop-app (laptop)' });
    await expect(page.getByRole('navigation', { name: 'Views' }).getByRole('link')).toHaveText(['Sessions', 'Insights']);
    await expect(page.locator('[data-session]').first()).toBeVisible({ timeout: 20_000 });
    await expect(page.locator('body')).not.toContainText('main.cs');

    // Only the missing contact changes the state. The last data stays visible.
    await computers[0]!.kill();
    await page.goto(new URL('/fleet', page.url()).href);
    await expect(laptop).toContainText('Offline', { timeout: 80_000 });
    await expect(laptop).toContainText('No signed contact');
    await expect(page.locator('[data-node=server]')).toContainText('Online');
  } finally {
    await Promise.all(computers.map((computer) => computer.dispose()));
  }
});
