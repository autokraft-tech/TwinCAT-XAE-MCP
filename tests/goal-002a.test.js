"use strict";
// Run with an independent Release build in TE1000_DAEMON_EXE. Never use a live pipe.
const { test, after } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const net = require("node:net");
const crypto = require("node:crypto");
const { spawnSync } = require("node:child_process");
const { McpClient } = require("./mcp-client");
const { offlineSchemas } = require("../offlineSchemas");

const names = ["Core", "Components", "Process", "Simulation"].map(n => "NexPlc_" + n);
const roots = names.map(rootId => ({
  rootId, manager: "FixtureSM", tree: "TIPC^" + rootId + "^" + rootId + "项目",
  project: rootId + "/" + rootId + ".plcproj", configuration: "FixtureRelease",
  platform: "FixturePlatform", actions: ["read", "write", "build", "export"],
}));
const [core, components] = roots;
const dir = fs.mkdtempSync(path.join(os.tmpdir(), "goal002a-"));
after(() => fs.rmSync(dir, { recursive: true, force: true }));
const solution = path.join(dir, "fixture.sln");
fs.writeFileSync(solution, "Synthetic identity marker only");
const exe = process.env.TE1000_DAEMON_EXE;
assert.ok(exe && path.isAbsolute(exe), "set TE1000_DAEMON_EXE to an independent build");
const assembly = path.join(dir, "Te1000Daemon.exe");
fs.copyFileSync(exe, assembly);
const fixture = path.join(dir, "OfflineFixture.exe");
const compile = spawnSync(path.join(process.env.WINDIR, "Microsoft.NET/Framework64/v4.0.30319/csc.exe"),
  ["/nologo", "/platform:x64", "/out:" + fixture, "/reference:" + assembly, path.join(__dirname, "Goal002aFixture.cs")],
  { encoding: "utf8", windowsHide: true });
assert.equal(compile.status, 0, compile.stdout + compile.stderr);

const cleanEnv = Object.fromEntries(Object.entries(process.env).filter(([k]) =>
  !/^(TE1000_|GIT_|NODE_OPTIONS$)/i.test(k)));
const env = {
  ...cleanEnv, TE1000_MCP_SOLUTION_PATH: solution, TE1000_SESSION_MODE: "active",
  TE1000_PROGID: "Goal002a.Fixture.NoCOM", TE1000_DAEMON_AUTOSTART: "0",
  TE1000_DAEMON_CONNECT_MS: "150", TE1000_DAEMON_REQUEST_MS: "800",
  TE1000_OWNER_SESSION_ID: "1", TE1000_OWNER_SID: "fixture-private-sid",
  TE1000_DAEMON_EXE: path.join(dir, "not-installed.exe"),
};
// Proposed v2 profile encoding is a test vector, not authorization to deploy a profile.
const multi = list => ({ TE1000_ROOT_MANIFEST: JSON.stringify({ version: 2, roots: list }) });
function run(input, extra = {}) {
  const r = spawnSync(fixture, [], { input: JSON.stringify(input), cwd: dir, windowsHide: true,
    encoding: "utf8", timeout: 20000, env: { ...env, ...extra } });
  assert.equal(r.status, 0, "fixture execution: " + (r.error || r.stderr));
  return JSON.parse(r.stdout);
}
const policy = (action, payload, extra) => run({ kind: "policy", action, payload }, extra);
const probe = { action: "xae_probe", payload: {} };
function dispatch(steps, connected = true, extra = {}) {
  const out = run({ steps, connected }, { ...multi(roots), ...extra });
  assert.equal(out.opens, 0);
  assert.equal(out.sameSession, true);
  assert.ok(out.events.every(x => x.startsWith("lookup:")), JSON.stringify(out.events));
  return out.replies.map(reply => {
    assert.ok(reply.ok, reply.error);
    assert.doesNotMatch(JSON.stringify(reply.result), /fixture-private-sid|userSid|policyHash|TE1000_/i);
    return reply.result;
  });
}
function schema(name, payload) {
  const tool = offlineSchemas[name];
  assert.ok(tool, "missing MCP tool " + name);
  const result = tool.inputSchema.safeParse(payload);
  assert.ok(result.success, name + " rejects " + Object.keys(payload).join(",") + ": " + result.error?.message);
  for (const key of Object.keys(payload)) assert.deepEqual(result.data[key], payload[key]);
}
function inspect(section, change) {
  const [identity, data] = dispatch([probe, { action: "xae_inspect", reuse: true, change,
    payload: { section, rootId: core.rootId } }]);
  assert.equal(identity.status, "READY");
  assert.ok(identity.sessionRef && data);
  return data;
}

