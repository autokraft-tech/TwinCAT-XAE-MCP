"use strict";
// daemonClient.js — talks to the persistent native Te1000Daemon over a named
// pipe. Replaces the per-call powershell.exe spawn model for the hot path.
//
// Protocol: newline-delimited JSON over \\.\pipe\<name>.
//   request:  {id, action, payload}
//   response: {id, ok, result?|error?, errorKind?, dialog?}
//
// On connect failure the daemon exe is auto-spawned (detached) and the client
// waits for the pipe. Responses are correlated by id. Reconnects on pipe drop.
//
// The Node host (index.js) maps daemon errorKind -> user-facing error messages;
// the daemon is the only backend, so runViaDaemon surfaces any error to the
// caller (there is no fallback path).

const net = require("net");
const path = require("path");
const fs = require("fs");
const { spawn } = require("child_process");

const PIPE_NAME = process.env.TE1000_DAEMON_PIPE || "te1000-mcp";
const PIPE_PATH = "\\\\.\\pipe\\" + PIPE_NAME;
const EXE_PATH = process.env.TE1000_DAEMON_EXE || path.join(__dirname, "daemon", "bin", "Release", "Te1000Daemon.exe");
const CONNECT_TIMEOUT_MS = Number(process.env.TE1000_DAEMON_CONNECT_MS) || 20000;
// Per-request ceiling: once a frame is written, the pending id waits for a
// matching response. Without this, a wedged daemon (or a dropped/malformed reply
// frame that never matches the id) would hang the request forever. The daemon's
// own per-call ceiling is ~180s and long actions carry their own larger
// timeoutMs; keep this Node-side wall comfortably above that so we don't pre-empt
// a daemon call that is legitimately still running. 0 disables (parity escape).
const REQUEST_TIMEOUT_MS = process.env.TE1000_DAEMON_REQUEST_MS === undefined ? 1900000 : Number(process.env.TE1000_DAEMON_REQUEST_MS);

// Watcher/auto-dismiss knobs are honored by the daemon via CLI flags (it runs
// the watcher internally as a thread). Mirror the index.js env switches.
const DIALOG_WATCH = process.env.TE1000_DIALOG_WATCH !== "0";
const AUTO_DISMISS = false;
const GRACE_MS = Number(process.env.TE1000_DIALOG_GRACE_MS) || 4000;

let sock = null;
let connecting = null;
let nextId = 1;
const pending = new Map(); // id -> {resolve, reject}
let rxBuf = "";

function daemonExeExists() {
  try { return fs.existsSync(EXE_PATH); } catch { return false; }
}

function spawnDaemon() {
  const args = ["--pipe", PIPE_NAME];
  if (!DIALOG_WATCH) args.push("--no-watch");
  if (!AUTO_DISMISS) args.push("--no-autodismiss");
  args.push("--grace-ms", String(GRACE_MS));
  // Legacy autostart only. Windows hosts may terminate detached descendants;
  // managed deployments use Task Scheduler and disable client autostart.
  const child = spawn(EXE_PATH, args, { stdio: "ignore", detached: true, windowsHide: true });
  child.on("error", (error) => console.error("Daemon spawn failed:", error.message));
  child.unref();
}

function attachSocket(s) {
  sock = s;
  rxBuf = "";
  s.setNoDelay(true);
  s.setEncoding("utf8"); // Preserve Chinese paths split across pipe frames.
  s.on("data", (chunk) => {
    if (sock !== s) return;
    rxBuf += chunk.toString("utf8");
    let nl;
    while ((nl = rxBuf.indexOf("\n")) >= 0) {
      const line = rxBuf.slice(0, nl);
      rxBuf = rxBuf.slice(nl + 1);
      if (!line) continue;
      let msg;
      try { msg = JSON.parse(line); } catch { continue; }
      const id = String(msg.id);
      const waiter = pending.get(id);
      if (waiter) { pending.delete(id); waiter.resolve(msg); }
    }
  });
  const drop = () => {
    if (sock !== s) return; // A late close from an old connection cannot affect its replacement.
    sock = null;
    // Fail in-flight requests without replay. Snapshot the waiters first
    // (each reject() mutates `pending` via settle()).
    const waiters = Array.from(pending.values());
    pending.clear();
    for (const w of waiters) {
      const e = new Error("Daemon pipe closed");
      e.pipeClosed = true;
      w.reject(e);
    }
  };
  s.on("close", drop);
  s.on("error", drop);
}

