"use strict";
// G1: real dispatcher, shipping MCP front and a private pipe. Never launch the daemon.
const { test, after } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const net = require("node:net");
const crypto = require("node:crypto");
const { spawnSync } = require("node:child_process");
const { McpClient } = require("./mcp-client");

const rootId = "NexPlc_Core";
const tree = "TIPC^" + rootId + "^Fixture";
const manifest = { version: 2, roots: [{ rootId, tree, manager: "FixtureSM",
  project: rootId + "/" + rootId + ".plcproj", configuration: "Offline", platform: "Offline", actions: ["read"] }] };
const dir = fs.mkdtempSync(path.join(os.tmpdir(), "goal002a-b2-"));
after(() => fs.rmSync(dir, { recursive: true, force: true }));
const marker = path.join(dir, "offline.marker");
fs.writeFileSync(marker, "Synthetic cached identity only");
const exe = process.env.TE1000_DAEMON_EXE;
assert.ok(exe && path.isAbsolute(exe), "set TE1000_DAEMON_EXE to an independent build");
const assembly = path.join(dir, "Te1000Daemon.exe");
fs.copyFileSync(exe, assembly);
const fixture = path.join(dir, "B2.exe");
const env = {
  ...Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^(TE1000_|GIT_|NODE_OPTIONS$)/i.test(k))),
  TE1000_ROOT_MANIFEST: JSON.stringify(manifest), TE1000_PROGID: "Fixture.NoCOM",
  TE1000_SESSION_MODE: "active", TE1000_MCP_SOLUTION_PATH: marker,
  TE1000_OWNER_SESSION_ID: "1", TE1000_OWNER_SID: "fixture-private-sid",
  TE1000_DAEMON_AUTOSTART: "0", TE1000_DAEMON_EXE: path.join(dir, "missing.exe"),
  TE1000_DAEMON_CONNECT_MS: "200", TE1000_DAEMON_REQUEST_MS: "1200",
};
const options = { cwd: dir, env, windowsHide: true, encoding: "utf8", timeout: 15000 };
const compiler = path.join(process.env.WINDIR, "Microsoft.NET/Framework64/v4.0.30319/csc.exe");
const compile = spawnSync(compiler, ["/nologo", "/platform:x64", "/out:" + fixture,
  "/reference:" + assembly, path.join(__dirname, "Goal002aB2Fixture.cs")], options);
assert.equal(compile.status, 0, String(compile.error || compile.stdout + compile.stderr));

const secret = /fixture-private-sid|private-host|TE1000_|policyHash|userSid|stackTrace/i;
function run(scenario, section = "references") {
  const start = Date.now();
  const child = spawnSync(fixture, [scenario, section], options);
  assert.equal(child.status, 0, String(child.error || child.stderr));
  const { probe, reply, calls, opens } = JSON.parse(child.stdout);
  assert.equal(probe, scenario === "cold" ? "NO_SESSION" : "READY");
  assert.equal(opens, 0);
  assert.doesNotMatch(JSON.stringify(reply), secret);
  assert.doesNotMatch(calls.join(" "), /GetObject|ExecuteCommand|set_|Repositories|ScanLibraries|Produce|Export|Compile|Save|Consume/);
  return { reply, calls, start, end: Date.now() };
}
function read(scenario, section = "references") {
  const sample = run(scenario, section);
  assert.equal(sample.reply.ok, true);
  const r = sample.reply.result;
  assert.equal(r.status, "PARTIAL");
  assert.equal(r.rootId, rootId);
  const stamp = Date.parse(r.observedAt);
  assert.ok(stamp >= sample.start - 100 && stamp <= sample.end + 100);
  for (const item of [r.evidenceB2?.fields, ...(r.evidenceB2?.rows || [])]) {
    for (const observation of Object.values(item || {})) {
      if (observation?.observedAt) {
        const t = Date.parse(observation.observedAt);
        assert.ok(t >= sample.start - 100 && t <= sample.end + 100);
      }
    }
  }
  return { ...sample, r, section };
}
function extension({ r, section }) {
  const b = r.evidenceB2;
  assert.ok(b, "B2: missing evidenceB2 in " + section);
  assert.equal(b.schemaVersion, 1);
  assert.equal(b.section, section);
  assert.ok(b.fields && typeof b.fields === "object" && !Array.isArray(b.fields));
  return b;
}
function field(fields, name, reason = null) {
  const f = fields[name];
  assert.ok(f && Object.hasOwn(f, "value"), "missing observation " + name);
  assert.ok(typeof f.source === "string" && f.source.length);
  assert.ok(Number.isFinite(Date.parse(f.observedAt)) && f.observedAt.endsWith("Z"));
  assert.equal(f.reason, reason);
  if (reason) assert.equal(f.value, null);
  else { assert.notEqual(f.value, null); assert.notEqual(f.source, "unavailable"); }
  if (reason === "NO_SOURCE") assert.equal(f.source, "unavailable");
  return f.value;
}
function row(sample, index = 0) {
  const rows = extension(sample).rows;
  assert.ok(Array.isArray(rows));
  assert.equal(rows.length, sample.r.references.length);
  assert.equal(rows[index].index, index);
  return rows[index];
}

