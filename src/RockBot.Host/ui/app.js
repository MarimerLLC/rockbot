// rockbot's browser client. It talks to the Host's own endpoints with the access token,
// which it keeps in this browser's localStorage; it renders every text it is given as text
// (markdown is escaped first, then only known tags are added).
"use strict";

const $ = id => document.getElementById(id);
const store = {
  get: k => localStorage.getItem("rockbot." + k),
  set: (k, v) => localStorage.setItem("rockbot." + k, v),
  del: k => localStorage.removeItem("rockbot." + k),
};
const state = { thread: null, threads: [], models: [], defaultModel: null, sending: false, feed: [], feedLast: 0, feedAbort: null, quietUntil: 0 };
// The thread whose run the Stop button stops, while a message is being sent (#988).
let stopThread = null;

// ---- HTTP ---------------------------------------------------------------------------------

class Unauthorized extends Error {}

async function api(path, options = {}) {
  const headers = { Authorization: "Bearer " + store.get("token"), ...(options.headers || {}) };
  if (options.json !== undefined) {
    headers["Content-Type"] = "application/json";
    options = { ...options, body: JSON.stringify(options.json) };
  }
  const response = await fetch(path, { ...options, headers });
  if (response.status === 401) {
    showLogin("The token was not accepted.");
    throw new Unauthorized();
  }
  return response;
}

async function apiJson(path, options) {
  const response = await api(path, options);
  const text = await response.text();
  let body = null;
  try { body = text ? JSON.parse(text) : null; } catch { body = null; }
  if (!response.ok) throw new Error((body && (body.detail || body.error || body.title)) || `HTTP ${response.status}: ${text.slice(0, 300)}`);
  return body;
}

// Server-sent events from a fetch response: yields { id, data }.
async function* sse(response, signal) {
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) return;
      buffer += decoder.decode(value, { stream: true }).replace(/\r\n/g, "\n");
      let end;
      while ((end = buffer.indexOf("\n\n")) >= 0) {
        const block = buffer.slice(0, end);
        buffer = buffer.slice(end + 2);
        let id = null, data = "";
        for (const line of block.split("\n")) {
          if (line.startsWith("id:")) id = line.slice(3).trim();
          else if (line.startsWith("data:")) data += line.slice(5).trimStart();
        }
        if (data) yield { id, data: JSON.parse(data) };
      }
    }
  } finally {
    if (signal?.aborted) reader.cancel().catch(() => {});
  }
}

// ---- Rendering helpers --------------------------------------------------------------------

function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (k === "class") node.className = v;
    else if (k.startsWith("on")) node.addEventListener(k.slice(2), v);
    else if (v !== null && v !== undefined && v !== false) node.setAttribute(k, v === true ? "" : v);
  }
  for (const c of children.flat()) if (c !== null && c !== undefined) node.append(c);
  return node;
}

const escapeHtml = s => s.replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

