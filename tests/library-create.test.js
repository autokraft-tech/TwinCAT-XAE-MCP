"use strict";
// Exercise the real compiled policy via the existing no-COM fixture.
const { test, after } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const { spawnSync } = require("node:child_process");
const { offlineSchemas } = require("../offlineSchemas");
const core = { rootId: "NexPlc_Core", tree: "TIPC^NexPlc_Core^CoreProject",
  project: "NexPlc_Core/NexPlc_Core.plcproj", manager: "NexPlcLibraries",
  actions: ["read", "write"], configuration: "Debug", platform: "x64" };
const components = { ...core, rootId: "NexPlc_Components", tree: "TIPC^NexPlc_Components^ComponentsProject",
  project: "NexPlc_Components/NexPlc_Components.plcproj" };
const dir = fs.mkdtempSync(path.join(os.tmpdir(), "library-create-"));
after(() => fs.rmSync(dir, { recursive: true, force: true }));
const assembly = path.join(dir, "Te1000Daemon.exe");
fs.copyFileSync(process.env.TE1000_DAEMON_EXE, assembly);
const fixture = path.join(dir, "OfflineFixture.exe");
const compile = spawnSync(path.join(process.env.WINDIR, "Microsoft.NET/Framework64/v4.0.30319/csc.exe"),
  ["/nologo", "/platform:x64", "/out:" + fixture, "/reference:" + assembly, path.join(__dirname, "Goal002aFixture.cs")],
  { encoding: "utf8", windowsHide: true });
assert.equal(compile.status, 0, compile.stdout + compile.stderr);
const cleanEnv = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^(TE1000_|GIT_|NODE_OPTIONS$)/i.test(k)));
const multi = roots => ({ TE1000_ROOT_MANIFEST: JSON.stringify({ version: 2, roots }) });
function policy(action, payload, extra) {
  const r = spawnSync(fixture, [], { input: JSON.stringify({ kind: "policy", action, payload }),
    cwd: dir, windowsHide: true, encoding: "utf8", timeout: 20000, env: { ...cleanEnv, ...extra, TE1000_PROGID: "Goal002a.Fixture.NoCOM" } });
  assert.equal(r.status, 0, r.error || r.stderr);
  return JSON.parse(r.stdout);
}

test("single-target empty library creation is explicit and cannot accept template overrides", () => {
  const target = { ...core, manager: "NexPlcLibraries", actions: ["read", "create"] };
  const request = { rootId: core.rootId, action: "preview", expectedHash: "absent" };
  offlineSchemas.project_create_library.inputSchema.parse(request);
  const input = offlineSchemas.project_create_library.inputSchema;
  assert.ok(input.safeParse({ ...request, action: "create", previewHash: "a".repeat(64) }).success);
  for (const invalid of [{ action: "create" }, { expectedHash: "existing" }, { template: "other" },
    { save: true }, { rootId: "MainPLC" }, { rootId: "NexPlcLibraries" }])
    assert.equal(input.safeParse({ ...request, ...invalid }).success, false);
  assert.equal(policy("project_create_library", request, multi([target])).allowed, false);
  assert.equal(policy("project_create_library", request, multi([core])).allowed, false);
  assert.equal(policy("project_create_library", request, {}).allowed, false);
});
test("raw create policy pins checkout, single absent target, action and non-overridable inputs", () => {
  const cwd = fs.mkdtempSync(path.join(dir, "policy-"));
  const file = path.join(cwd, "NexPlcLibraries.sln");
  fs.writeFileSync(file, "offline marker");
  function git(...args) {
    const r = spawnSync("git", args, { cwd, env: cleanEnv, encoding: "utf8", windowsHide: true });
    assert.equal(r.status, 0, r.stderr);
    return r.stdout.trim();
  }
  git("init", "-q", "-b", "feature/create");
  git("add", ".");
  git("-c", "user.name=Fixture", "-c", "user.email=fixture@invalid", "-c", "core.hooksPath=NUL",
    "commit", "-qm", "marker");
  const target = { ...core, manager: "NexPlcLibraries", actions: ["read", "create"] };
  const profile = { ...multi([target]), TE1000_MCP_SOLUTION_PATH: file, TE1000_WRITE_SOLUTION_PATH: file,
    TE1000_PROJECT_NAME: target.manager, TE1000_WRITE_ROOTS: "TIPC^" + core.rootId,
    TE1000_GIT_WORKFLOW: "single-checkout", TE1000_GIT_CHECKOUT: cwd, TE1000_SESSION_MODE: "createOnce",
    TE1000_GIT_BRANCH: "feature/create", TE1000_GIT_HEAD: git("rev-parse", "HEAD") };
  const args = { rootId: core.rootId, action: "create", expectedHash: "absent", previewHash: "b".repeat(64) };
  const check = (p, extra = {}) => policy("project_create_library", p, { ...profile, ...extra });
  const writer = { ...target, actions: ["read", "write", "build"] };
  const edit = { ...profile, ...multi([writer]), TE1000_WRITE_ROOTS: writer.tree + "^ProjectInfo;" + writer.tree + "^POUs",
    TE1000_PLC_WRITE_TYPES: "601;603" };
  const meta = { rootId: target.rootId, action: "preview", expectedHash: "d".repeat(64) };
  assert.equal(policy("project_library_info", meta, edit).allowed, true);
  assert.equal(policy("project_library_info", { ...meta, progId: "Goal002a.Fixture.NoCOM" }, edit).allowed, true);
  for (const extra of [{ progId: "foreign" }, { xml: "<Commands/>" }, { action: "save" }, { expectedHash: "absent" }, { rootId: components.rootId }])
    assert.equal(policy("project_library_info", { ...meta, ...extra }, edit).allowed, false);
  assert.equal(policy("project_library_info", meta, profile).allowed, false);
  const folder = { rootId: target.rootId, parent: writer.tree, name: "POUs", expectedHash: "absent", subType: 601 };
  assert.equal(policy("plc_pou_create", folder, edit).allowed, true);
  for (const extra of [{ name: "Other" }, { subType: 603, returnType: "BOOL" }, { name: "GVLs" }])
    assert.equal(policy("plc_pou_create", { ...folder, ...extra }, edit).allowed, false);
  const valid = check(args);
  assert.equal(valid.allowed, true, valid.reason);
  for (const bad of [{ template: "Standard PLC Template" }, { before: "other" }, { expectedHash: "present" },
    { rootId: components.rootId }, { previewHash: "" }, { save: true }, { file: "other" }])
    assert.equal(check({ ...args, ...bad }).allowed, false);
  for (const bad of [{ TE1000_WRITE_ROOTS: target.tree }, { TE1000_WRITE_SOLUTION_PATH: "" },
    multi([target, components]), multi([{ ...target, actions: ["read", "write"] }]),
    multi([{ ...target, actions: ["read", "write", "create"] }])])
    assert.equal(check(args, bad).allowed, false);
  for (const action of ["plc_project_create", "plc_pou_create", "plc_project_save_as_library", "xae_solution_build"])
    assert.equal(policy(action, args, profile).allowed, false);
});