// Exercise protocol framing, not a mock of the frontend. The preloader records
// every pipe attempt and forbids subprocesses, even if an implementation regresses.
async function transport(kind) {
  const pipe = "b2-" + crypto.randomUUID();
  const trace = path.join(dir, pipe + ".trace");
  const keys = ["MCP_SOLUTION_PATH", "WRITE_SOLUTION_PATH", "WRITE_ROOTS", "PLC_WRITE_TYPES",
    "SESSION_MODE", "PROGID", "XAE_VERSION", "PROJECT_NAME", "PLC_ROOT"].map(k => "TE1000_" + k);
  const policy = keys.map(k => k + "=" + (env[k] || "") + "\n").join("") +
    "TE1000_ROOT_MANIFEST=2\n" + [rootId, "FixtureSM", tree, manifest.roots[0].project, "Offline", "Offline", "read"].join("|") + "\n";
  const identity = { protocol: 2, pipe, userSid: env.TE1000_OWNER_SID, sessionId: 1,
    executable: env.TE1000_DAEMON_EXE, daemonPid: process.pid, daemonStartTicks: "123",
    solution: marker, policyHash: crypto.createHash("sha256").update(policy).digest("hex") };
  if (kind === "mismatch") identity.policyHash = "wrong";
  const data = { status: "PARTIAL", rootId, complete: false, references: [], transitiveEdges: null };
  if (kind === "unknown") data.evidenceB2 = { schemaVersion: 99, future: "opaque" };
  const frames = [], sockets = new Set();
  const server = net.createServer(socket => {
    sockets.add(socket);
    socket.on("error", () => {});
    let input = "";
    socket.setEncoding("utf8").on("data", part => {
      input += part;
      while (input.includes("\n")) {
        const i = input.indexOf("\n"), q = JSON.parse(input.slice(0, i));
        input = input.slice(i + 1);
        frames.push(q.action);
        if (q.action === "xae_inspect" && kind === "disconnect") return socket.destroy();
        socket.write(JSON.stringify({ id: q.id, ok: true,
          result: q.action === "daemon_identity" ? identity : data }) + "\n");
      }
    });
  });
  if (kind !== "absent") await new Promise((resolve, reject) =>
    server.once("error", reject).listen("\\\\.\\pipe\\" + pipe, resolve));
  const client = new McpClient({
    ...Object.fromEntries(Object.keys(process.env).filter(k => /^TE1000_/i.test(k)).map(k => [k, ""])),
    ...env, TE1000_DAEMON_PIPE: pipe, GOAL002A_TRACE: trace,
    NODE_OPTIONS: '--require="' + path.join(__dirname, "goal-002a-guard.js").replaceAll("\\", "/") + '"',
  });
  try {
    await client.initialize();
    const response = await client.request("tools/call", { name: "xae_inspect",
      arguments: { rootId, section: "dependencies", sessionRef: "synthetic" } }, 5000);
    assert.doesNotMatch(JSON.stringify(response), secret);
    const actual = JSON.parse(response.result.content[0].text);
    const status = { absent: "NO_DAEMON", mismatch: "MISMATCH", disconnect: "STALE_SESSION" }[kind];
    if (status) assert.deepEqual(actual, { status });
    else assert.deepEqual(actual, data); // No synthesis from a missing or unrecognized block.
    assert.deepEqual(frames, kind === "absent" ? [] : kind === "mismatch" ?
      ["daemon_identity"] : ["daemon_identity", "xae_inspect"]);
    assert.deepEqual(fs.readFileSync(trace, "utf8").trim().split("\n"), ["loaded", "connect"]);
  } finally {
    client.close();
    for (const socket of sockets) socket.destroy();
    server.close();
  }
}