function inline(escaped) {
  // Code spans first, so their content is left alone; links become placeholders before bold and
  // emphasis, so neither reaches into a link.
  return escaped.split(/(`[^`]+`)/g).map(part => {
    if (/^`[^`]+`$/.test(part)) return "<code>" + part.slice(1, -1) + "</code>";
    const links = [];
    const hold = html => `\u0000${links.push(html) - 1}\u0000`;
    return part
      .replace(/\[([^\]]+)\]\((https?:\/\/[^\s)]+)\)/g, (_, text, url) => hold(`<a href="${url}" target="_blank" rel="noopener noreferrer">${text}</a>`))
      .replace(/(^|[\s(])(https?:\/\/[^\s<)\u0000]+)/g, (_, before, url) => before + hold(`<a href="${url}" target="_blank" rel="noopener noreferrer">${url}</a>`))
      .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>")
      .replace(/(^|[^*])\*([^*\s][^*]*)\*/g, "$1<em>$2</em>")
      .replace(/\u0000(\d+)\u0000/g, (_, n) => links[Number(n)]);
  }).join("");
}
// A small markdown subset: fences, headings, lists, tables, paragraphs. Input is escaped first.
function markdown(text) {
  const lines = escapeHtml(text || "").split("\n");
  const out = [];
  let i = 0;
  while (i < lines.length) {
    const line = lines[i];
    if (line.startsWith("```")) {
      const code = [];
      for (i++; i < lines.length && !lines[i].startsWith("```"); i++) code.push(lines[i]);
      i++;
      out.push("<pre><code>" + code.join("\n") + "</code></pre>");
    } else if (/^#{1,6} /.test(line)) {
      const level = Math.min(line.indexOf(" ") + 2, 6);
      out.push(`<h${level}>${inline(line.replace(/^#+ /, ""))}</h${level}>`);
      i++;
    } else if (/^\s*([-*]|\d+\.) /.test(line)) {
      const ordered = /^\s*\d+\. /.test(line);
      const items = [];
      while (i < lines.length && /^\s*([-*]|\d+\.) /.test(lines[i])) items.push("<li>" + inline(lines[i++].replace(/^\s*([-*]|\d+\.) /, "")) + "</li>");
      out.push((ordered ? "<ol>" : "<ul>") + items.join("") + (ordered ? "</ol>" : "</ul>"));
    } else if (/^\s*\|.*\|\s*$/.test(line)) {
      const rows = [];
      while (i < lines.length && /^\s*\|.*\|\s*$/.test(lines[i])) rows.push(lines[i++]);
      const cells = r => r.trim().slice(1, -1).split("|").map(c => inline(c.trim()));
      const body = rows.filter(r => !/^\s*\|[\s:|-]+\|\s*$/.test(r));
      out.push("<table>" + body.map((r, n) => "<tr>" + cells(r).map(c => n === 0 ? `<th>${c}</th>` : `<td>${c}</td>`).join("") + "</tr>").join("") + "</table>");
    } else if (line.trim() === "") {
      i++;
    } else {
      const para = [];
      while (i < lines.length && lines[i].trim() !== "" && !/^(```|#{1,6} |\s*([-*]|\d+\.) |\s*\|)/.test(lines[i])) para.push(inline(lines[i++]));
      out.push("<p>" + para.join("<br>") + "</p>");
    }
  }
  return out.join("");
}

function rich(text) {
  const div = el("div", { class: "msg assistant" });
  div.innerHTML = markdown(text);
  return div;
}

const when = iso => { const d = new Date(iso); return isNaN(d) ? "" : d.toLocaleString([], { dateStyle: "short", timeStyle: "short" }); };
const short = (s, n) => (s && s.length > n ? s.slice(0, n) + "…" : s || "");
const pretty = v => typeof v === "string" ? v : JSON.stringify(v, null, 2);
const formatSize = n => n == null ? "" : n < 1024 ? n + " B" : n < 1048576 ? (n / 1024).toFixed(1) + " KB" : (n / 1048576).toFixed(1) + " MB";

function showError(container, error) {
  if (error instanceof Unauthorized) return;
  container.replaceChildren(el("p", { class: "error" }, String(error.message || error)));
}

// ---- Sign-in ------------------------------------------------------------------------------

function showLogin(message) {
  stopFeed();
  $("app").hidden = true;
  $("login").hidden = false;
  $("login-error").textContent = message || "";
  $("token").focus();
}

$("login-form").addEventListener("submit", async e => {
  e.preventDefault();
  store.set("token", $("token").value.trim());
  $("token").value = "";
  try {
    await apiJson("/agui/threads?limit=1");
    start();
  } catch (error) {
    if (!(error instanceof Unauthorized)) $("login-error").textContent = String(error.message || error);
  }
});

$("logout").addEventListener("click", () => { store.del("token"); showLogin(); });

// ---- Tabs and sidebar ---------------------------------------------------------------------

const loaders = { feed: renderFeed, approvals: loadApprovals, operations: loadOperations, files: loadFiles, servers: loadServers, usage: loadUsage, schedules: loadSchedules };

function showTab(name) {
  for (const b of document.querySelectorAll(".tabs button")) b.classList.toggle("active", b.dataset.tab === name);
  for (const s of document.querySelectorAll(".tab")) s.hidden = s.id !== "tab-" + name;
  store.set("tab", name);
  if (name === "feed") markFeedRead();
  loaders[name]?.();
}

for (const b of document.querySelectorAll(".tabs button")) b.addEventListener("click", () => showTab(b.dataset.tab));
$("open-sidebar").addEventListener("click", () => $("sidebar").classList.add("open"));
$("close-sidebar").addEventListener("click", () => $("sidebar").classList.remove("open"));

// ---- Threads ------------------------------------------------------------------------------

const titles = () => JSON.parse(store.get("titles") || "{}");
function setTitle(id, text) { const t = titles(); if (!t[id]) { t[id] = short(text.replace(/\s+/g, " "), 60); store.set("titles", JSON.stringify(t)); } }
const titleOf = id => titles()[id] || id;

async function loadThreads() {
  const data = await apiJson("/agui/threads");
  const seen = state.threads.find(t => t.id === state.thread?.id)?.lastActivity;
  state.threads = data.threads;
  // The open thread moved on without a notification (a run with nothing to say): show it.
  const now = state.threads.find(t => t.id === state.thread?.id)?.lastActivity;
  if (seen && now && seen !== now && Date.now() > state.quietUntil) followThread(state.thread.id);
  state.defaultModel = data.defaultModel;
  if (state.models.join() !== data.models.join()) {
    state.models = data.models;
    $("model").replaceChildren(...data.models.map(m => el("option", { value: m, selected: m === data.defaultModel }, m)));
  }
  renderThreads();
}

function renderThreads() {
  const groups = [["user", "Chats"], ["schedule", "Schedules"], ["a2a", "Other agents"], ["operations", "Operations"]];
  const nav = $("threads");
  nav.replaceChildren();
  const known = new Set(state.threads.map(t => t.id));
  // A new chat with no messages yet isn't stored on the Host.
  if (state.thread && !known.has(state.thread.id) && state.thread.kind === "user") groups[0].push(state.thread);
  for (const [kind, label, extra] of groups) {
    const items = state.threads.filter(t => t.kind === kind);
    if (extra) items.unshift(extra);
    if (!items.length) continue;
    nav.append(el("h3", {}, label));
    for (const t of items) {
      nav.append(el("a", { class: state.thread?.id === t.id ? "current" : "", onclick: () => openThread(t) },
        titleOf(t.id), el("small", {}, `${t.model}${t.lastActivity ? " · " + when(t.lastActivity) : ""}${t.running ? " · working" : ""}`)));
    }
  }
}

async function openThread(thread) {
  state.thread = thread;
  store.set("thread", thread.id);
  $("sidebar").classList.remove("open");
  showTab("chat");
  renderThreads();
  $("thread-name").textContent = titleOf(thread.id);
  $("thread-meta").textContent = `${thread.kind} · ${thread.model}`;
  const writable = thread.kind === "user";
  if (writable && state.models.includes(thread.model)) $("model").value = thread.model;
  $("composer").hidden = !writable;
  $("stop-note").hidden = true; // the notice belonged to the thread being sent to; a new thread resets it
  $("composer-note").hidden = writable;
  $("composer-note").textContent = writable ? "" : "This session's replies go to the feed; it takes no chat.";
  $("messages").replaceChildren(el("p", { class: "muted" }, "Loading…"));
  $("thread-approvals").replaceChildren();
  await loadHistory(thread);
  loadThreadApprovals();
  if (writable) $("input").focus();
}

// An event the session took ("[Event: kind]" and its text): shown folded, not as the user's words.
function historyItem(m) {
  if (m.role !== "user") return rich(m.text);
  const event = /^\[Event: ([^\]]+)\]\n?/.exec(m.text);
  if (!event) return el("div", { class: "msg user" }, m.text);
  const body = m.text.slice(event[0].length);
  return el("details", { class: "event" }, el("summary", {}, `${event[1]}: ${short(body.split("\n")[0], 160)}`), el("pre", {}, short(body, 8000)));
}

async function loadHistory(thread) {
  const box = $("messages");
  try {
    let history = [];
    if (!thread.isNew) {
      const response = await api(`/agui/threads/${encodeURIComponent(thread.id)}/messages`);
      history = response.status === 404 ? [] : await response.json();
    }
    // Another thread was opened, or a message sent, while this one loaded.
    if (state.thread !== thread || state.sending) return;
    const stick = box.scrollHeight - box.scrollTop - box.clientHeight < 80;
    const first = box.querySelector(".msg, details.event") === null;
    box.replaceChildren(...history.map(historyItem));
    if (!history.length) box.append(el("p", { class: "muted" }, "No messages yet."));
    const firstUser = history.find(m => m.role === "user" && !m.text.startsWith("[Event: "));
    if (firstUser) { setTitle(thread.id, firstUser.text); $("thread-name").textContent = titleOf(thread.id); }
    if (first || stick) box.scrollTop = box.scrollHeight;
  } catch (error) { if (state.thread === thread) showError(box, error); }
}

// The agent went on by itself (an approval's outcome, a background result): show it in the open chat.
let historyReload = 0;
function followThread(sessionId) {
  if (!state.thread || state.thread.id !== sessionId) return;
  clearTimeout(historyReload);
  historyReload = setTimeout(() => {
    const thread = state.thread;
    if (thread?.id === sessionId && !state.sending) loadHistory(thread).then(loadThreadApprovals);
  }, 300);
}

$("new-chat").addEventListener("click", () => {
  const id = "web-" + new Date().toISOString().slice(0, 10) + "-" + crypto.getRandomValues(new Uint32Array(1))[0].toString(16);
  openThread({ id, kind: "user", model: $("model").value || state.defaultModel, isNew: true });
});

// The picker is the open chat's model: a change applies from its next message.
$("model").addEventListener("change", () => {
  const thread = state.thread;
  if (thread?.kind !== "user") return;
  thread.model = $("model").value;
  for (const t of state.threads) if (t.id === thread.id) t.model = thread.model;
  $("thread-meta").textContent = `${thread.kind} · ${thread.model}`;
  renderThreads();
});

$("reload-thread").addEventListener("click", () => state.thread && openThread(state.thread));

// ---- Chat ---------------------------------------------------------------------------------

$("input").addEventListener("keydown", e => {
  if (e.key === "Enter" && !e.shiftKey && !e.isComposing) { e.preventDefault(); $("composer").requestSubmit(); }
});

// ---- Attachments ----------------------------------------------------------------------------

let selectedFiles = [];

function renderAttachments() {
  const box = $("attachments");
  box.replaceChildren();
  box.hidden = selectedFiles.length === 0;
  for (const file of selectedFiles)
    box.append(el("span", { class: "chip" }, `${file.name} (${formatSize(file.size)})`,
      el("button", { type: "button", title: "Remove", "aria-label": "Remove " + file.name,
        onclick: () => { selectedFiles = selectedFiles.filter(f => f !== file); renderAttachments(); } }, "×")));
}

function clearAttachments() {
  selectedFiles = [];
  renderAttachments();
}

$("attach").addEventListener("click", () => $("file-input").click());
$("file-input").addEventListener("change", () => {
  selectedFiles.push(...$("file-input").files);
  $("file-input").value = ""; // so picking the same file again still fires change
  renderAttachments();
});

$("composer").addEventListener("submit", async e => {
  e.preventDefault();
  const text = $("input").value.trim();
  const files = selectedFiles.slice();
  if ((!text && !files.length) || state.sending || !state.thread) return;
  state.sending = true;
  $("send").disabled = true;
  const thread = state.thread;
  const box = $("messages");

  // Files go up first; on failure the error shows as a send error and the files stay selected.
  let paths = [];
  if (files.length) {
    const data = new FormData();
    for (const file of files) data.append("file", file, file.name);
    try {
      const response = await api("/workspace/uploads", { method: "POST", body: data });
      if (!response.ok) throw new Error(await response.text() || `HTTP ${response.status}`);
      paths = ((await response.json()).files || []).map(f => f.path);
    } catch (error) {
      state.sending = false;
      $("send").disabled = false;
      if (!(error instanceof Unauthorized) && state.thread === thread) {
        box.querySelector("p.muted")?.remove();
        box.append(el("p", { class: "error" }, String(error.message || error)));
      }
      return;
    }
    clearAttachments();
  }

  $("input").value = "";
  box.querySelector("p.muted")?.remove();
  box.append(el("div", { class: "msg user" }, [text, ...files.map(f => "📎 " + f.name)].filter(Boolean).join("\n")));
  setTitle(thread.id, text || files.map(f => f.name).join(", "));
  $("thread-name").textContent = titleOf(thread.id);
  const status = el("p", { class: "muted" }, "Working…");
  box.append(status);
  box.scrollTop = box.scrollHeight;

  // The run is going: the Stop button can stop it (#988) — only for the user thread being sent
  // to, as the composer is: schedules, A2A, background runs and operations sessions hand their
  // outcome on. It targets this thread even if another is opened meanwhile, and hides when the
  // run ends (below).
  stopThread = thread.kind === "user" ? thread.id : null;
  $("stop-note").hidden = true;
  $("stop").hidden = stopThread === null;
  $("stop").disabled = false;

  const forwardedProps = { model: thread.model };
  if (paths.length) forwardedProps.attachments = paths;
  const input = {
    threadId: thread.id, runId: crypto.randomUUID(), state: {}, tools: [], context: [],
    messages: [{ id: crypto.randomUUID(), role: "user", content: text }],
    forwardedProps,
  };
  const texts = new Map(), tools = new Map();
  try {
    const response = await api("/agui", { method: "POST", json: input, headers: { Accept: "text/event-stream" } });
    if (!response.ok) throw new Error((await response.json().catch(() => ({}))).error || `HTTP ${response.status}`);
    for await (const { data: ev } of sse(response)) {
      // The user opened another thread: the run goes on, and this one's history shows it later.
      if (state.thread !== thread) continue;
      const stick = box.scrollHeight - box.scrollTop - box.clientHeight < 80;
      switch (ev.type) {
        case "TEXT_MESSAGE_START": {
          const node = rich("");
          texts.set(ev.messageId, { node, text: "" });
          box.insertBefore(node, status);
          break;
        }
        case "TEXT_MESSAGE_CONTENT": {
          const t = texts.get(ev.messageId);
          if (t) { t.text += ev.delta; t.node.innerHTML = markdown(t.text); }
          break;
        }
        case "TOOL_CALL_START": {
          const details = el("details", { class: "tool" }, el("summary", {}, "→ " + ev.toolCallName));
          tools.set(ev.toolCallId, details);
          box.insertBefore(details, status);
          break;
        }
        case "TOOL_CALL_ARGS":
          tools.get(ev.toolCallId)?.append(el("pre", {}, short(ev.delta, 4000)));
          break;
        case "TOOL_CALL_RESULT":
          tools.get(ev.toolCallId)?.append(el("pre", {}, short(ev.content, 4000)));
          break;
        case "CUSTOM":
          if (ev.name === "rockbot.stopped") box.insertBefore(el("p", { class: "muted" }, "Stopped: " + (ev.value?.reason || "")), status);
          if (ev.name === "rockbot.model_fallback") box.insertBefore(el("p", { class: "muted" }, `${ev.value?.to} is answering in place of ${ev.value?.from}, which was ${ev.value?.reason}.`), status);
          break;
        case "RUN_ERROR":
          box.insertBefore(el("p", { class: "error" }, ev.message || "The run failed."), status);
          break;
      }
      if (stick) box.scrollTop = box.scrollHeight;
    }
    thread.isNew = false;
  } catch (error) {
    if (!(error instanceof Unauthorized) && state.thread === thread) box.insertBefore(el("p", { class: "error" }, String(error.message || error)), status);
  } finally {
    status.remove();
    state.sending = false;
    $("send").disabled = false;
    stopThread = null; // the run ended (or failed): the Stop button goes with it
    $("stop").hidden = true;
    $("stop-note").hidden = true;
    // The Host closes the run just after its last event.
    setTimeout(() => loadThreads().catch(() => {}), 1500);
    // Its own run is on screen already: the thread list's refresh below shouldn't reload it.
    state.quietUntil = Date.now() + 3000;
    if (state.thread === thread) loadThreadApprovals();
  }
});

// The Stop button (#988): asks the Host to stop the run the sending thread is working on. The
// run's end — a "Stopped: …" note — then arrives through the stream above, and hides the button.
// An answer of "nothing was running" brings the button back, with a short notice beside it.
$("stop").addEventListener("click", async () => {
  const thread = stopThread;
  if (!thread) return;
  $("stop").disabled = true; // one ask per run; the run's end (or the answer) decides what happens next
  try {
    const body = await apiJson(`/agui/threads/${encodeURIComponent(thread)}/cancel`, { method: "POST", json: {} });
    if (body?.stopped === false) {
      // Nothing was running yet: the button comes back, and says why beside it.
      $("stop").disabled = false;
      $("stop-note").textContent = "Nothing to stop yet.";
      $("stop-note").hidden = false;
    } else {
      $("stop-note").hidden = true; // a stop went through: the run's end shows it
    }
  } catch (error) {
    if (!(error instanceof Unauthorized)) alert(error.message || error);
    $("stop").disabled = false;
  }
});

// ---- Feed ---------------------------------------------------------------------------------

function stopFeed() { state.feedAbort?.abort(); state.feedAbort = null; }

async function runFeed() {
  stopFeed();
  const abort = new AbortController();
  state.feedAbort = abort;
  while (!abort.signal.aborted) {
    try {
      const response = await api(`/agui/notify?after=${state.feedLast}`, { signal: abort.signal, headers: { Accept: "text/event-stream" } });
      for await (const { id, data } of sse(response, abort.signal)) {
        if (data.name !== "rockbot.notification") continue;
        state.feedLast = Math.max(state.feedLast, Number(id) || 0);
        state.feed.unshift(data.value);
        if (state.feed.length > 300) state.feed.pop();
        onFeedItem();
        followThread(data.value.sessionId);
      }
    } catch (error) {
      if (abort.signal.aborted || error instanceof Unauthorized) return;
    }
    await new Promise(r => setTimeout(r, 5000));
  }
}

let feedRender = 0;
function onFeedItem() {
  clearTimeout(feedRender);
  feedRender = setTimeout(() => {
    if (!$("tab-feed").hidden) { markFeedRead(); renderFeed(); } else updateFeedBadge();
    refreshCounts();
  }, 200);
}

function markFeedRead() { store.set("feedRead", String(state.feedLast)); updateFeedBadge(); }
function updateFeedBadge() {
  const read = Number(store.get("feedRead") || 0);
  const unread = state.feed.filter(n => n.id > read).length;
  $("feed-badge").hidden = unread === 0;
  $("feed-badge").textContent = unread;
}

function renderFeed() {
  const box = $("feed");
  if (!state.feed.length) { box.replaceChildren(el("p", { class: "muted" }, "Nothing yet.")); return; }
  box.replaceChildren(...state.feed.map(n => {
    const thread = state.threads.find(t => t.id === n.sessionId);
    return el("div", { class: "card" },
      el("h4", {}, `${when(n.at)} · ${n.kind} · `,
        thread ? el("button", { class: "link", onclick: () => openThread(thread) }, titleOf(n.sessionId)) : n.sessionId),
      rich(n.text));
  }));
}

// ---- Approvals ----------------------------------------------------------------------------

const REPEAT_MINUTES = 30;

// One waiting call. "Allow for a while" approves it, lets the session repeat the tool without
// asking for REPEAT_MINUTES, and runs that session's other waiting calls of the tool: a run of
// related calls (one slot after another, say) is decided once.
function approvalCard(a, siblings = 1) {
  const result = el("div");
  const repeat = a.session && a.caller === "host";
  // "Edit arguments" turns the arguments into a text box; approving then sends the keys the user changed (#975).
  const shown = el("pre", {}, short(pretty(a.arguments ?? {}), 8000));
  let editor = null;
  const edit = () => { editor = el("textarea", { rows: 10, class: "args-editor" }); editor.value = pretty(a.arguments ?? {}); shown.replaceWith(editor); };
  const changes = () => editor ? changedArguments(a.arguments ?? {}, editor.value) : undefined;
  return el("div", { class: "card", "data-approval": a.id },
    el("h4", {}, `${a.server}/${a.tool}`),
    el("div", { class: "muted" }, `${a.effect} · ${when(a.created)} · from ${a.caller}${a.session ? ", session " + a.session : ""} · ${a.id}`),
    shown,
    el("div", { class: "actions" },
      el("button", { class: "primary", onclick: e => decide(e.target, a.id, "approve", result, undefined, changes) }, "Approve (runs once)"),
      repeat ? el("button", { onclick: e => decide(e.target, a.id, "approve", result, REPEAT_MINUTES, changes) },
        siblings > 1 ? `Approve all ${siblings}, and allow ${a.tool} here for ${REPEAT_MINUTES} min` : `Approve, and allow ${a.tool} here for ${REPEAT_MINUTES} min`) : null,
      el("button", { onclick: e => { e.target.remove(); edit(); } }, "Edit arguments"),
      el("button", { onclick: e => decide(e.target, a.id, "reject", result) }, "Reject")),
    result);
}

// The top-level arguments the user changed in the editor: new or changed values, null for removed ones.
// Keys left as they were (hidden ones included) aren't sent, so the bridge keeps their real values.
function changedArguments(original, text) {
  let edited;
  try { edited = JSON.parse(text); } catch { throw new Error("The arguments aren't valid JSON."); }
  if (!edited || typeof edited !== "object" || Array.isArray(edited)) throw new Error("The arguments must be a JSON object.");
  const changed = {};
  for (const [k, v] of Object.entries(edited)) if (JSON.stringify(v) !== JSON.stringify(original[k])) changed[k] = v;
  for (const k of Object.keys(original)) if (!(k in edited)) changed[k] = null;
  return Object.keys(changed).length ? changed : undefined;
}

const siblingsOf = (a, all) => all.filter(b => b.session && b.session === a.session && b.server === a.server && b.tool === a.tool && b.caller === a.caller).length;

async function loadApprovals() {
  const box = $("approvals");
  try {
    const approvals = await apiJson("/approvals?state=pending");
    box.replaceChildren(approvals.length ? "" : el("p", { class: "muted" }, "Nothing is waiting for your approval."),
      ...approvals.map(a => approvalCard(a, siblingsOf(a, approvals))));
    setBadge("approvals-badge", approvals.length);
    await loadRules();
  } catch (error) { showError(box, error); }
}

// Proposed rules (the user accepts or dismisses each) and the rules in force.
async function loadRules() {
  const [proposals, rules] = await Promise.all([apiJson("/approvals/proposals"), apiJson("/approvals/rules")]);
  $("proposals").replaceChildren(...(proposals.length ? [el("h3", {}, "Proposed rules"),
    el("p", { class: "muted" }, "You kept approving these calls. Accept a rule to let calls like them run without asking.")] : []),
    ...proposals.map(p => {
      const result = el("div");
      return el("div", { class: "card" },
        el("h4", {}, `${p.server}/${p.tool}, approved ${p.approvals} times`),
        el("p", { class: "muted" }, ruleText(p.rule)),
        el("pre", {}, pretty(p.rule)),
        el("div", { class: "actions" },
          el("button", { class: "primary", onclick: e => ruleAction(e.target, `/approvals/proposals/${encodeURIComponent(p.key)}/accept`, "POST", result) }, "Accept rule"),
          el("button", { onclick: e => ruleAction(e.target, `/approvals/proposals/${encodeURIComponent(p.key)}/dismiss`, "POST", result) }, "Dismiss")),
        result);
    }));
  $("rules").replaceChildren(...(rules.length ? [el("h3", {}, "Rules in force")] : []),
    ...rules.map(r => {
      const result = el("div");
      const what = r.source === "grant" ? `for session ${r.session}, until ${when(r.expires)}` : r.source === "config" ? "from the bridge's config" : `accepted ${when(r.created)}`;
      return el("div", { class: "card" },
        el("h4", {}, `${r.rule.Server}/${r.rule.Tool}`),
        el("p", { class: "muted" }, `${ruleText(r.rule)} · ${what}`),
        r.id ? el("div", { class: "actions" },
          el("button", { onclick: e => ruleAction(e.target, `/approvals/rules/${encodeURIComponent(r.id)}`, "DELETE", result) }, "Remove")) : null,
        result);
    }));
}

function ruleText(rule) {
  const args = Object.entries(rule.Arguments || {});
  return `${rule.Tool === "*" ? "Any tool" : rule.Tool} on ${rule.Server} runs without asking` +
    (args.length ? ` when ${args.map(([k, v]) => `${k} is ${v}`).join(" and ")}.` : ", whatever its arguments.");
}

async function ruleAction(button, path, method, result) {
  for (const b of button.parentElement.querySelectorAll("button")) b.disabled = true;
  try {
    await apiJson(path, { method, json: method === "POST" ? {} : undefined });
    await loadRules();
  } catch (error) {
    result.replaceChildren(el("p", { class: "error" }, String(error.message || error)));
    for (const b of button.parentElement.querySelectorAll("button")) b.disabled = false;
  }
}

// Waiting calls of the open chat, under its messages, so the user decides where they were asked.
async function loadThreadApprovals() {
  const thread = state.thread, box = $("thread-approvals");
  if (!thread || thread.isNew) { box.replaceChildren(); return; }
  try {
    const approvals = await apiJson("/approvals?state=pending");
    if (state.thread !== thread) return;
    const mine = approvals.filter(a => a.session === thread.id);
    // Cards being decided stay as they are; the others, decided ones included, follow what is waiting now.
    const busy = new Set([...box.querySelectorAll("[data-approval]")]
      .filter(c => c.querySelector("button:disabled") && !c.dataset.decided).map(c => c.dataset.approval));
    for (const card of box.querySelectorAll("[data-approval]")) if (!busy.has(card.dataset.approval)) card.remove();
    box.append(...mine.filter(a => !busy.has(a.id)).map(a => approvalCard(a, siblingsOf(a, mine))));
    setBadge("approvals-badge", approvals.length);
  } catch { /* the Approvals tab shows the error */ }
}

async function decide(button, id, action, result, repeatMinutes, changes) {
  let reason = null, args;
  try { args = changes?.(); } catch (error) { result.replaceChildren(el("p", { class: "error" }, error.message)); return; }
  if (action === "reject") {
    reason = prompt("Why? (optional, for the agent)");
    if (reason === null) return;
  }
  for (const b of button.parentElement.querySelectorAll("button")) b.disabled = true;
  result.replaceChildren(el("p", { class: "muted" }, action === "reject" ? "Rejecting…" : "Approved; running the call…"));
  try {
    const decision = await apiJson(`/approvals/${encodeURIComponent(id)}/${action}`,
      { method: "POST", json: action === "reject" ? { reason } : { repeatMinutes, arguments: args } });
    if (action === "reject") { result.replaceChildren(el("p", { class: "ok" }, "Rejected: it will not run. The agent has been told.")); }
    else {
      const r = decision.approval?.result;
      const text = (r?.content || []).map(c => c.text ?? `[${c.type}]`).join("\n");
      const also = decision.alsoApproved?.length || 0;
      result.replaceChildren(
        el("p", { class: r?.isError ? "error" : "ok" }, (r?.isError ? `It ran and failed: ${r.error || ""}` : "Approved: it ran once.") +
          (decision.approval?.originalArguments ? " It ran with your changed arguments." : "") + " The agent has been told and goes on."),
        decision.grant ? el("p", { class: "muted" }, `This chat may call ${decision.approval.tool} without asking until ${when(decision.grant.expires)}` +
          (also ? `; ${also} more waiting call(s) ran too.` : ".")) : "",
        text ? el("details", {}, el("summary", {}, "Result"), el("pre", {}, short(text, 4000))) : "",
        decision.proposal ? el("p", { class: "muted" }, "You keep approving this call: the Approvals tab proposes a rule you can accept.") : "");
    }
    refreshCounts();
    button.closest("[data-approval]")?.setAttribute("data-decided", "1");
    // Calls approved along with this one are decided too: their cards go.
    for (const other of decision.alsoApproved || []) document.querySelectorAll(`[data-approval="${CSS.escape(other)}"]`).forEach(c => c.remove());
    if (!$("tab-approvals").hidden) loadRules().catch(() => {});
  } catch (error) {
    result.replaceChildren(el("p", { class: "error" }, String(error.message || error)));
    for (const b of button.parentElement.querySelectorAll("button")) b.disabled = false;
  }
}

// ---- Operations and questions -------------------------------------------------------------

$("ops-all").addEventListener("change", () => loadOperations());

async function loadOperations() {
  const box = $("operations");
  try {
    const ops = await apiJson($("ops-all").checked ? "/operations?all=true&limit=50" : "/operations");
    if (!ops.length) { box.replaceChildren(el("p", { class: "muted" }, "Nothing is running in the background, and nothing is watched.")); return; }
    box.replaceChildren(...ops.map(op => {
      const what = op.kind === "question" ? (op.server ? `Question from ${op.server}/${op.tool}` : "Question from the agent")
        : op.kind === "watch" ? `Watch on ${op.server} ${op.tool}` : op.kind === "a2a" ? `Message to agent ${op.server}` : `${op.server}/${op.tool}`;
      const card = el("div", { class: "card" }, el("h4", {}, what),
        el("div", { class: "muted" }, `${op.status} · started ${when(op.created)}${op.status === "running" && op.deadline ? " · deadline " + when(op.deadline) : ""}${op.reason ? " · " + op.reason : ""} · session ${op.session} · ${op.id}`));
      if (op.kind === "question" && op.status === "running") card.append(questionForm(op));
      else if (op.status === "running") card.append(el("div", { class: "actions" }, el("button", { onclick: e => cancelOp(e.target, op.id) }, op.kind === "watch" ? "Stop watching" : "Cancel")));
      return card;
    }));
  } catch (error) { showError(box, error); }
}

async function cancelOp(button, id) {
  if (!confirm("Stop it? Its session is told.")) return;
  button.disabled = true;
  try { await apiJson(`/operations/${encodeURIComponent(id)}/cancel`, { method: "POST", json: {} }); loadOperations(); refreshCounts(); }
  catch (error) { alert(error.message || error); button.disabled = false; }
}

function questionForm(op) {
  const form = op.arguments || {};
  const fromServer = !!op.server;
  const note = el("div");
  const fields = [];
  const body = el("div", { class: "body" },
    fromServer ? el("p", { class: "muted" }, "What follows is the server's text:") : "",
    rich(form.message || ""));
  const send = async (action, button) => {
    let content;
    if (action === "accept" && form.mode !== "url") {
      content = {};
      for (const f of fields) {
        const v = f.read();
        if (v === undefined || v === "") { if (f.required) { note.replaceChildren(el("p", { class: "error" }, `${f.name} is required.`)); return; } continue; }
        content[f.name] = v;
      }
    }
    button.disabled = true;
    try {
      const r = await apiJson(`/operations/${encodeURIComponent(op.id)}/answer`, { method: "POST", json: { action, content } });
      note.replaceChildren(el("p", { class: "ok" }, r?.reason || "Answered."));
      refreshCounts();
    } catch (error) { note.replaceChildren(el("p", { class: "error" }, String(error.message || error))); button.disabled = false; }
  };
  if (form.mode === "url" && form.url) {
    const safe = /^https?:\/\//i.test(form.url);
    body.append(safe ? el("p", {}, el("a", { href: form.url, target: "_blank", rel: "noopener noreferrer" }, "Open: " + form.url)) : el("pre", {}, form.url));
    return el("div", {}, body, el("div", { class: "actions" },
      el("button", { class: "primary", onclick: e => send("accept", e.target) }, "Done"),
      el("button", { onclick: e => send("decline", e.target) }, "Decline")), note);
  }
  const schema = form.requestedSchema || {};
  const required = new Set(schema.required || []);
  for (const [name, def] of Object.entries(schema.properties || {})) {
    const label = def.title || def.description ? `${name} (${def.title || def.description})` : name;
    const choices = def.enum || (def.oneOf || def.anyOf || []).map(o => o.const);
    let input, read;
    if (def.type === "array") {
      const options = (def.items?.enum || (def.items?.oneOf || def.items?.anyOf || []).map(o => o.const) || []);
      const boxes = options.map(o => el("input", { type: "checkbox", value: o }));
      input = el("div", {}, ...boxes.map((b, n) => el("label", {}, b, " " + options[n], " ")));
      read = () => boxes.filter(b => b.checked).map(b => b.value);
    } else if (choices.length) {
      input = el("select", {}, el("option", { value: "" }, ""), ...choices.map(c => el("option", { value: c }, c)));
      read = () => input.value || undefined;
    } else if (def.type === "boolean") {
      input = el("input", { type: "checkbox" });
      read = () => input.checked;
    } else if (def.type === "number" || def.type === "integer") {
      input = el("input", { type: "number", step: def.type === "integer" ? "1" : "any" });
      read = () => input.value === "" ? undefined : Number(input.value);
    } else {
      input = el(fromServer ? "input" : "textarea", { type: def.format === "password" ? "password" : "text", rows: 3 });
      read = () => input.value;
    }
    fields.push({ name, required: required.has(name), read });
    body.append(el("label", { class: "form-field" }, el("span", {}, label + (required.has(name) ? "" : " (optional)")), input));
  }
  return el("div", {}, body, el("div", { class: "actions" },
    el("button", { class: "primary", onclick: e => send("accept", e.target) }, "Answer"),
    el("button", { onclick: e => send("decline", e.target) }, "Decline")), note);
}

// ---- Files --------------------------------------------------------------------------------

// The workspace, a directory at a time; files download through the Host with the token.
async function loadFiles(path = store.get("filesPath") || ".") {
  const box = $("files");
  const seq = state.filesSeq = (state.filesSeq || 0) + 1;
  const parts = path === "." ? [] : path.split("/").filter(p => p && p !== ".");
  const crumbs = [el("button", { class: "link", onclick: () => loadFiles(".") }, "workspace")];
  parts.forEach((p, n) => crumbs.push(" / ", el("button", { class: "link", onclick: () => loadFiles(parts.slice(0, n + 1).join("/")) }, p)));
  $("files-path").replaceChildren(...crumbs);
  try {
    const listing = await apiJson("/workspace/files?path=" + encodeURIComponent(path));
    if (seq !== state.filesSeq) return; // a later click owns the view
    if (store.get("filesPath") !== path) store.set("filesPath", path);
    const hidden = $("files-hidden").checked;
    const entries = listing.entries.filter(e => hidden || !e.name.startsWith("."))
      .sort((a, b) => (b.directory - a.directory) || a.name.localeCompare(b.name));
    const join = name => (parts.length ? parts.join("/") + "/" : "") + name;
    const rows = entries.map(e => el("tr", {},
      el("td", {}, e.directory
        ? el("button", { class: "link", onclick: () => loadFiles(join(e.name)) }, e.name + "/")
        : e.name),
      el("td", {}, formatSize(e.size)),
      el("td", {}, e.modified ? when(e.modified) : ""),
      el("td", {}, e.directory ? "" : el("button", { onclick: ev => download(ev.target, join(e.name), e.name) }, "Download"))));
    box.replaceChildren(rows.length
      ? el("table", {}, el("tr", {}, el("th", {}, "Name"), el("th", {}, "Size"), el("th", {}, "Modified"), el("th", {}, "")), ...rows)
      : el("p", { class: "muted" }, "Nothing here yet."));
  } catch (error) {
    if (seq !== state.filesSeq) return;
    if (path !== ".") store.del("filesPath");
    showError(box, error);
  }
}

async function download(button, path, name) {
  button.disabled = true;
  try {
    const response = await api("/workspace/download?path=" + encodeURIComponent(path));
    if (!response.ok) throw new Error(await response.text() || `HTTP ${response.status}`);
    const url = URL.createObjectURL(await response.blob());
    const link = el("a", { href: url, download: name });
    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60000);
  } catch (error) { if (!(error instanceof Unauthorized)) alert(error.message || error); }
  button.disabled = false;
}

$("files-hidden").addEventListener("change", () => loadFiles());
$("files-reload").addEventListener("click", () => loadFiles());

// ---- Servers ------------------------------------------------------------------------------

async function loadServers() {
  const box = $("servers");
  try {
    const servers = await apiJson("/mcp/signin");
    if (!servers.length) { box.replaceChildren(el("p", { class: "muted" }, "No server needs a sign-in.")); return; }
    box.replaceChildren(...servers.map(s => el("div", { class: "card" },
      el("h4", {}, s.name), el("div", { class: s.connected ? "ok" : "muted" }, `${s.state}${s.connected ? ", connected" : ""}${s.message ? " — " + s.message : ""}`),
      el("div", { class: "actions" },
        el("button", { class: s.connected ? "" : "primary", onclick: e => signIn(e.target, s.name) }, s.connected ? "Sign in again" : "Sign in"),
        s.state === "signed-in" ? el("button", { onclick: e => signOut(e.target, s.name) }, "Sign out") : ""))));
  } catch (error) { showError(box, error); }
}

async function signIn(button, name) {
  button.disabled = true;
  // Opened now, inside the click, so the browser doesn't block it; pointed at the link once known.
  const tab = window.open("about:blank", "_blank");
  try {
    const start = await apiJson(`/mcp/signin/${encodeURIComponent(name)}`, { method: "POST" });
    if (start?.authorizationUrl && /^https?:\/\//i.test(start.authorizationUrl)) {
      if (tab) { tab.opener = null; tab.location = start.authorizationUrl; }
      else window.location.assign(start.authorizationUrl);
    } else { tab?.close(); alert("The server let the bridge in without a sign-in."); }
    for (let n = 0; n < 60; n++) {
      await new Promise(r => setTimeout(r, 5000));
      const s = (await apiJson("/mcp/signin")).find(x => x.name === name);
      if (!s || s.state !== "pending") break;
    }
  } catch (error) { tab?.close(); alert(error.message || error); }
  loadServers();
}

async function signOut(button, name) {
  if (!confirm(`Delete the bridge's tokens for ${name}? You'll have to sign in again to use it.`)) return;
  button.disabled = true;
  try { await apiJson(`/mcp/signout/${encodeURIComponent(name)}`, { method: "POST" }); } catch (error) { alert(error.message || error); }
  loadServers();
}

// ---- Usage --------------------------------------------------------------------------------

async function loadUsage() {
  const box = $("usage");
  try {
    const u = await apiJson("/usage?runs=30");
    const money = c => "$" + c.toFixed(4);
    const num = n => n.toLocaleString();
    const table = (head, rows) => el("table", {}, el("tr", {}, ...head.map(h => el("th", {}, h))), ...rows.map(r => el("tr", {}, ...r.map(c => el("td", {}, c)))));
    box.replaceChildren(
      el("h3", {}, "Totals"),
      table(["Period", "Calls", "Input", "Cached", "Output", "Cost", "Skipped fires"], u.periods.map(p => [p.name, num(p.total.calls), num(p.total.inputTokens), num(p.total.cachedInputTokens), num(p.total.outputTokens), money(p.total.cost), num(p.skippedFires)])),
      el("h3", {}, "By model, since " + when(u.since)),
      table(["Model", "Calls", "Input", "Cached", "Output", "Cost", "As fallback"], u.models.map(m => [m.model, num(m.calls), num(m.inputTokens), num(m.cachedInputTokens), num(m.outputTokens), money(m.cost), m.fallbackCalls ? `${num(m.fallbackCalls)} calls, ${money(m.fallbackCost)}` : ""])),
      el("h3", {}, "Recent runs"),
      table(["Session", "Model", "Ended", "Calls", "Input", "Output", "Cost"], u.runs.map(r => [titleOf(r.sessionId), r.model, when(r.ended), num(r.calls), num(r.inputTokens), num(r.outputTokens), money(r.cost)])));
  } catch (error) { showError(box, error); }
}

// ---- Schedules ----------------------------------------------------------------------------

$("schedules-all").addEventListener("change", () => loadSchedules());

async function loadSchedules() {
  const box = $("schedules");
  try {
    const schedules = await apiJson($("schedules-all").checked ? "/schedules?all=true" : "/schedules");
    if (!schedules.length) { box.replaceChildren(el("p", { class: "muted" }, "There are no schedules.")); return; }
    box.replaceChildren(...schedules.map(scheduleCard));
  } catch (error) { showError(box, error); }
}

function scheduleCard(s) {
  const timing = s.cron ? `cron '${s.cron}'` : "one-shot";
  // In the schedule's own zone, beside which it is shown; "local" follows the user, so the browser's zone.
  const zone = s.timeZone === "local" ? undefined : s.timeZone;
  let next = "";
  if (s.nextFire) {
    try { next = new Date(s.nextFire).toLocaleString([], { dateStyle: "short", timeStyle: "short", timeZone: zone }); }
    catch { next = when(s.nextFire); }
  }
  const state = !s.enabled ? "ended or cancelled"
    : s.paused ? (next ? `paused (next would be ${next})` : "paused")
    : next ? `next ${next}` : "ended";
  const card = el("div", { class: "card" },
    el("h4", {}, s.id),
    el("div", { class: "muted" }, `${timing}, ${s.timeZone}, ${state}${s.model ? " · model " + s.model : ""}${s.gate ? ` · gate \`${s.gate}\`` : ""}`),
    el("div", { class: "body" }, short(s.prompt, 300)));
  if (s.enabled)
    card.append(el("div", { class: "actions" },
      el("button", { onclick: e => scheduleAction(e.target, s.id, s.paused ? "resume" : "pause") }, s.paused ? "Resume" : "Pause"),
      el("button", { onclick: e => editSchedule(e.target, s) }, "Edit"),
      el("button", { onclick: e => confirmCancel(e.target, s.id) }, "Cancel")));
  return card;
}

async function scheduleAction(button, id, action) {
  button.disabled = true;
  try {
    await apiJson(`/schedules/${encodeURIComponent(id)}/${action}`, { method: "POST", json: {} });
    loadSchedules();
  } catch (error) { alert(error.message || error); button.disabled = false; }
}

// Two clicks, not window.confirm: the first asks, the second cancels; after a while it asks again.
function confirmCancel(button, id) {
  if (button.dataset.confirm !== "1") {
    button.dataset.confirm = "1";
    button.textContent = "Cancel? Click again";
    setTimeout(() => { button.dataset.confirm = ""; button.textContent = "Cancel"; }, 4000);
    return;
  }
  scheduleAction(button, id, "cancel");
}

function editSchedule(button, s) {
  const prompt = el("textarea", { rows: 3 }, s.prompt);
  const cron = el("input", { type: "text", value: s.cron || "" });
  const at = el("input", { type: "text", placeholder: "e.g. 2026-12-24T09:00" });
  const zone = el("input", { type: "text", value: s.timeZone });
  const model = el("select", {}, ...state.models.map(m => el("option", { value: m, selected: m === s.model }, m)));
  const note = el("div");
  button.closest(".card").replaceChildren(
    el("h4", {}, `${s.id} — edit`),
    el("label", { class: "form-field" }, el("span", {}, "Prompt"), prompt),
    el("label", { class: "form-field" }, el("span", {}, "Cron (repeating)"), cron),
    el("label", { class: "form-field" }, el("span", {}, "At (once; giving it makes the schedule one-shot)"), at),
    el("label", { class: "form-field" }, el("span", {}, "Time zone (IANA id, or local)"), zone),
    el("label", { class: "form-field" }, el("span", {}, "Model"), model),
    el("div", { class: "actions" },
      el("button", { class: "primary", onclick: e => saveSchedule(e.target, s, { prompt, cron, at, zone, model, note }) }, "Save"),
      el("button", { onclick: () => loadSchedules() }, "Back")),
    note);
}

// Only the fields that changed and are not empty go to the server; the rest stay as they are.
async function saveSchedule(button, s, form) {
  const body = {};
  const prompt = form.prompt.value.trim();
  if (prompt && prompt !== s.prompt) body.prompt = prompt;
  const cron = form.cron.value.trim();
  if (cron && cron !== (s.cron || "")) body.cron = cron;
  const at = form.at.value.trim();
  if (at) body.at = at;
  const zone = form.zone.value.trim();
  if (zone && zone !== s.timeZone) body.timeZone = zone;
  if (form.model.value && form.model.value !== s.model) body.model = form.model.value;
  if (!Object.keys(body).length) { loadSchedules(); return; }
  button.disabled = true;
  try {
    await apiJson(`/schedules/${encodeURIComponent(s.id)}`, { method: "PATCH", json: body });
    loadSchedules();
  } catch (error) {
    button.disabled = false;
    form.note.replaceChildren(el("p", { class: "error" }, String(error.message || error)));
  }
}

// ---- Badges -------------------------------------------------------------------------------

function setBadge(id, n) { $(id).hidden = !n; $(id).textContent = n; }

async function refreshCounts() {
  try {
    const [approvals, ops] = await Promise.all([apiJson("/approvals?state=pending"), apiJson("/operations")]);
    setBadge("approvals-badge", approvals.length);
    setBadge("operations-badge", ops.filter(o => o.kind === "question" && o.status === "running").length);
  } catch { /* shown when the tab is opened */ }
}

// ---- Start --------------------------------------------------------------------------------

async function start() {
  $("login").hidden = true;
  $("app").hidden = false;
  try { await loadThreads(); } catch (error) { if (error instanceof Unauthorized) return; }
  const last = state.threads.find(t => t.id === store.get("thread"));
  const tab = store.get("tab") || "chat";
  if (last) await openThread(last);
  else if (state.threads.some(t => t.kind === "user")) await openThread(state.threads.find(t => t.kind === "user"));
  else $("new-chat").click();
  if (tab !== "chat") showTab(tab);
  // The feed replays the recent past, then follows; the badge counts what came since it was last read.
  const read = Number(store.get("feedRead") || 0);
  state.feed = [];
  state.feedLast = Math.max(0, read - 50);
  runFeed();
  refreshCounts();
  // Once per page, however often the user signs in again.
  if (!state.timers) {
    state.timers = true;
    setInterval(refreshCounts, 30000);
    setInterval(() => loadThreads().catch(() => {}), 60000);
  }
}

if (store.get("token")) start(); else showLogin();
