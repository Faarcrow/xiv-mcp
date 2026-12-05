#!/usr/bin/env node
// XIV MCP bridge: speaks MCP over stdio (one JSON-RPC message per line) and forwards every message to the XIV MCP server running
// inside Final Fantasy XIV (Streamable HTTP on localhost). No dependencies: it runs on the Node.js that ships with Claude Desktop.
//
// Both protocol eras pass through, chosen per message as the server chooses:
// - 2025-11-25 and older: initialize opens a session. The bridge replays it when the server comes back (game or plugin restart)
//   and relays the server's notification stream.
// - 2026-07-28: every request carries its version and capabilities in params._meta. The bridge adds the headers HTTP needs, passes
//   answers on as they arrive, aborts a request the app cancels, and keeps the app's subscriptions/listen streams open across game
//   and plugin restarts.
// While the game isn't running, the bridge still answers, with no tools, so the app keeps the connection; when the server appears,
// it tells the app the tool list changed, so the tools show up without restarting the app.
//
// Where the server is: --url <address> or XIVMCP_URL. The access token: XIVMCP_TOKEN, or --settings <path to XivMcp.json>, the
// plugin's settings file, read again whenever it changes (an app in WSL starts the bridge this way, so its entry holds no token and
// keeps working after a new token is generated).
//
// Started by an app in WSL, the bridge sees its folder as \\wsl.localhost\<distro>\...: it tells the server the distro and folder
// (X-XivMcp-Host, X-XivMcp-Folder), which the Connect tab shows next to the app. Nothing else uses them.
"use strict";
const fs = require("fs");
const http = require("http");
const readline = require("readline");

const arg = (name) => { const i = process.argv.indexOf(name); return i > 0 ? process.argv[i + 1] : undefined; };
const URL_ = new URL(arg("--url") || process.env.XIVMCP_URL || "http://localhost:37521/mcp");
const SETTINGS = arg("--settings");
const PLACE = (() => {
  const m = /^\\\\wsl(?:\.localhost|\$)\\([^\\]+)(\\.*)?$/i.exec(process.cwd());
  if (!m) return {};
  return { "X-XivMcp-Host": encodeURIComponent(`wsl:${m[1]}`), "X-XivMcp-Folder": encodeURIComponent((m[2] || "\\").replace(/\\/g, "/")) };
})();
let settingsRead = { mtimeMs: -1, token: "" };
/** The token to send: XIVMCP_TOKEN, else the plugin's settings file's (none when the plugin doesn't ask for one). */
function token() {
  if (process.env.XIVMCP_TOKEN || !SETTINGS) return process.env.XIVMCP_TOKEN || "";
  try {
    const { mtimeMs } = fs.statSync(SETTINGS);
    if (mtimeMs !== settingsRead.mtimeMs) {
      const config = JSON.parse(fs.readFileSync(SETTINGS, "utf8").replace(/^\uFEFF/, ""));
      settingsRead = { mtimeMs, token: config.RequireToken === false ? "" : String(config.Token || "") };
    }
  } catch (e) { log(`could not read ${SETTINGS}: ${e.message}`); }
  return settingsRead.token;
}
const OFFLINE = "Final Fantasy XIV isn't running, or the XIV MCP server is switched off. Start the game with Dalamud and try again.";
const REFUSED = "XIV MCP refused the access token. It was probably regenerated: install the connector again from /xivmcp → Connect.";
const RETRY_MS = 5000;

const MODERN = "2026-07-28";
const META_VERSION = "io.modelcontextprotocol/protocolVersion";
const META_SUBSCRIPTION = "io.modelcontextprotocol/subscriptionId";
const META_SERVER = "io.modelcontextprotocol/serverInfo";
// What this plugin version's server offers on 2026-07-28; said the same way while the game is away, so the app keeps using it.
const EXTENSIONS = { "io.modelcontextprotocol/tasks": {}, "io.modelcontextprotocol/skills": {} };

let reason = OFFLINE;      // what to tell the app while the server can't be used

const log = (...a) => process.stderr.write(`[xivmcp-bridge] ${a.join(" ")}\n`);
const send = (msg) => process.stdout.write(JSON.stringify(msg) + "\n");
const reply = (id, result) => send({ jsonrpc: "2.0", id, result });
const fail = (id, message, code = -32000) => send({ jsonrpc: "2.0", id, error: { code, message } });

// ------------------------------------------------------------------ HTTP

/** Reads Server-Sent Events as they come: calls onMessage with each JSON-RPC message in a data frame. */
function sseReader(onMessage) {
  let buffer = "";
  return (chunk) => {
    buffer += chunk;
    let end;
    while ((end = buffer.search(/\r?\n\r?\n/)) >= 0) {
      const frame = buffer.slice(0, end);
      buffer = buffer.slice(end).replace(/^\r?\n\r?\n/, "");
      const data = frame.split(/\r?\n/).filter((l) => l.startsWith("data:")).map((l) => l.slice(5).replace(/^ /, "")).join("\n");
      if (data) try { onMessage(JSON.parse(data)); } catch { /* not JSON: ignore */ }
    }
  };
}