async function front(extra, runCase) {
  const trace = path.join(dir, crypto.randomUUID() + ".trace");
  const client = new McpClient({ ...Object.fromEntries(Object.keys(process.env)
    .filter(k => /^TE1000_/i.test(k)).map(k => [k, ""])), ...env, ...multi(roots), ...extra,
    GOAL002A_TRACE: trace, NODE_OPTIONS: '--require="' + path.join(__dirname, "goal-002a-guard.js").replaceAll("\\", "/") + '"' });
  try {
    await client.initialize();
    const call = async (name, args = {}) => {
      const reply = await client.request("tools/call", { name, arguments: args }, 4000);
      const text = reply.result?.content?.map(c => c.text).join("") || "";
      assert.doesNotMatch(JSON.stringify(reply), /fixture-private-sid|TE1000_OWNER|private-host/);
      assert.ok(!reply.error && !reply.result.isError, reply.error?.message || text);
      return JSON.parse(text);
    };
    await runCase(call);
    assert.deepEqual(fs.readFileSync(trace, "utf8").trim().split("\n"), ["loaded", "connect"]);
  } finally {
    client.close();
    assert.ok(fs.existsSync(trace), "client effect guard not loaded");
    assert.doesNotMatch(fs.readFileSync(trace, "utf8"), /spawn|foreign/);
  }
}
const pipeName = () => "goal002a-" + crypto.randomUUID();
for (const flag of ["0", "1"]) test("A01.no-daemon.autostart-" + flag, async () => {
  await front({ TE1000_DAEMON_PIPE: pipeName(), TE1000_DAEMON_AUTOSTART: flag }, async call => {
    const answer = await call("xae_probe");
    assert.equal(answer.status, "NO_DAEMON");
    assert.ok(Object.keys(answer).every(k => ["status", "reason"].includes(k)));
  });
});
for (const mode of ["active", "createOnce"]) test("A02.empty." + mode, () => {
  const [answer] = dispatch([probe], false, { TE1000_SESSION_MODE: mode });
  assert.equal(answer.status, "NO_SESSION");
  assert.equal(answer.sessionRef, undefined);
});

for (const field of ["executable", "userSid", "sessionId", "policyHash", "protocol", "disconnect"]) {
  test("A03.handshake." + field, async () => {
    const pipe = pipeName(), frames = [], sockets = new Set();
    const hash = policy("plc_library_list_references", {}, multi(roots)).hash;
    const identity = { pipe, executable: env.TE1000_DAEMON_EXE, userSid: env.TE1000_OWNER_SID,
      sessionId: 1, policyHash: hash, protocol: 2 };
    if (field !== "disconnect") identity[field] = field === "protocol" ? 1 : "private-host";
    let connections = 0;
    const server = net.createServer(socket => {
      connections++; sockets.add(socket);
      socket.on("error", () => {});
      socket.on("close", () => sockets.delete(socket));
      let buffer = "";
      socket.setEncoding("utf8").on("data", data => {
        buffer += data;
        while (buffer.includes("\n")) {
          const end = buffer.indexOf("\n"), req = JSON.parse(buffer.slice(0, end));
          buffer = buffer.slice(end + 1);
          frames.push(req.action);
          if (req.action !== "daemon_identity") { socket.destroy(); return; }
          socket.write(JSON.stringify({ id: req.id, ok: true, result: identity }) + "\n");
          if (field === "disconnect") socket.end();
        }
      });
    });
    await new Promise((resolve, reject) => server.once("error", reject).listen("\\\\.\\pipe\\" + pipe, resolve));
    try {
      await front({ TE1000_DAEMON_PIPE: pipe }, async call => {
        const answer = await call("xae_probe");
        const expected = field === "protocol" ? "UNSUPPORTED" : field === "disconnect" ? "STALE_SESSION" : "MISMATCH";
        assert.equal(answer.status, expected);
        assert.equal(connections, 1);
        assert.deepEqual(frames, ["daemon_identity"]);
      });
    } finally {
      for (const socket of sockets) socket.destroy();
      server.close();
    }
  });
}

