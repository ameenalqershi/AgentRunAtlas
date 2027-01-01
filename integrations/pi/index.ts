// AgentRunAtlas extension for pi (https://pi.dev). It reports lifecycle and tool metadata to the
// local `atlas` command. It never sends prompts, answers, tool arguments, output or file contents,
// it never changes what pi does, and it stays silent when Atlas is absent or the project is not approved.
import { spawn, type ChildProcess } from "node:child_process";
import { randomUUID } from "node:crypto";

type Json = Record<string, unknown>;
interface Context { cwd: string; sessionManager: { getSessionId(): string } }
interface Pi { on(event: string, handler: (event: any, ctx: Context) => unknown): void }

const COMMAND = process.env.ATLAS_COMMAND ?? "agentrunatlas";
const MAX_QUEUE = 256 * 1024;
const WRITES = new Set(["write", "edit"]);

/** One `agentrunatlas emit --stream` process for a session. Every failure ends reporting, never pi's work. */
export class Reporter {
  #child: ChildProcess | undefined;
  #count = 0;
  readonly #run = randomUUID();
  readonly session: string;
  dropped = 0;

  constructor(session: string, cwd: string, command: string = COMMAND) {
    this.session = session;
    try {
      const child = spawn(command, ["emit", "--stream"], { cwd, stdio: ["pipe", "ignore", "ignore"], windowsHide: true });
      this.#child = child;
      const stop = () => { if (this.#child === child) this.#child = undefined; };
      child.once("error", stop);
      child.once("exit", stop);
      child.stdin!.on("error", stop);
      // The reporter must not keep pi running.
      child.unref();
      (child.stdin as unknown as { unref?: () => void }).unref?.();
    } catch {
      this.#child = undefined;
    }
  }
  get running(): boolean {
    return this.#child !== undefined;
  }
  send(kind: string, fields: Json = {}): void {
    const input = this.#child?.stdin;
    if (!input?.writable) return;
    if (input.writableLength > MAX_QUEUE) {
      this.dropped++;
      return;
    }
    input.write(JSON.stringify({
      schema: 1, provider: "pi", session: this.session, event: `${this.#run}:${++this.#count}`, kind, at: new Date().toISOString(), ...fields,
    }) + "\n");
  }
  /** Ends the input and gives the process a short time to store what it received. */
  close(limit = 1_000): Promise<void> {
    const child = this.#child;
    if (!child) return Promise.resolve();
    return new Promise((done) => {
      const timer = setTimeout(() => { child.kill(); done(); }, limit);
      child.once("exit", () => { clearTimeout(timer); done(); });
      child.stdin!.end();
    });
  }
}

/** Identifiers and states of a `todo` result. The text of an item is never read into an event. */
export function todos(toolName: string, result: unknown): { task: string; taskStatus: string }[] {
  const list = toolName === "todo" ? (result as { details?: { todos?: unknown } } | undefined)?.details?.todos : undefined;
  if (!Array.isArray(list)) return [];
  return list.slice(0, 100).flatMap((item: { id?: unknown; done?: unknown }) =>
    (typeof item?.id === "number" || typeof item?.id === "string") && typeof item.done === "boolean"
      ? [{ task: String(item.id).slice(0, 256), taskStatus: item.done ? "completed" : "pending" }] : []);
}

export function connect(pi: Pi, create: (session: string, cwd: string) => Reporter = (session, cwd) => new Reporter(session, cwd)): void {
  let reporter: Reporter | undefined;
  let turn: string | undefined;
  let failed = false;
  let known = new Map<string, string>();
  const on = (event: string, handler: (event: any, ctx: Context) => unknown) =>
    pi.on(event, async (value, ctx) => {
      try {
        await handler(value, ctx);
      } catch {
        // Observation must never fail an agent action. Returning nothing also changes nothing in pi.
      }
    });

  on("session_start", async (event, ctx) => {
    await reporter?.close();
    reporter = create(ctx.sessionManager.getSessionId(), ctx.cwd);
    turn = undefined;
    known = new Map();
    reporter.send(event.reason === "startup" || event.reason === "new" ? "session.started" : "session.resumed");
  });
  on("agent_start", () => {
    // pi can start the loop again inside one request, for example after a retry.
    if (turn) return;
    turn = randomUUID();
    failed = false;
    reporter?.send("turn.started", { turn });
  });
  on("turn_end", (event) => { failed = event.outcome === "error"; });
  on("agent_settled", (event) => {
    if (!turn) return;
    reporter?.send(event.aborted ? "turn.interrupted" : failed ? "turn.failed" : "turn.completed", { turn });
    turn = undefined;
  });
  on("tool_execution_start", (event) => {
    const path = WRITES.has(event.toolName) ? event.args?.path : undefined;
    reporter?.send("tool.started", { call: event.toolCallId, tool: event.toolName, ...(turn ? { turn } : {}), ...(typeof path === "string" && path.length <= 4096 ? { path } : {}) });
  });
  on("tool_execution_end", (event) => {
    reporter?.send(event.isError ? "tool.failed" : "tool.completed", { call: event.toolCallId, tool: event.toolName, ...(turn ? { turn } : {}) });
    if (event.isError) return;
    const list = todos(event.toolName, event.result);
    if (event.toolName !== "todo" || !Array.isArray(event.result?.details?.todos)) return;
    const next = new Map(list.map((item) => [item.task, item.taskStatus]));
    for (const [task, taskStatus] of next) if (known.get(task) !== taskStatus) reporter?.send("task.updated", { task, taskStatus });
    for (const task of known.keys()) if (!next.has(task)) reporter?.send("task.updated", { task, taskStatus: "deleted" });
    known = next;
  });
  on("ui_prompt_start", () => reporter?.send("attention.requested", turn ? { turn } : {}));
  on("session_shutdown", async (event) => {
    if (event.reason !== "reload") reporter?.send("session.ended");
    const ending = reporter;
    reporter = undefined;
    await ending?.close();
  });
}

export default connect;