function connectOnce() {
  return new Promise((resolve, reject) => {
    const s = net.connect(PIPE_PATH);
    const onConnect = () => { s.removeListener("error", onErr); resolve(s); };
    const onErr = (e) => {
      // Remove BOTH transient listeners so the pending "connect" handler can't
      // leak/fire after we've destroyed the socket (L5).
      s.removeListener("connect", onConnect);
      s.removeListener("error", onErr);
      s.destroy();
      reject(e);
    };
    s.once("error", onErr);
    s.once("connect", onConnect);
  });
}

async function ensureConnected(existingOnly = false) {
  if (existingOnly) {
    if (sock && !sock.destroyed) return sock;
    if (connecting) throw new Error("Connection busy");
    connecting = connectOnce().then(s => { attachSocket(s); return s; });
    try { return await connecting; } finally { connecting = null; }
  }
  if (sock) return sock;
  if (connecting) return connecting;
  connecting = (async () => {
    const deadline = Date.now() + CONNECT_TIMEOUT_MS;
    let spawned = false;
    while (Date.now() < deadline) {
      try {
        const s = await connectOnce();
        attachSocket(s);
        return s;
      } catch {
        if (!spawned) {
          if (process.env.TE1000_DAEMON_AUTOSTART === "0")
            throw new Error("Managed daemon unavailable; use the lifecycle start/diagnose command. No replacement was started and no request was replayed.");
          if (!daemonExeExists()) {
            throw new Error(
              "Te1000Daemon.exe not found at " + EXE_PATH +
              ". Build it (daemon/build.ps1).",
            );
          }
          spawnDaemon();
          spawned = true;
        }
        await new Promise((r) => setTimeout(r, 200));
      }
    }
    throw new Error("Timed out connecting to Te1000Daemon on " + PIPE_PATH);
  })();
  try {
    return await connecting;
  } finally {
    connecting = null;
  }
}

function sendOnce(action, payload, expectedSocket) {
  return new Promise(async (resolve, reject) => {
    let s;
    try { s = expectedSocket ? sock : await ensureConnected(); } catch (e) { return reject(e); }
    if (expectedSocket && (s !== expectedSocket || s.destroyed || s.readableEnded))
      return reject(new Error("Managed connection changed after identity validation. No engineering action sent; inspect and reconnect explicitly."));
    const id = String(nextId++);

    // Per-request timer: if no matching-id response arrives within the ceiling,
    // drop the pending id and reject with a timeout-kind error. This also covers
    // the "malformed reply line silently dropped → request hangs" case (a dropped
    // frame never resolves the id, so it now times out instead).
    let timer = null;
    const settle = (fn, arg) => {
      if (timer) { clearTimeout(timer); timer = null; }
      pending.delete(id);
      fn(arg);
    };
    pending.set(id, {
      resolve: (msg) => settle(resolve, msg),
      reject: (err) => settle(reject, err),
    });
    if (REQUEST_TIMEOUT_MS > 0) {
      timer = setTimeout(() => {
        if (!pending.has(id)) return;
        pending.delete(id);
        const e = new Error(
          `Te1000Daemon request '${action}' timed out after ${REQUEST_TIMEOUT_MS} ms with no response (daemon may be wedged or the reply was dropped).`,
        );
        e.daemonUnavailable = true; // daemon is the only backend; error is surfaced to the caller
        reject(e);
      }, REQUEST_TIMEOUT_MS);
    }

    try {
      s.write(JSON.stringify({ id, action, payload: { ...payload, expectedSolutionPath: process.env.TE1000_MCP_SOLUTION_PATH } }) + "\n");
    } catch (e) {
      if (timer) { clearTimeout(timer); timer = null; }
      pending.delete(id);
      reject(e);
    }
  });
}