test("A04.cached.repeat", () => {
  const [a, b] = dispatch([probe, probe]);
  assert.equal(a.status, "READY");
  assert.ok(a.sessionRef);
  assert.equal(a.sessionRef, b.sessionRef);
  assert.equal(a.manager, "FixtureSM");
});
test("A04.busy", () => {
  const [response] = dispatch([{ ...probe, change: "busy" }]);
  assert.equal(response.status, "BUSY");
});
for (const change of ["pid", "solution", "manager", "closed", "during", "branch", "head"]) {
  test("A05.stale." + change, () => {
    const answer = inspect("projects", change);
    assert.equal(answer.status, "STALE_SESSION");
    assert.equal(answer.projects, undefined);
  });
}
test("A06.environment.no-build-record", () => {
  const result = inspect("environment");
  assert.equal(result.status, "PARTIAL");
  assert.equal(result.host.value, "17.4");
  assert.equal(result.buildCompiler.value, null);
  assert.ok(result.buildCompiler.reason);
  assert.ok(result.host.source && result.host.observedAt);
});
for (const section of ["projects", "environment", "references", "dependencies"]) {
  test("A07.inspection-schema." + section, () => schema("xae_inspect",
    { sessionRef: "fixture", rootId: core.rootId, section }));
}
const referenceRows = [
  ["direct-a", ["Fixture", "library", "Fixture", "CompanyA", "1.2.3.4", "direct"]],
  ["same-name-b", ["Fixture", "library", "Fixture", "CompanyB", "2.0.0.0", "direct"]],
  ["floating", ["Fixture", "library", "Fixture", "CompanyA", "*", "direct"]],
  ["prefer-effective", ["effective", "placeholder", "Fixture", "CompanyA", "1.2.3.4", "effective"]],
  ["current-only", ["fallback", "placeholder", "Fixture", "CompanyB", "2.0.0.0", "current"]],
  ["missing", ["unresolved", "placeholder", null, null, null, "current"]],
];
for (const [index, [label, expected]] of referenceRows.entries()) {
  test("A07.reader." + label, () => {
    const { rows } = run({ kind: "references" });
    assert.equal(rows.length, referenceRows.length);
    assert.deepEqual(rows[index], expected);
  });
}
test("A07.unavailable-graph", () => {
  const result = inspect("dependencies");
  assert.equal(result.status, "PARTIAL");
  assert.equal(result.complete, false);
  assert.ok(result.reason);
});