/**
 * POSTs one message and passes each JSON-RPC message of the answer to onMessage as it arrives (an event stream message by message,
 * JSON at the end). Returns the request (to abort it) and a promise of { status, headers } once the answer has ended; the promise
 * rejects when the server can't be reached.
 */
function exchange(msg, extraHeaders, onMessage) {
  const body = JSON.stringify(msg);
  const headers = { "Content-Type": "application/json", Accept: "application/json, text/event-stream", ...PLACE, ...extraHeaders, "Content-Length": Buffer.byteLength(body) };
  const t = token();
  if (t) headers.Authorization = `Bearer ${t}`;
  let req;
  const done = new Promise((resolve, reject) => {
    req = http.request(URL_, { method: "POST", headers }, (res) => {
      const type = res.headers["content-type"] || "";
      const finish = () => resolve({ status: res.statusCode, headers: res.headers });
      res.setEncoding("utf8");
      if (type.includes("text/event-stream")) {
        res.on("data", sseReader(onMessage));
      } else {
        let text = "";
        res.on("data", (c) => (text += c));
        res.on("end", () => {
          // Plain-text answers (a refused token, an unknown session) are judged by their status.
          if (text.trim() && type.includes("json")) {
            try { const json = JSON.parse(text); for (const m of Array.isArray(json) ? json : [json]) onMessage(m); }
            catch (e) { log("unreadable reply:", e.message); }
          }
        });
      }
      res.on("end", finish);
      res.on("close", finish); // an aborted or broken stream ends here too
    });
    req.on("error", reject);
    req.end(body);
  });
  return { req, done };
}

// ------------------------------------------------------------------ 2025-11-25 and older: initialize and a session

let session = null;        // Mcp-Session-Id from the server
let online = false;
let initParams = null;     // the app's initialize request, replayed when the server (re)appears
let reconnecting = null;
let stream = null;         // the server -> app notification stream
let internalId = 0;

function sessionHeaders(extra = {}) {
  return session ? { ...extra, "Mcp-Session-Id": session } : extra;
}

/** POSTs one legacy message; resolves { status, messages }. */
async function post(msg) {
  const messages = [];
  const { done } = exchange(msg, sessionHeaders(), (m) => messages.push(m));
  const { status, headers } = await done;
  if (headers["mcp-session-id"]) session = headers["mcp-session-id"];
  return { status, messages };
}

/** Answers while the server can't be reached: an empty but working server, so the app keeps the connection. */
function answerOffline(msg) {
  if (msg.id === undefined) return; // notifications: nothing to say
  switch (msg.method) {
    case "initialize":
      return reply(msg.id, {
        protocolVersion: msg.params?.protocolVersion || "2025-06-18",
        capabilities: { tools: { listChanged: true }, resources: { subscribe: true, listChanged: false } },
        serverInfo: { name: "xiv-mcp", title: "Final Fantasy XIV (waiting for the game)", version: "bridge" },
        instructions: reason,
      });
    case "ping": return reply(msg.id, {});
    case "tools/list": return reply(msg.id, { tools: [] });
    case "resources/list": return reply(msg.id, { resources: [] });
    case "resources/templates/list": return reply(msg.id, { resourceTemplates: [] });
    case "prompts/list": return reply(msg.id, { prompts: [] });
    case "tools/call": return reply(msg.id, { content: [{ type: "text", text: reason }], isError: true });
    default: return fail(msg.id, reason);
  }
}

/** Connects (or reconnects) to the server with the app's initialize parameters. Returns the server's initialize reply or null. */
async function handshake() {
  session = null;
  const res = await post({ jsonrpc: "2.0", id: `bridge-${++internalId}`, method: "initialize", params: initParams });
  if (res.status === 401) throw new Error("unauthorized");
  const init = res.messages.find((m) => m.result || m.error);
  if (!init?.result) return null;
  await post({ jsonrpc: "2.0", method: "notifications/initialized" });
  return init;
}

function goOnline() {
  if (online) return;
  online = true;
  log("connected to", URL_.href);
  openStream();
}

function goOffline(why) {
  if (!online && reconnecting) return;
  if (online) log("lost the server:", why);
  online = false;
  session = null;
  if (stream) { stream.destroy(); stream = null; }
  if (!reconnecting && initParams) reconnecting = setTimeout(retry, RETRY_MS);
}

