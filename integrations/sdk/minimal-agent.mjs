// Smallest complete provider: an "agent" that reports one session to Atlas.
//
//   agentrunatlas projects add . --logs none
//   node integrations/sdk/minimal-agent.mjs
//
// The contract is in docs/integrations/generic-events.md. An event has no field for prompts,
// arguments, output or file contents.
import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";

const session = `example-${randomUUID()}`;
const atlas = spawn(process.env.ATLAS_COMMAND ?? "agentrunatlas", ["emit", "--stream", ...process.argv.slice(2)], { stdio: ["pipe", "inherit", "inherit"] });
atlas.on("error", () => {
  // Reporting is optional. A real agent continues its work here.
  console.error("agentrunatlas is not installed");
});
let count = 0;
const report = (kind, fields = {}) =>
  atlas.stdin.writable && atlas.stdin.write(JSON.stringify({ schema: 1, provider: "generic", session, event: String(++count), kind, at: new Date().toISOString(), ...fields }) + "\n");
atlas.stdin.on("error", () => {});

const wait = (ms) => new Promise((done) => setTimeout(done, ms));
report("session.started");
report("turn.started", { turn: "1" });
report("task.updated", { task: "1", taskStatus: "in_progress" });
report("tool.started", { turn: "1", call: "a", tool: "edit", path: "src/example.txt" });
await wait(200);
report("tool.completed", { turn: "1", call: "a", tool: "edit" });
report("task.updated", { task: "1", taskStatus: "completed" });
report("turn.completed", { turn: "1" });
report("session.ended");
atlas.stdin.end();