// Never accept read operations that can expand their own permissions.
for (const key of ["mode", "solutionPath", "autostart"]) {
  test("A01.probe-rejects." + key, () => {
    schema("xae_probe", {});
    assert.equal(offlineSchemas.xae_probe.inputSchema.safeParse({
      [key]: key === "autostart" ? true : "unsafe",
    }).success, false);
  });
}
for (const section of ["projects", "environment", "dependencies"]) {
  test("A05.raw.no-session-ref." + section, () => {
    const result = run({ connected: false, steps: [{ action: "xae_inspect",
      payload: { rootId: core.rootId, section } }] }, multi(roots));
    const reply = result.replies[0];
    assert.equal(result.opens, 0);
    assert.deepEqual(result.events, []);
    assert.match(reply.error || reply.result?.status || "", /session|STALE_SESSION/i);
  });
}
const manifestPolicy = list => policy("plc_library_list_references", { rootId: core.rootId }, multi(list));
test("A08.fingerprint.reorder", () => {
  const a = manifestPolicy(roots), b = manifestPolicy([...roots].reverse());
  assert.ok(a.allowed && b.allowed);
  assert.match(a.hash, /^[0-9a-f]{64}$/i);
  assert.equal(a.hash, b.hash);
  assert.notEqual(a.hash, policy("plc_library_list_references", {}).hash, "manifest absent from policy hash");
});
for (const [key, value] of Object.entries({ platform: "OtherPlatform", actions: ["read"], project: "Other/App.plcproj" })) {
  test("A08.fingerprint." + key, () => {
    const changed = roots.map(r => r === components ? { ...r, [key]: value } : r);
    assert.notEqual(manifestPolicy(roots).hash, manifestPolicy(changed).hash, key + " not covered by policy");
  });
}
for (const [name, changed] of Object.entries({
  duplicate: { rootId: core.rootId }, alias: { project: core.project.toLowerCase() },
  overlap: { tree: core.tree + "^Nested" }, traversal: { project: "../Outside.plcproj" },
})) test("A08.invalid." + name, () => {
  assert.equal(manifestPolicy([core, { ...components, ...changed }]).allowed, false);
});

for (const [name, args] of Object.entries({
  missing: {}, unknown: { rootId: "unlisted" }, spoof: { rootId: core.rootId, treePath: components.tree },
})) test("A09.raw." + name, () => {
  assert.equal(policy("plc_library_list_references", args, multi(roots)).allowed, false);
});
for (const [name, payload] of Object.entries({
  traversal: { path: core.tree + "^..^FB_Test" }, sibling: { path: components.tree + "^FB_Test" },
})) test("A09.raw.path." + name, () => {
  const valid = policy("plc_pou_get_decl", { rootId: core.rootId, path: core.tree + "^POUs^FB_Test" }, multi(roots));
  assert.ok(valid.allowed, "valid selected root denied: " + valid.reason);
  assert.equal(policy("plc_pou_get_decl", { rootId: core.rootId, ...payload }, multi(roots)).allowed, false);
});
for (const action of ["project_save", "xae_solution_build", "plc_project_save_as_library", "plc_pou_create"]) {
  test("A09.production-denied." + action, () => {
    const r = policy(action, { rootId: core.rootId }, multi(roots));
    assert.equal(r.allowed, false);
    assert.match(r.reason, /read.only/i);
  });
}
test("A09.ALIAS-623", () => assert.equal(offlineSchemas.plc_pou.inputSchema.safeParse({
  action: "create", name: "Alias", subType: 623, expectedHash: "absent",
}).success, false));
for (const root of roots) test("A10.same-name." + root.rootId, () => {
  const path = root.tree + "^POUs^FB_Test";
  schema("plc_pou", { rootId: root.rootId, action: "get_decl", path });
  const selected = policy("plc_pou_get_decl", { rootId: root.rootId, path }, multi(roots));
  assert.ok(selected.allowed, selected.reason);
  for (const other of roots.filter(r => r !== root)) {
    assert.equal(policy("plc_pou_get_decl", { rootId: other.rootId, path }, multi(roots)).allowed, false);
  }
});
test("A11.create.scope", () => schema("plc_pou", { action: "create", rootId: core.rootId,
  name: "FB_Test", parent: core.tree + "^POUs", expectedHash: "absent", subType: 604 }));