// Map daemon errorKind to the same user-facing errors index.js produced.
function toError(action, resp) {
  const kind = resp.errorKind;
  const d = resp.dialog || {};
  const btns = Array.isArray(d.buttons) && d.buttons.length
    ? d.buttons.map((b) => `[${b}]`).join(" ") : "(none detected)";
  if (kind === "dialog_blocked") {
    return new Error(`XAE dialog blocked '${action}': ${d.title || "(untitled)"}; ${d.text || ""}. Buttons: ${btns}. No button was clicked. Resolve manually, inspect the operation outcome, then restart the daemon.`);

  }
  if (kind === "timeout") {
    return new Error(
      `Bridge call '${action}' timed out; no modal dialog was detected — XAE may be busy. ` +
      `(${resp.error || ""})`.trim(),
    );
  }
  // Keep the agent-visible text stable ("Bridge returned failure") for parity
  // with the historical error surface rather than "Daemon returned failure".
  return new Error(resp.error || "Bridge returned failure");
}

// Public: run an action via the daemon. Resolves with the `result` (== the PS
// bridge's `data`), rejects with a mapped Error. The next explicit request can
// reconnect after a dropped pipe; an in-flight request is never replayed.

function parseManifest(raw) {
  const unsupported = () => { throw new Error("UNSUPPORTED"); };
  let profile;
  try { profile = JSON.parse(raw); } catch { unsupported(); }
  if (profile?.version !== 2 || Object.keys(profile).length !== 2 || !Array.isArray(profile.roots) ||
      !profile.roots.length || profile.roots.length > 4) unsupported();
  const roots = new Map();
  for (const r of profile.roots) {
    if (!r || Object.keys(r).length !== 7 ||
        !["rootId", "manager", "tree", "configuration", "platform", "project"].every(k =>
          typeof r[k] === "string" && !/[\r\n|]/.test(r[k])) ||
        !/^(NexPlc_(Core|Components|Process|Simulation)|MainPLC)$/.test(r.rootId) ||
        roots.has(r.rootId) || r.manager !== profile.roots[0].manager || !/^[A-Za-z_]\w*$/.test(r.manager) ||
        r.project !== r.rootId + "/" + r.rootId + ".plcproj" ||
        !r.tree.startsWith("TIPC^" + r.rootId + "^") || !/^TIPC\^\w+\^[\p{L}\p{N}_-]+$/u.test(r.tree) ||
        ![r.configuration, r.platform].every(v => /^[A-Za-z0-9_(). -]+$/.test(v)) ||
        !Array.isArray(r.actions) || !r.actions.includes("read") ||
        !r.actions.every(a => ["read", "write", "export", "build", "create", "generated"].includes(a)) ||
        new Set(r.actions).size !== r.actions.length ||
        (r.rootId === "MainPLC" && (r.actions.length !== 1 || profile.roots.length !== 1))) unsupported();
    if (r.actions.includes("generated") && !r.actions.includes("create")) unsupported();
    if (r.actions.includes("create") && (profile.roots.length !== 1 ||
        r.manager !== "NexPlcLibraries" || r.actions.length !== (r.actions.includes("generated") ? 3 : 2))) unsupported();
    roots.set(r.rootId, r);
  }
  return roots;
}

const manifest = process.env.TE1000_ROOT_MANIFEST && parseManifest(process.env.TE1000_ROOT_MANIFEST);