for (const [id, kind] of [["01","legacy-v2"], ["01","unknown"], ["02","absent"],
  ["02","mismatch"], ["03","disconnect"]]) test("B2-" + id + "." + kind, () => transport(kind));

test("B2-01.legacy-row", () => {
  const { r } = read("normal");
  assert.equal(r.references.length, 1);
  const ref = r.references[0];
  assert.deepEqual([ref.name, ref.kind, ref.source, ref.version, ref.company, ref.direct],
    ["#Alias", "placeholder", "effective", "2.0", "VendorE", true]);
});
for (const section of ["environment","projects","references","dependencies"])
  test("B2-01.extension." + section, () => extension(read("normal", section)));

for (const scenario of ["cold","path","spoof","pid","solution","manager","head","branch","busy","during",
  "during-pid","during-manager","during-head","during-branch"]) {
  const group = ["cold","path","spoof"].includes(scenario) ? "02" : "03";
  test("B2-" + group + "." + scenario, () => {
    const { reply, calls } = run(scenario);
    if (scenario === "path") assert.equal(reply.ok, false);
    else assert.equal(reply.result.status, scenario === "busy" ? "BUSY" : "STALE_SESSION");
    assert.doesNotMatch(JSON.stringify(reply), /FixtureSM|Shared|evidenceB2|offline.marker|sessionRef/);
    if (!scenario.startsWith("during")) assert.ok(!calls.some(x => x.startsWith("lookup:")));
    else assert.ok(calls.includes("manager.References"));
  });
}

for (const scenario of ["normal","record"]) test("B2-04.no-substitution." + scenario, () => {
  const { r } = read(scenario, "environment");
  assert.equal(r.host.value, "17.4");
  assert.equal(r.targetPlatform.value, "OfflinePlatform");
  for (const key of ["xaeBuild","projectCompiler","buildCompiler","runtimeTarget"]) {
    assert.equal(r[key].value, null);
    assert.ok(r[key].reason);
  }
});
test("B2-04.fixed-version", () => {
  const fields = extension(read("normal", "environment")).fields;
  assert.equal(field(fields, "versionFixed"), true);
  assert.match(fields.versionFixed.source, /TcVersionFixed/i);
  assert.match(fields.pinnedVersion.source, /PinnedTcVersion/i);
  assert.equal(field(fields, "pinnedVersion"), "3.1.4026.12");
});
for (const [scenario, reason] of Object.entries({free:"NOT_APPLICABLE", blank:"EMPTY",
  conflict:"CONFLICT", unsupported:"UNSUPPORTED_INTERFACE", fault:"READ_FAILED"})) {
  test("B2-05." + scenario, () => {
    const fields = extension(read(scenario, "environment")).fields;
    assert.equal(field(fields, "versionFixed"), !["free","conflict"].includes(scenario));
    field(fields, "pinnedVersion", reason);
  });
}
test("B2-06.path-and-guid", () => {
  const sample = read("normal", "projects");
  assert.equal(sample.r.projects[0].value, tree);
  field(extension(sample).fields, "projectGuid", "NO_SOURCE");
  assert.ok(sample.calls.includes("root.NestedProject"));
});
for (const scenario of ["wrong","sibling","missing"]) test("B2-06." + scenario, () => {
  const {reply} = run(scenario, "projects");
  assert.equal(reply.result.projects, undefined, "B2: unverified project disclosed");
  if (scenario !== "missing") assert.equal(reply.result.status, "STALE_SESSION");
  assert.doesNotMatch(JSON.stringify(reply), /TIPC\^|FixtureSM|sessionRef/);
});