for (const root of roots) {
  const rootId = root.rootId;
  for (const name of ["project_changes", "project_save_preview", "project_save", "project_save_audit"]) {
    test("A12." + name + "." + rootId, () => schema(name, { rootId }));
  }
  test("A15.build." + rootId, () => schema("xae_build", { rootId, action: "build", waitForFinish: true }));
  test("A16.export." + rootId, () => schema("project_export_library", { rootId }));
}
for (const action of ["project_changes", "project_save_preview", "project_save", "project_save_audit"]) {
  test("A13.raw.foreign." + action, () => {
    // A read-only role cannot prove a Dev scope check: request a synthetic writable profile.
    const extra = { ...multi(roots), TE1000_WRITE_SOLUTION_PATH: solution };
    const result = policy(action, { rootId: "unlisted" }, extra);
    assert.equal(result.allowed, false, "unlisted root passed daemon policy");
    assert.match(result.reason, /root|manifest/i);
  });
}
for (const field of ["file", "install", "treePath"]) {
  test("A16.no-client-" + field, () => {
    const parsed = offlineSchemas.project_export_library.inputSchema.safeParse({ [field]: field === "install" || "other" });
    assert.equal(parsed.success, false);
  });
}
for (const [action, payload] of [
  ["plc_pou_set_decl", { path: core.tree + "^POUs^FB_Test", expectedHash: "stale" }],
  ["plc_pou_create", { parent: core.tree + "^POUs", subType: 623, name: "Disabled" }],
  ["plc_pou_set_impl", { path: components.tree + "^POUs^FB_Test^Method" }],
]) {
  test("A09.raw.production." + action, () => {
    const result = policy(action, { ...payload, rootId: core.rootId }, multi(roots));
    assert.equal(result.allowed, false);
    assert.match(result.reason, /read.only/i);
  });
}
for (const action of ["xae_solution_build", "plc_project_save_as_library"]) {
  test((action === "xae_solution_build" ? "A15" : "A16") + ".unlisted." + action, () => {
    const extra = { ...multi(roots), TE1000_WRITE_SOLUTION_PATH: solution };
    const args = action === "xae_solution_build" ? { action: "build" } : {};
    const valid = policy(action, { ...args, rootId: core.rootId }, extra);
    assert.ok(valid.allowed, "selected-root policy unavailable: " + valid.reason);
    const result = policy(action, { ...args, rootId: "unlisted" }, extra);
    assert.equal(result.allowed, false, "unlisted root must fail before dispatch");
    assert.match(result.reason, /root|manifest/i);
  });
}
test("A17.legacy-ping", () => {
  const [response] = dispatch([{ action: "ping", payload: {} }], false, { TE1000_ROOT_MANIFEST: "" });
  assert.equal(response.pong, true);
});
test("A17.single-root-requests", () => {
  schema("plc_library", { action: "list_references" });
  schema("project_save_preview", {});
  schema("xae_build", { action: "build" });
  assert.ok(policy("plc_library_list_references", {}).allowed);
});
test("A17.unsupported-v2-profile", () => {
  const invalid = { TE1000_ROOT_MANIFEST: JSON.stringify({ version: 999, roots }) };
  assert.equal(policy("plc_library_list_references", { rootId: core.rootId }, invalid).allowed, false);
});

