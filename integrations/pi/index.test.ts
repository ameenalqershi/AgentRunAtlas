import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { test } from "node:test";
import { connect, Reporter, todos } from "./index.ts";

const CLI = process.env.ATLAS_CLI ?? resolve(import.meta.dirname, "../../src/AgentRunAtlas.Cli/bin/Release/net10.0/agentrunatlas.dll");
const posix = process.platform !== "win32";

function harness(create: (session: string, cwd: string) => Reporter) {
  const handlers = new Map<string, (event: any, ctx: any) => unknown>();
  connect({ on: (name, handler) => void handlers.set(name, handler) }, create);
  const ctx = { cwd: "", sessionManager: { getSessionId: () => "PRIVATE_SESSION" } };
  return { ctx, fire: async (name: string, event: object = {}) => assert.equal(await handlers.get(name)!({ type: name, ...event }, ctx), undefined) };
}
function folder(t: { after(fn: () => void): void }) {
  const path = realpathSync(mkdtempSync(join(tmpdir(), "atlas-pi-")));
  t.after(() => rmSync(path, { recursive: true, force: true }));
  return path;
}

class Recorder {
  sent: Record<string, unknown>[] = [];
  closed = 0;
  send(kind: string, fields: object = {}) { this.sent.push({ kind, ...fields }); }
  async close() { this.closed++; }
}

test("lifecycle, tool and todo events carry metadata only", async () => {
  const recorder = new Recorder();
  const { fire } = harness(() => recorder as unknown as Reporter);
  await fire("session_start", { reason: "startup" });
  await fire("agent_start");
  await fire("tool_execution_start", { toolCallId: "1", toolName: "write", args: { path: "src/a.ts", content: "PRIVATE" } });
  await fire("tool_execution_end", { toolCallId: "1", toolName: "write", isError: true, result: "PRIVATE" });
  await fire("tool_execution_start", { toolCallId: "2", toolName: "bash", args: { command: "PRIVATE", path: "x" } });
  const list = (items: object[]) => fire("tool_execution_end", { toolCallId: "2", toolName: "todo", isError: false, result: { details: { todos: items } } });
  await list([{ id: 1, text: "PRIVATE", done: false }, { id: 2, text: "PRIVATE", done: false }]);
  await list([{ id: 1, text: "PRIVATE", done: true }]);
  await fire("agent_start");
  await fire("turn_end", { outcome: "error" });
  await fire("agent_settled", { aborted: false });
  await fire("session_shutdown", { reason: "quit" });
  assert.deepEqual(recorder.sent.map((e) => e.kind), ["session.started", "turn.started", "tool.started", "tool.failed", "tool.started", "tool.completed",
    "task.updated", "task.updated", "tool.completed", "task.updated", "task.updated", "turn.failed", "session.ended"]);
  assert.equal(recorder.sent[2]!.path, "src/a.ts");
  assert.equal(recorder.sent[4]!.path, undefined);
  assert.deepEqual(recorder.sent.slice(9, 11).map((e) => [e.task, e.taskStatus]), [["1", "completed"], ["2", "deleted"]]);
  assert.ok(!JSON.stringify(recorder.sent).includes("PRIVATE"));
  assert.equal(recorder.closed, 1);
});

test("unexpected events never fail the agent", async () => {
  const { fire } = harness(() => { throw new Error("broken"); });
  await fire("session_start", { reason: "startup" });
  for (const name of ["agent_start", "tool_execution_start", "tool_execution_end", "agent_settled", "session_shutdown"]) await fire(name, { args: null, result: null });
  assert.deepEqual(todos("todo", { details: { todos: [null, { id: {} }, { id: 1, done: "yes" }] } }), []);
});

test("an absent command is ignored", async (t) => {
  const reporter = new Reporter("s", folder(t), join(tmpdir(), "no-such-atlas"));
  reporter.send("session.started");
  await new Promise((done) => setTimeout(done, 200));
  assert.equal(reporter.running, false);
  reporter.send("session.ended");
  await reporter.close();
});

test("a command that hangs is stopped and its queue is bounded", { skip: !posix }, async (t) => {
  const script = join(folder(t), "hang");
  writeFileSync(script, "#!/bin/sh\nexec sleep 30\n");
  chmodSync(script, 0o755);
  const reporter = new Reporter("s", tmpdir(), script);
  for (let i = 0; i < 5000; i++) reporter.send("session.resumed");
  assert.ok(reporter.dropped > 0);
  const started = Date.now();
  await reporter.close(200);
  assert.ok(Date.now() - started < 2_000);
});

test("events reach a real Atlas store", { skip: !posix || !existsSync(CLI) }, async (t) => {
  const root = folder(t);
  const project = join(root, "project");
  const env = { ...process.env, ATLAS_HOME: join(root, "state") };
  const command = join(root, "agentrunatlas");
  writeFileSync(command, `#!/bin/sh\nATLAS_HOME='${env.ATLAS_HOME}' exec ${CLI.endsWith(".dll") ? `dotnet '${CLI}'` : `'${CLI}'`} "$@"\n`);
  chmodSync(command, 0o755);
  mkdirSync(project);
  const reporter = new Reporter("early", project, command);
  reporter.send("session.started");
  await reporter.close(10_000);
  assert.deepEqual(readdirSync(join(env.ATLAS_HOME, "projects")), [], "an unapproved project stores nothing");

  execFileSync(command, ["projects", "add", project, "--logs", "none"], { env });
  const { fire, ctx } = harness((session, cwd) => {
    const real = new Reporter(session, cwd, command);
    const close = real.close.bind(real);
    real.close = () => close(10_000);
    return real;
  });
  ctx.cwd = project;
  await fire("session_start", { reason: "startup" });
  await fire("agent_start");
  await fire("tool_execution_start", { toolCallId: "PRIVATE_CALL", toolName: "edit", args: { path: "PRIVATE_FILE", newText: "PRIVATE" } });
  await fire("tool_execution_end", { toolCallId: "PRIVATE_CALL", toolName: "edit", isError: false });
  await fire("agent_settled", { aborted: false });
  await fire("session_shutdown", { reason: "quit" });
  const [id] = JSON.parse(execFileSync(command, ["projects", "--json"], { env }).toString()).map((p: { id: string }) => p.id);
  const bytes = readFileSync(join(env.ATLAS_HOME, "projects", id, "ingress.sqlite"));
  assert.ok(bytes.length > 4096);
  assert.ok(!bytes.includes("PRIVATE"));
});