for (const section of ["references","dependencies"]) test("B2-07." + section, () => {
  const sample = read("normal", section);
  assert.equal(sample.r.references[0].source, "effective");
  const item = row(sample);
  assert.equal(field(item, "placeholderName"), "Alias");
  for (const [key, version, vendor] of [["defaultResolution","1.0","VendorD"],
    ["effectiveResolution","2.0","VendorE"],["currentLibrary","3.0","VendorC"]]) {
    const lib = field(item, key);
    assert.match(item[key].source, new RegExp(key, "i"));
    assert.equal(lib.libraryName, "Shared");
    assert.equal(lib.displayName, "Shared, Label, " + version);
    assert.equal(lib.distributor, vendor);
    assert.equal(lib.version, version);
  }
  field(item, "explicitLibrary", "NOT_APPLICABLE");
});
for (const scenario of ["current","default","none","old"]) test("B2-08." + scenario, () => {
  const sample = read(scenario);
  const legacy = sample.r.references[0];
  assert.equal(legacy.version, scenario === "current" ? "3.0" : scenario === "old" ? "2.0" : null);
  if (scenario === "current") assert.equal(legacy.source, "current");
  const item = row(sample);
  if (scenario === "old") {
    assert.equal(field(item, "effectiveResolution").version, "2.0");
    field(item, "defaultResolution", "UNSUPPORTED_INTERFACE");
  } else {
    field(item, "effectiveResolution", "EMPTY");
    if (scenario === "current") assert.equal(field(item, "currentLibrary").version, "3.0");
    else field(item, "currentLibrary", "EMPTY");
    if (scenario === "default") assert.equal(field(item, "defaultResolution").version, "1.0");
    if (scenario === "none") field(item, "defaultResolution", "EMPTY");
  }
  field(item, "requestedVersion", "NO_SOURCE");
});
test("B2-09.duplicates", () => {
  const {r} = read("explicit");
  assert.deepEqual(r.references.map(x => [x.name,x.company,x.version,x.nameConflict,x.unresolved]),
    [["Shared","A","1.0",false,false],["Shared","B","*",true,true],["Shared","A","1.0",true,false]]);
});
test("B2-09.explicit", () => {
  const sample = read("explicit");
  const libs = [0,1,2].map(i => field(row(sample, i), "explicitLibrary"));
  assert.deepEqual(libs.map(x => x.distributor), ["A","B","A"]);
  assert.equal(libs[1].version, "*");
  assert.equal(libs[1].floating, true);
  field(row(sample), "placeholderName", "NOT_APPLICABLE");
});
test("B2-10.provenance", () => {
  const sample = read("normal");
  assert.equal(sample.r.references[0].displayName, "Shared, Label, 2.0");
  const item = row(sample);
  for (const key of ["namespace","repository","requestedVersion"]) field(item, key, "NO_SOURCE");
});
for (const scenario of ["empty","unreadable","normal","signature"]) test("B2-11." + scenario, () => {
  const sample = read(scenario, "dependencies");
  assert.equal(sample.r.complete, false);
  if (["unreadable","signature"].includes(scenario))
    assert.equal(sample.r.references, null, "B2: unavailable collection must be explicit null");
  else assert.equal(sample.r.references.length, scenario === "empty" ? 0 : 1);
  assert.equal(sample.r.transitiveEdges, null);
  assert.equal(sample.r.cyclesVerified, false);
});
for (const scenario of ["empty","unreadable","signature"]) test("B2-11.rows." + scenario, () => {
  const sample = read(scenario, "dependencies");
  assert.ok(sample.calls.includes("manager.References"));
  assert.deepEqual(extension(sample).rows, scenario === "empty" ? [] : null);
});
test("B2-12.hidden-cycle", () => {
  const { r, calls } = read("hidden", "dependencies");
  assert.equal(r.references.length, 1);
  assert.equal(r.complete, false);
  assert.equal(r.cyclesVerified, false);
  assert.equal(r.transitiveEdges, null);
  assert.ok(!calls.some(key => key.includes("Dependencies") || key.startsWith("second.")));
});
test("B2-12.direct-only", () => {
  const { r, calls } = read("edges", "dependencies");
  assert.deepEqual(r.references.map(x => x.edgeByName), ["cycle","outOfScope"]);
  assert.equal(r.complete, false);
  assert.equal(r.cyclesVerified, false);
  assert.equal(r.transitiveEdges, null);
  assert.equal(calls.filter(x => x === "manager.References").length, 1);
});
test("B2-13.failure-isolation", () => {
  const sample = read("throw");
  assert.equal(sample.r.references[0].version, "2.0");
  const item = row(sample);
  field(item, "defaultResolution", "READ_FAILED");
  assert.equal(field(item, "effectiveResolution").version, "2.0");
});
test("B2-13.single-read", () => {
  const sample = read("normal");
  const item = row(sample);
  assert.equal(field(item, "effectiveResolution").version, sample.r.references[0].version);
  for (const key of ["manager.References", "ph.DefaultResolution", "ph.CurrentLibrary",
    "ph.EffectiveResolution", "effective.Version"])
    assert.equal(sample.calls.filter(x => x === key).length, 1, key);
});