function audit(scenario, root = core) {
  const cwd = fs.mkdtempSync(path.join(dir, "markers-"));
  // A disposable local index, with opaque markers only. Never stage in the tool checkout.
  const local = { ...cleanEnv, GIT_TERMINAL_PROMPT: "0", GIT_CONFIG_NOSYSTEM: "1", GIT_CONFIG_GLOBAL: path.join(dir, "empty.gitconfig") };
  // The fixture inherits no Git directory, index, worktree or global hooks from its parent.
  function git(...args) {
    const r = spawnSync("git", ["-c", "core.hooksPath=NUL", ...args],
      { cwd, env: local, windowsHide: true, encoding: "utf8" });
    assert.equal(r.status, 0, r.stderr);
  }
  fs.writeFileSync(path.join(cwd, "offline.marker"), "shared");
  fs.writeFileSync(path.join(cwd, "fixture.sln"), "offline marker");
  for (const name of ["MainPLC", ...names]) {
    fs.mkdirSync(path.join(cwd, name));
    fs.writeFileSync(path.join(cwd, name, "identity.marker"), name);
    // Non-XML file-existence sentinel for the dynamic BuildProject receiver.
    if (scenario === "build") fs.writeFileSync(path.join(cwd, name, name + ".plcproj"), "not a project");
  }
  git("init", "-q");
  git("add", ".");
  git("-c", "user.name=Fixture", "-c", "user.email=fixture@invalid", "commit", "-qm", "synthetic markers");
  const output = run({ kind: "audit", connected: true, scenario,
    payload: scenario === "build" ? { action: "build", rootId: root.rootId, waitForFinish: true }
      : { rootId: root.rootId } }, {
    TEMP: dir, TMP: dir,
    TE1000_MCP_SOLUTION_PATH: path.join(cwd, "fixture.sln"),
    TE1000_PLC_ROOT: "TIPC^MainPLC^MainPLCProject", ...(/^(build|export-)/.test(scenario) ? multi(roots) : {}),
  });
  return output;
}
for (const [scenario, id] of Object.entries({
  early: "A11", target: "A13", shared: "A13", sibling: "A13", timeout: "A14", extra: "A14",
})) test(id + ".audit." + scenario, () => {
  const r = audit(scenario);
  assert.equal(r.durable, true, "journal must precede first file effect");
  assert.deepEqual(r.events, ["timeout", "extra"].includes(scenario) ? ["File.SaveAll"] : []);
  if (scenario === "timeout") assert.equal(r.timeout, "synthetic timeout");
  else assert.match(r.refused, /unexpected|outside|changed/i);
  assert.equal(r.locked, true);
  assert.equal(r.restartBlocked, true);
});
test("A12.audit.report-read-twice", () => {
  const result = audit("normal");
  assert.deepEqual(result.events, ["File.SaveAll"]);
  assert.ok(result.first.saved && result.first.safe);
  assert.deepEqual(result.first, result.second);
});
for (const root of roots) test("A15.receiver." + root.rootId, () => {
  const r = audit("build", root);
  assert.deepEqual(r.events, ["build:" + root.configuration + "|" + root.platform + ":" + root.rootId + ".plcproj"]);
  assert.equal(path.basename(r.build.project), root.rootId + ".plcproj");
});
test("A16.export-before-audit", () => {
  const result = audit("unreviewed");
  assert.match(result.refused, /save and audit/i);
  assert.deepEqual(result.events, []);
});

test("A10.hash.stale", () => {
  const hash = text => crypto.createHash("sha256").update(text).digest("hex");
  const check = text => run({ kind: "hash", payload: { expectedHash: hash(text) } });
  assert.equal(check("current declaration").accepted, true);
  const stale = check("old declaration");
  assert.equal(stale.accepted, false);
  assert.match(stale.reason, /hash mismatch/i);
});
test("A13.dirty-project", () => {
  const r = audit("dirty");
  assert.deepEqual(r.events, [], "SaveAll reached with a dirty project");
  assert.match(r.refused, /dirty|unsaved/i);
});
for (const root of roots) test("A16.receiver." + root.rootId, () => {
  const r = audit("export-normal", root);
  assert.equal(r.export.installed, false);
  assert.equal(r.export.sha256, crypto.createHash("sha256").update("fixture library").digest("hex"));
  assert.deepEqual(r.events, ["File.SaveAll", "lookup:" + root.tree, "export:" + root.rootId + ".library:False"]);
});
test("A16.empty-artifact", () => {
  const r = audit("export-empty");
  assert.match(r.refused, /did not produce|empty/i);
  assert.equal(r.events.filter(x => /^export:.*:False$/.test(x)).length, 1);
});
test("A16.timeout", () => {
  const r = audit("export-timeout");
  assert.equal(r.timeout, "synthetic timeout");
  assert.equal(r.events.filter(x => x.startsWith("export:")).length, 1);
  assert.ok(r.locked && r.restartBlocked);
});