async function retry() {
  reconnecting = null;
  try {
    if (await handshake()) {
      goOnline();
      send({ jsonrpc: "2.0", method: "notifications/tools/list_changed" }); // the game's tools are here now
      return;
    }
  } catch { /* still away */ }
  reconnecting = setTimeout(retry, RETRY_MS);
}

/** Listens for server notifications (tool list changes, resource updates) and passes them on. */
function openStream() {
  if (stream || !session) return;
  const headers = sessionHeaders({ Accept: "text/event-stream", ...PLACE });
  const t = token();
  if (t) headers.Authorization = `Bearer ${t}`;
  const req = http.request(URL_, { method: "GET", headers }, (res) => {
    if (res.statusCode !== 200) { res.resume(); stream = null; return; }
    res.setEncoding("utf8");
    res.on("data", sseReader(send));
    res.on("end", () => { stream = null; if (online) setTimeout(openStream, 3000); });
  });
  req.on("error", () => { stream = null; });
  req.end();
  stream = req;
}

async function handleLegacy(msg) {
  if (msg.method === "initialize") initParams = msg.params;
  if (!online && msg.method !== "initialize") return answerOffline(msg);
  try {
    let res = await post(msg);
    if (res.status === 404 && session && msg.method !== "initialize") {
      // The server restarted (game or plugin reload) and forgot the session: connect again and resend.
      if (await handshake()) res = await post(msg);
    }
    if (res.status === 401) {
      reason = REFUSED;
      if (msg.id !== undefined) fail(msg.id, REFUSED);
      return;
    }
    for (const m of res.messages) send(m);
    if (msg.method === "initialize" && res.messages.some((m) => m.result)) { reason = OFFLINE; goOnline(); }
    else if (msg.id !== undefined && res.messages.length === 0 && res.status >= 400) fail(msg.id, `XIV MCP answered with HTTP ${res.status}.`);
  } catch (e) {
    goOffline(e.code || e.message);
    answerOffline(msg);
  }
}

// ------------------------------------------------------------------ 2026-07-28: every request on its own

const inflight = new Map(); // JSON id -> the HTTP request, to abort it when the app cancels
const listens = new Map();  // JSON id -> a subscriptions/listen stream the bridge keeps for the app

const isModern = (msg) => msg.params?._meta?.[META_VERSION] !== undefined;
const key = (id) => JSON.stringify(id);

/** The Mcp-Name a method needs: the tool, resource or task it is about. */
function nameOf(msg) {
  switch (msg.method) {
    case "tools/call": case "prompts/get": return msg.params?.name ?? "";
    case "resources/read": return msg.params?.uri ?? "";
    case "tasks/get": case "tasks/update": case "tasks/cancel": return msg.params?.taskId ?? "";
    default: return undefined;
  }
}

/** Header values must be plain printable ASCII; anything else goes base64-encoded, as the protocol defines. */
const headerValue = (v) => {
  const s = String(v);
  return /^[\x20-\x7E]*$/.test(s) && s.trim() === s ? s : `=?base64?${Buffer.from(s, "utf8").toString("base64")}?=`;
};

function modernHeaders(msg) {
  const h = { "MCP-Protocol-Version": msg.params[`_meta`][META_VERSION], "Mcp-Method": msg.method };
  const name = nameOf(msg);
  if (name !== undefined) h["Mcp-Name"] = headerValue(name);
  return h;
}

function modernResult(id, result) {
  reply(id, { resultType: "complete", ...result, _meta: { [META_SERVER]: { name: "xiv-mcp", title: "Final Fantasy XIV (waiting for the game)", version: "bridge" } } });
}

/** Answers a 2026-07-28 request while the server can't be reached: an empty server that offers what the game's will. */
function answerOfflineModern(msg) {
  const cache = { ttlMs: RETRY_MS, cacheScope: "private" };
  const now = new Date().toISOString();
  switch (msg.method) {
    case "server/discover":
      return modernResult(msg.id, {
        supportedVersions: [MODERN],
        capabilities: { tools: { listChanged: true }, resources: { subscribe: true, listChanged: false }, extensions: EXTENSIONS },
        instructions: reason, ...cache,
      });
    case "tools/list": return modernResult(msg.id, { tools: [], ...cache });
    case "resources/list": return modernResult(msg.id, { resources: [], ...cache });
    case "resources/templates/list": return modernResult(msg.id, { resourceTemplates: [], ...cache });
    case "skills/list": return modernResult(msg.id, { skills: [], ...cache });
    case "tools/call": return modernResult(msg.id, { content: [{ type: "text", text: reason }], isError: true });
    // Tasks live in the game and outlast its restarts: keep the app waiting instead of losing the task.
    case "tasks/get":
      return modernResult(msg.id, { taskId: msg.params?.taskId, status: "working", statusMessage: reason, createdAt: now, lastUpdatedAt: now, ttlMs: null, pollIntervalMs: 30000 });
    default: return fail(msg.id, reason, -32603);
  }
}