function policyHash() {
  const keys = ["TE1000_MCP_SOLUTION_PATH", "TE1000_WRITE_SOLUTION_PATH", "TE1000_WRITE_ROOTS", "TE1000_PLC_WRITE_TYPES", "TE1000_SESSION_MODE", "TE1000_PROGID", "TE1000_XAE_VERSION", "TE1000_PROJECT_NAME", "TE1000_PLC_ROOT"];
  if (process.env.TE1000_GIT_WORKFLOW) keys.push("TE1000_GIT_WORKFLOW", "TE1000_GIT_CHECKOUT", "TE1000_GIT_BRANCH", "TE1000_GIT_HEAD");
  if (process.env.TE1000_RESUME_AUDIT) keys.push("TE1000_RESUME_AUDIT");
  let input = keys.map(key => key + "=" + (process.env[key] || "") + "\n").join("");
  if (manifest) {
    const rows = [...manifest.values()].map(r => [r.rootId, r.manager, r.tree, r.project, r.configuration,
      r.platform, [...r.actions].sort().join(",")].join("|")).sort();
    input += "TE1000_ROOT_MANIFEST=2\n" + rows.join("\n") + "\n";
  }
  return require("node:crypto").createHash("sha256").update(input).digest("hex");
}

async function runViaDaemon(action, payload = {}) {
  const probe = action === "xae_probe" || action === "xae_inspect";
  const multi = !!manifest;
  if (multi && !["daemon_identity", "xae_probe", "xae_status", "xae_open_solution", "xae_get_error_list"].includes(action)) {
    const root = manifest.get(payload.rootId);
    const creating = root?.actions.includes("create") && action.startsWith("project_");
    const right = creating || action === "project_create_library" ? "create" :
      action === "xae_solution_build" ? "build" : action === "plc_project_save_as_library" ? "export" :
      /^(project_|plc_pou_(create|set_))/.test(action) ? "write" : "read";
    if (!root?.actions.includes(right) || [payload.path, payload.parent].some(p => p !== undefined &&
        (typeof p !== "string" || (p !== root.tree && !p.startsWith(root.tree + "^")) || /[\\/]|[.][.]|\^\^/.test(p))) ||
        (payload.plcPath !== undefined && payload.plcPath !== "TIPC^" + root.rootId)) {
      if (probe) return { status: "MISMATCH" };
      throw new Error("Unauthorized root or path.");
    }
  }
  let validatedSocket;
  if ((multi || probe || process.env.TE1000_DAEMON_AUTOSTART === "0") && action !== "daemon_identity") {
    try {
      validatedSocket = await ensureConnected(multi || probe);
      const identity = await sendOnce("daemon_identity", {}, validatedSocket);
      const info = identity.result || {};
      if ((multi || probe) && info.protocol !== 2) {
        if (probe) return { status: "UNSUPPORTED" };
        throw new Error("UNSUPPORTED");
      }
      if (!identity.ok || info.policyHash !== policyHash() || info.pipe !== PIPE_NAME ||
          String(info.sessionId) !== process.env.TE1000_OWNER_SESSION_ID || info.userSid !== process.env.TE1000_OWNER_SID ||
          path.resolve(info.executable || "").toLowerCase() !== path.resolve(EXE_PATH).toLowerCase()) {
        if (probe) return { status: "MISMATCH" };
        throw new Error("Managed daemon identity/startup policy mismatch. No engineering action sent.");
      }
      if (multi || probe) {
        if (!Number.isInteger(info.daemonPid) || info.daemonPid <= 0 || !info.daemonStartTicks ||
            !info.solution || !process.env.TE1000_MCP_SOLUTION_PATH ||
            path.resolve(info.solution).toLowerCase() !== path.resolve(process.env.TE1000_MCP_SOLUTION_PATH).toLowerCase()) {
          if (probe) return { status: "STALE_SESSION" };
          throw new Error("Missing or stale daemon generation or solution identity.");
        }
      }
      if (probe) {
        const answer = await sendOnce(action, payload, validatedSocket);
        return answer.ok ? answer.result : { status: "STALE_SESSION" };
      }
    } catch (error) {
      if (!probe) throw error;
      if (error.daemonUnavailable) return { status: "BUSY" };
      return { status: validatedSocket ? "STALE_SESSION" : "NO_DAEMON" };
    }
  }
  // A dropped response does not prove the COM action was not executed. Never
  // replay a request; the next explicit call can reconnect to the same daemon.
  const resp = await sendOnce(action, payload, validatedSocket);
  if (resp.ok) return resp.result;
  throw toError(action, resp);
}

module.exports = { runViaDaemon, PIPE_NAME, EXE_PATH };
