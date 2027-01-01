import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import { expect, result, test, use } from './atlas';

test('a real log reaches the page live, with no private text', async ({ atlas, page }) => {
  const project = atlas.project('alpha');
  const session = randomUUID();
  atlas.claude(project, session, 'user', 'PRIVATE_PROMPT');
  await atlas.cli('projects', 'add', project, '--logs', 'claude');
  await atlas.start();
  const requests: string[] = [];
  page.on('request', (request) => requests.push(request.url()));
  await atlas.signIn(page);

  // The one-time code leaves the address at once, and no request carries a credential in its URL.
  await expect(page).toHaveURL(/127\.0\.0\.1:\d+\/$/);
  await page.getByRole('link', { name: 'alpha' }).click();
  await expect(page.getByText('Live', { exact: true })).toBeVisible();
  const card = page.locator('[data-session]');
  await expect(card).toHaveCount(1);
  await expect(card.getByText('Active', { exact: true })).toBeVisible();

  atlas.claude(project, session, 'assistant', use('call-1', 'Edit', { file_path: join(project, 'src/main.cs'), new_string: 'PRIVATE_EDIT' }));
  await expect(card.getByRole('list', { name: 'Running tools' })).toContainText('src/main.cs', { timeout: 10_000 });
  atlas.claude(project, session, 'user', result('call-1', true));
  atlas.claude(project, session, 'assistant', [{ type: 'text', text: 'PRIVATE_ANSWER' }], 'end_turn');
  // A stopped turn is idle. It is not shown as ended or completed.
  await expect(card.getByText('Idle', { exact: true })).toBeVisible();
  await expect(card).toContainText('1 failed tool');
  await expect(page.getByRole('region', { name: 'Latest activity' })).toContainText(/Edit failed in/);
  const lane = page.getByRole('region', { name: 'Timeline' }).getByRole('img');
  await expect(lane).toHaveAccessibleName(/1 tool call, 1 failed/);
  const box = (await lane.boundingBox())!;
  await page.mouse.move(box.x + box.width - 3, box.y + box.height / 2);
  await expect(page.getByRole('region', { name: 'Timeline' })).toContainText('Edit');

  await card.getByRole('link').click();
  const detail = page.getByRole('region', { name: /^Claude Code/ });
  await expect(detail.getByRole('row').filter({ hasText: 'src/main.cs' })).toContainText('Failed');
  const html = await page.content();
  for (const secret of ['PRIVATE_', session, 'call-1', atlas.root]) expect(html).not.toContain(secret);
  expect(requests.filter((url) => /launch|token|bearer/i.test(url))).toEqual([]);

  // Deletion asks first, and the session stays gone after a reload.
  await detail.getByRole('button', { name: 'Delete data' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Keep' }).click();
  await expect(card).toHaveCount(1);
  await detail.getByRole('button', { name: 'Delete data' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Delete data' }).click();
  await expect(card).toHaveCount(0);
  await page.reload();
  await expect(page.getByText('No session yet')).toBeVisible();
  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByText('agentrunatlas open', { exact: true })).toBeVisible();
  await page.goBack();
  await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible();
  // A new link in the same tab differs only after the #, and still signs in.
  await atlas.signIn(page);
  await expect(page.getByRole('link', { name: 'alpha' })).toBeVisible();
});

test('projects stay separate through switching, a crash and recovery', async ({ atlas, page }) => {
  const [alpha, beta] = [atlas.project('alpha'), atlas.project('beta')];
  const [one, two] = [randomUUID(), randomUUID()];
  atlas.claude(alpha, one, 'user', 'x');
  atlas.claude(beta, two, 'user', 'x');
  atlas.claude(beta, two, 'assistant', use('b', 'Bash'));
  for (const project of [alpha, beta, atlas.project('empty')]) await atlas.cli('projects', 'add', project, '--logs', 'claude');
  await atlas.start();
  const port = Number((await atlas.address()).port);
  await atlas.signIn(page);
  await expect(page.getByRole('main').getByRole('listitem')).toHaveCount(3);

  const picker = page.getByRole('combobox', { name: 'Project' });
  await picker.selectOption({ label: 'alpha' });
  const card = page.locator('[data-session]');
  await expect(card).toHaveCount(1);
  const alphaId = await card.getAttribute('data-session');
  await picker.selectOption({ label: 'beta' });
  await expect(card.getByText('Bash')).toBeVisible();
  expect(await card.getAttribute('data-session')).not.toBe(alphaId);
  // A session of one project cannot be opened inside the other.
  await page.goto(`${page.url()}/${alphaId}`);
  await expect(page.getByText('Not found')).toBeVisible();
  await picker.selectOption({ label: 'empty' });
  await expect(page.getByText('No session yet')).toBeVisible();
  await picker.selectOption({ label: 'beta' });
  await expect(card).toHaveCount(1);

  await atlas.kill();
  await expect(page.getByText('Offline', { exact: true })).toBeVisible();
  await expect(page.getByText('The last data stays visible')).toBeVisible();
  await expect(card).toHaveCount(1);
  // Work continues while the host is down, and the next start catches up.
  atlas.claude(beta, two, 'user', result('b'));
  atlas.claude(beta, two, 'assistant', [{ type: 'text', text: 'x' }], 'end_turn');
  await atlas.start(port);
  // A restarted host has new credentials, so the page asks for a new link instead of showing old data.
  await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible({ timeout: 40_000 });
  await atlas.signIn(page);
  await picker.selectOption({ label: 'beta' });
  await expect(card.getByText('Idle', { exact: true })).toBeVisible();
});

test('a signed-out visitor and a used link see the sign-in page', async ({ atlas, page }) => {
  await atlas.cli('projects', 'add', atlas.project('alpha'), '--logs', 'none');
  await atlas.start();
  const link = /http:\/\/\S+#launch=\S+/.exec(await atlas.cli('open', '--print'))![0];
  await page.goto((await atlas.address()).href);
  await page.getByLabel(/paste the link/).fill('http://example.invalid/');
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('alert')).toContainText('Paste the whole link');
  await page.getByLabel(/paste the link/).fill(link);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Projects' })).toBeVisible();
  const other = await page.context().browser()!.newPage();
  await other.goto(link);
  await expect(other.getByRole('alert')).toContainText('already used');
  await other.close();
});