async function handleModern(msg) {
  if (msg.id === undefined) return; // 2026-07-28 has no other app notifications to pass on
  if (msg.method === "subscriptions/listen") return listen(msg);
  let answered = false;
  const { req, done } = exchange(msg, modernHeaders(msg), (m) => {
    if (m.id !== undefined && key(m.id) === key(msg.id)) answered = true;
    send(m);
  });
  inflight.set(key(msg.id), req);
  try {
    const { status } = await done;
    reason = OFFLINE;
    if (status === 401) { reason = REFUSED; if (!answered) fail(msg.id, REFUSED, -32603); }
    else if (!answered && !req.destroyed) fail(msg.id, `XIV MCP answered with HTTP ${status} and no reply.`, -32603);
    if (status !== 401) wakeListens();
  } catch {
    if (!cancelled.has(key(msg.id))) answerOfflineModern(msg); // a cancelled request gets no answer
  } finally {
    inflight.delete(key(msg.id));
    cancelled.delete(key(msg.id));
  }
}

const cancelled = new Set();

/** The app cancelled a request: closing its HTTP request is how the server learns it (for a listen, it ends the stream). */
function cancel(requestId) {
  const k = key(requestId);
  const l = listens.get(k);
  if (l) {
    l.closed = true;
    clearTimeout(l.timer);
    l.upstream?.destroy();
    listens.delete(k);
    return true;
  }
  const req = inflight.get(k);
  if (!req) return false;
  cancelled.add(k);
  req.destroy();
  return true;
}

/**
 * A subscriptions/listen stream: the bridge keeps the app's side open for as long as the app wants it. Its first acknowledgment goes
 * to the app; when the server goes away (game closed, plugin reloaded), the bridge listens again every few seconds and, once
 * back, tells the app the tool list may have changed.
 */
function listen(msg) {
  const l = { msg, upstream: null, timer: null, acked: false, closed: false, down: false, connecting: false };
  listens.set(key(msg.id), l);
  connectListen(l);
}

function connectListen(l) {
  if (l.closed || l.connecting) return;
  clearTimeout(l.timer);
  l.connecting = true;
  const { req, done } = exchange(l.msg, modernHeaders(l.msg), (m) => {
    if (m.method === "notifications/subscriptions/acknowledged") {
      l.connecting = false;
      if (!l.acked) { l.acked = true; send(m); }
      else if (l.down && l.msg.params?.notifications?.toolsListChanged)
        send({ jsonrpc: "2.0", method: "notifications/tools/list_changed", params: { _meta: { [META_SUBSCRIPTION]: l.msg.id } } });
      l.down = false;
      return;
    }
    if (m.id !== undefined && key(m.id) === key(l.msg.id)) {
      // Refused (a bad filter): the app hears it and the stream is over. A completion means the server stopped: listen again.
      if (m.error) { l.closed = true; listens.delete(key(l.msg.id)); send(m); }
      return;
    }
    send(m);
  });
  l.upstream = req;
  done.then(
    ({ status }) => { if (status === 401) reason = REFUSED; lost(l); },
    () => lost(l));
}

function lost(l) {
  l.connecting = false;
  if (l.closed) return;
  l.down = true;
  if (!l.acked) {
    // The game is away when the app starts listening: acknowledge here, with what will be honoured once it is back.
    l.acked = true;
    const asked = l.msg.params?.notifications ?? {};
    send({ jsonrpc: "2.0", method: "notifications/subscriptions/acknowledged",
           params: { _meta: { [META_SUBSCRIPTION]: l.msg.id }, notifications: asked.toolsListChanged ? { toolsListChanged: true } : {} } });
  }
  l.timer = setTimeout(() => connectListen(l), RETRY_MS);
}

/** A request got through: listen streams waiting for the server try again now instead of at their next retry. */
function wakeListens() {
  for (const l of listens.values()) if (l.down && !l.closed && !l.connecting) connectListen(l);
}

// ------------------------------------------------------------------ input

// Legacy messages are handled in order, one at a time, except tool calls, which may run long and must not hold up pings or
// cancellations. 2026-07-28 requests stand on their own and run side by side.
let queue = Promise.resolve();
readline.createInterface({ input: process.stdin }).on("line", (line) => {
  if (!line.trim()) return;
  let msg;
  try { msg = JSON.parse(line); } catch { return fail(null, "Parse error", -32700); }
  if (msg.method === undefined) return; // a response to something the bridge never asked
  if (msg.method === "notifications/cancelled" && cancel(msg.params?.requestId)) return;
  if (isModern(msg)) return void handleModern(msg);
  if (msg.method === "tools/call") handleLegacy(msg);
  else queue = queue.then(() => handleLegacy(msg));
}).on("close", () => process.exit(0));

log("started, server", URL_.href);
