import { test as base, type Page } from '@playwright/test';
import { execFile, spawn, type ChildProcess } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { appendFileSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { promisify } from 'node:util';

const CLI = process.env.ATLAS_CLI ?? resolve(import.meta.dirname, '../../../src/AgentRunAtlas.Cli/bin/Release/net10.0/agentrunatlas.dll');
const run = promisify(execFile);

/** Runs the built command line program with its own state directory and synthetic agent logs. */
export class Atlas {
  readonly root = realpathSync(mkdtempSync(join(tmpdir(), 'atlas-e2e-')));
  readonly #env = {
    ...process.env, ATLAS_HOME: join(this.root, 'state'), CLAUDE_CONFIG_DIR: join(this.root, 'claude'), CODEX_HOME: join(this.root, 'codex'),
    DOTNET_CLI_TELEMETRY_OPTOUT: '1', NO_PROXY: '127.0.0.1',
  };
  #hosts: ChildProcess[] = [];

  project(name: string, files: Record<string, string> = { 'src/main.cs': '// fixture' }): string {
    const path = join(this.root, name);
    for (const [file, text] of Object.entries(files)) this.write(join(path, file), text);
    return path;
  }
  write(path: string, text: string): void {
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(path, text);
  }
  claude(project: string, session: string, type: 'user' | 'assistant', content: unknown, stop?: string): void {
    const folder = join(this.root, 'claude', 'projects', project.replace(/[^A-Za-z0-9]/g, '-'));
    mkdirSync(folder, { recursive: true });
    appendFileSync(join(folder, `${session}.jsonl`), JSON.stringify({
      type, sessionId: session, uuid: randomUUID(), cwd: project, timestamp: new Date().toISOString(), message: { content, stop_reason: stop ?? null },
    }) + '\n');
  }
  async cli(...args: string[]): Promise<string> {
    const [file, prefix] = CLI.endsWith('.dll') ? ['dotnet', [CLI]] : [CLI, []];
    return (await run(file, [...prefix, ...args], { env: this.#env })).stdout;
  }
  async start(port = 0): Promise<void> {
    await this.run('is listening on', 'up', '--no-open', '--port', String(port));
  }
  async startHub(): Promise<void> {
    await this.run('Add a computer with', 'hub', 'up', '--no-open', '--port', '0', '--listen', '127.0.0.1:0');
  }
  private async run(ready: string, ...args: string[]): Promise<void> {
    const [file, prefix] = CLI.endsWith('.dll') ? ['dotnet', [CLI]] : [CLI, []];
    const host = spawn(file, [...prefix, ...args], { env: this.#env, stdio: ['ignore', 'pipe', 'pipe'] });
    this.#hosts.push(host);
    await new Promise<void>((done, fail) => {
      let output = '';
      const read = (chunk: Buffer) => {
        output += chunk.toString();
        if (output.includes(ready)) done();
      };
      host.stdout!.on('data', read);
      host.stderr!.on('data', read);
      host.once('exit', (code) => fail(new Error(`The host ended with ${code}: ${output}`)));
    });
  }
  /** Ends every process without a shutdown, as a crash does. */
  async kill(): Promise<void> {
    for (const host of this.#hosts.splice(0)) {
      if (host.exitCode !== null) continue;
      const ended = new Promise((done) => host.once('exit', done));
      host.kill('SIGKILL');
      await ended;
    }
  }
  async address(): Promise<URL> {
    return new URL((JSON.parse(await this.cli('status', '--json')) as { address: string }).address);
  }
  async signIn(page: Page, ...group: 'hub'[]): Promise<void> {
    const link = /http:\/\/\S+#launch=\S+/.exec(await this.cli(...group, 'open', '--print'))![0];
    await page.goto(link);
  }
  async dispose(): Promise<void> {
    await this.kill();
    rmSync(this.root, { recursive: true, force: true, maxRetries: 5 });
  }
}

export const use = (id: string, name: string, input: unknown = {}) => [{ type: 'tool_use', id, name, input }];
export const result = (id: string, failed = false) => [{ type: 'tool_result', tool_use_id: id, is_error: failed, content: 'PRIVATE_OUTPUT' }];

export const test = base.extend<{ atlas: Atlas }>({
  atlas: async ({}, provide) => {
    const atlas = new Atlas();
    await provide(atlas);
    await atlas.dispose();
  },
});
export { expect } from '@playwright/test';
