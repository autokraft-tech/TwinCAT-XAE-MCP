"use strict";
// Preload in the isolated MCP child only. Count denied effects even when the product catches an error.
const fs = require("node:fs");
const cp = require("node:child_process");
const net = require("node:net");
const trace = process.env.GOAL002A_TRACE;
function mark(event) { fs.appendFileSync(trace, event + "\n"); }
mark("loaded");
for (const name of ["spawn", "spawnSync", "exec", "execFile", "execSync", "execFileSync", "fork"]) {
  cp[name] = () => { mark("spawn"); throw Error("No subprocesses in the offline MCP client"); };
}
const connect = net.Socket.prototype.connect;
net.Socket.prototype.connect = function (...args) {
  const options = Array.isArray(args[0]) ? args[0][0] : args[0];
  const target = typeof options === "string" ? options : options?.path;
  if (target !== "\\\\.\\pipe\\" + process.env.TE1000_DAEMON_PIPE) {
    mark("foreign");
    throw Error("Only the synthetic named pipe is permitted");
  }
  mark("connect");
  return connect.apply(this, args);
};
