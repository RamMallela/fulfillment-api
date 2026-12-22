import { createDiagram } from "./diagram.js";
import { connect } from "./engine.js";

const $ = (s, root = document) => root.querySelector(s);
const esc = (s) => String(s ?? "").replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
const reduced = matchMedia("(prefers-reduced-motion: reduce)").matches;
const wait = (ms) => new Promise((r) => setTimeout(r, reduced ? 0 : ms));
const lower = (s) => String(s ?? "").toLowerCase();
const plural = (n, one, many = one + "s") => `${n} ${n === 1 ? one : many}`;

const diagram = createDiagram($("#diagram"));
const state = { ch: "race", settings: { versionChecks: true, idempotency: true, outbox: true }, snap: null, busy: false, logSeen: 0, run: 0 };
let engine;

/* ---------- Talking to the engine ---------- */

async function call(method, ...args) {
  const r = await engine.call(method, ...args);
  const snap = r.snapshot ?? (r.settings ? r : null);
  if (snap) apply(snap);
  return r;
}

async function resetLab(overrides = {}) {
  Object.assign(state.settings, overrides);
  const s = state.settings;
  state.logSeen = 0;
  diagram.clear();
  return call("Reset", s.versionChecks, s.idempotency, s.outbox, 4);
}

function apply(snap) {
  state.snap = snap;
  diagram.down(snap.crashed ? ["api", "engine", "dispatcher"] : []);
  diagram.outbox(snap.settings.outbox);
  diagram.badge("receiver", snap.receiver.up ? (snap.receiver.failNext ? `fails ×${snap.receiver.failNext}` : "") : "down", "var(--bad)");
  diagram.badge("outbox", snap.settings.outbox && snap.stats.pending ? `${snap.stats.pending} waiting` : "", "var(--wait)");
  diagram.badge("store", snap.stats.conflicts ? `${snap.stats.conflicts} retried` : "", "var(--bad)");
  renderLog();
  renderStats();
}

/* ---------- Request log and totals ---------- */

function renderLog() {
  const entries = state.snap.log.slice(0, 40);
  const seen = state.logSeen;
  $("#log").innerHTML = entries.map((e) => {
    const cls = e.status >= 500 ? "s5" : e.status >= 400 ? "s4" : e.status >= 200 ? "s2" : "s0";
    const time = new Date(e.at).toISOString().slice(11, 19);
    return `<li class="${e.seq > seen ? "new" : ""}"><span class="t">${time}</span><span class="m">${esc(e.method)}</span><span class="p" title="${esc(e.path)}">${esc(e.path)}</span><span class="c ${cls}">${e.status || "·"}</span><span class="d">${esc(e.summary)}${e.detail ? ` <span class="t">${esc(e.detail)}</span>` : ""}</span></li>`;
  }).join("");
  state.logSeen = Math.max(seen, ...entries.map((e) => e.seq), 0);
}

function renderStats() {
  const s = state.snap.stats;
  $("#stats").innerHTML = [
    ["Races retried", s.conflicts], ["Retries replayed", s.replays], ["Webhooks delivered", s.delivered], ["Events lost", s.lost],
  ].map(([k, v]) => `<span>${k} <b>${v}</b></span>`).join("");
}

/* ---------- Chapters ---------- */

const GUARDS = {
  versionChecks: { label: "Version checks", on: "Each commit checks that the stock it read hasn't changed since. A request that loses the race re-reads and decides again.", off: "Commits overwrite whatever is there. Two requests that read the same stock both reserve it." },
  idempotency: { label: "Idempotency keys", on: "The client sends the same Idempotency-Key when it retries, and the API answers with the order it already created.", off: "The client has no key to send, so its retry looks like a brand-new order." },
  outbox: { label: "Transactional outbox", on: "Events are written in the same commit as the change. A dispatcher sends them, and picks them up again after a restart.", off: "The code saves the change, then sends the webhook. If the process dies in between, the event is gone." },
};

const CHAPTERS = {
  race: {
    title: "The last ten lamps",
    lede: "There are 10 desk lamps left, and 50 customers press Buy at the same moment. Each request reads the stock, decides, and writes.",
    guard: "versionChecks",
    actions: [["Send 50 orders at once", runRace]],
    enter: viewRace,
  },
  retry: {
    title: "The lost response",
    lede: "A shop's checkout places an order. The order is created, but the response is lost on the way back, so the checkout times out and sends the order again.",
    guard: "idempotency",
    actions: [["Place an order and lose the response", runRetry], ["Reuse the key for a different order", runReuse, "ghost"]],
    enter: viewRetry,
  },
  crash: {
    title: "The crash",
    lede: "The warehouse picks an order, and the process dies a moment after saving it, before the shop's webhook is sent. Then it restarts.",
    guard: "outbox",
    actions: [["Move it along, then crash", runCrash], ["Restart the process", runRestart, "ghost"]],
    enter: viewCrash,
  },
  flaky: {
    title: "The receiver is down",
    lede: "The shop's webhook endpoint is having a bad minute. Every order change still has to reach it, exactly as it happened.",
    guard: null,
    actions: [["Send an event", runFlaky]],
    enter: viewFlaky,
  },
  board: {
    title: "Run the floor",
    lede: "Place orders, pick, pack and ship them, receive stock. Try the moves the lifecycle doesn't allow, or act on a stale copy of an order, and read what the API answers.",
    guard: null,
    actions: [],
    enter: viewBoard,
  },
};

function renderChapter() {
  const c = CHAPTERS[state.ch];
  const g = c.guard && GUARDS[c.guard];
  const on = g ? state.settings[c.guard] : true;
  $("#chapter").innerHTML = `
    <h1>${esc(c.title)}</h1>
    <p class="lede">${esc(c.lede)}</p>
    ${g ? `<div class="guard ${on ? "" : "off"}"><strong>${esc(g.label)} ${on ? "on" : "off"}</strong>
      <button class="switch" role="switch" aria-checked="${on}" aria-label="${esc(g.label)}" id="guard"></button>
      <small>${esc(on ? g.on : g.off)}</small></div>` : ""}
    ${c.actions.length ? `<div class="actions">${c.actions.map(([label, , kind], i) => `<button class="btn ${kind ?? ""}" data-a="${i}">${esc(label)}</button>`).join("")}</div>` : ""}
    <div id="verdict"></div>
    <p class="how" id="how"></p>`;
  $("#guard")?.addEventListener("click", async () => {
    if (state.busy) return;
    await busy(async () => { await resetLab({ [c.guard]: !state.settings[c.guard] }); renderChapter(); await c.enter(); });
  });
  document.querySelectorAll("#chapter [data-a]").forEach((b) => b.addEventListener("click", () => busy(c.actions[+b.dataset.a][1])));
}

async function busy(fn) {
  if (state.busy) return;
  state.busy = true;
  document.querySelectorAll("#chapter .btn, #view button").forEach((b) => (b.disabled = true));
  try { await fn(); } catch (e) { console.error(e); verdict("bad", "Something went wrong", esc(e.message)); }
  finally {
    state.busy = false;
    document.querySelectorAll("#chapter .btn, #view button").forEach((b) => (b.disabled = false));
  }
}

function verdict(kind, title, html) {
  $("#verdict").innerHTML = `<div class="verdict ${kind}"><h2>${esc(title)}</h2><p>${html}</p></div>`;
}
const how = (html) => ($("#how").innerHTML = html);

async function select(ch) {
  if (state.busy) return;
  state.ch = ch;
  state.run++;
  document.querySelectorAll("#chapters button").forEach((b) => b.setAttribute("aria-selected", b.dataset.ch === ch));
  await busy(async () => {
    await resetLab({ versionChecks: true, idempotency: true, outbox: true });
    renderChapter();
    await CHAPTERS[ch].enter();
  });
}

/* ---------- 1. The last ten lamps ---------- */

const LAMP = `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M7 21h10M12 21v-6M9 4l7 5-3 3-7-5zM16 9l2 3" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>`;

function viewRace() {
  $("#view").innerHTML = `
    <div class="metrics">
      <div class="metric ok"><b id="m-ok">0</b><span>got a lamp</span></div>
      <div class="metric wait"><b id="m-wait">0</b><span>backordered</span></div>
      <div class="metric req"><b id="m-race">0</b><span>commits lost a race and retried</span></div>
      <div class="metric bad"><b id="m-over">0</b><span>promised lamps that don't exist</span></div>
    </div>
    <div class="race">
      <div><h3>The shelf: 10 lamps</h3><div class="rack" id="rack">${Array.from({ length: 10 }, () => `<div class="slot">${LAMP}</div>`).join("")}</div>
        <p class="rack-note" id="rack-note">Nothing reserved yet.</p></div>
      <div><h3>50 customers, all at once</h3><div class="crowd" id="crowd">${Array.from({ length: 50 }, (_, i) => `<div class="cust" id="c${i + 1}">#${i + 1}</div>`).join("")}</div></div>
    </div>`;
  how(`Every request goes through the real <code>FulfillmentService</code>, with 4 ms of simulated database latency so the requests genuinely overlap. The page then replays what each one did, in the order they finished.`);
}

async function runRace() {
  viewRace();
  await resetLab();
  const r = await call("Burst", "LAMP-DESK-LED", 50);
  const stock = r.stock;
  const byFinish = [...r.requests].sort((a, b) => a.finished - b.finished);
  let shown = 0, ok = 0, waitN = 0, raced = 0, over = 0;
  const promised = new Set();
  // Allocations beyond the stock that existed, in finishing order, are the oversold ones.
  for (const q of byFinish) if (q.status === "Allocated") { if (promised.size < stock) promised.add(q.client); }
  const runId = state.run;

  await Promise.all(r.requests.map(async (q) => {
    const tile = $(`#c${q.client}`);
    const delay = (q.client - 1) * 24;
    await wait(delay);
    if (runId !== state.run) return;
    tile.classList.add("sent");
    await diagram.send("request", { ms: 620, r: 4 });
    for (let k = 1; k < q.attempts; k++) {
      diagram.flash("store");
      $("#m-race").textContent = ++raced;
      await diagram.send("retry", { ms: 360, r: 3.5, color: "var(--bad)" });
    }
    const isOk = q.status === "Allocated";
    const isOver = isOk && !promised.has(q.client);
    await diagram.send("response", { ms: 560, r: 4, color: isOver ? "var(--bad)" : isOk ? "var(--ok)" : "var(--wait)" });
    tile.classList.remove("sent");
    tile.classList.add(isOver ? "over" : isOk ? "ok" : "wait");
    tile.innerHTML = `#${q.client}<span class="o">${isOk ? (isOver ? "oversold" : q.orderId) : "backorder"}</span>${q.attempts > 1 ? `<span class="retry">↻${q.attempts - 1}</span>` : ""}`;
    if (isOver) over++; else if (isOk) ok++; else waitN++;
    $("#m-ok").textContent = ok + over;
    $("#m-wait").textContent = waitN;
    $("#m-over").textContent = over;
    const slots = document.querySelectorAll("#rack .slot");
    slots.forEach((s, i) => s.classList.toggle("held", i < Math.min(10, ok + over)));
    shown++;
  }));
  if (runId !== state.run) return;
  $("#m-race").textContent = r.conflicts;

  if (r.oversold > 0) {
    const rack = $("#rack");
    const shown = Math.min(r.oversold, 4);
    for (let i = 0; i < shown; i++) rack.insertAdjacentHTML("beforeend", `<div class="slot ghost" title="Promised, but not on the shelf">${LAMP}</div>`);
    if (r.oversold > shown) rack.insertAdjacentHTML("beforeend", `<div class="slot ghost more">+${r.oversold - shown}</div>`);
    $("#rack-note").innerHTML = `Orders promised a lamp: <b>${r.allocated}</b>. Lamps on the shelf: <b>10</b>. The store's own count says <b>${r.reservedAfter}</b> reserved, because concurrent writes overwrote each other.`;
    verdict("bad", `${r.oversold} customers were promised lamps that don't exist`,
      `${r.allocated} orders were allocated from 10 lamps. Every request read "10 available" before anyone wrote, and nothing stopped a stale write. Somebody now has to email ${r.oversold} customers.`);
  } else {
    $("#rack-note").innerHTML = `<b>${r.reservedAfter}</b> reserved, <b>0</b> available. The count matches the ${r.allocated} allocated orders exactly.`;
    verdict("", "Ten lamps, ten orders, no one oversold", `${r.allocated} customers got a lamp and ${r.backordered} were backordered. ${plural(r.conflicts, "commit")} lost a race, re-read the stock and decided again: that's the version check at work. Switch it off and run it again.`);
  }
}

/* ---------- 2. The lost response ---------- */

function viewRetry() {
  $("#view").innerHTML = `
    <div class="seq">
      <div class="lane">Shop's checkout</div><div></div><div class="lane">Fulfillment API</div>
      <div class="msgs" id="msgs"><p class="how" style="text-align:center;padding:24px 0">Press "Place an order and lose the response".</p></div>
    </div>
    <div class="metrics" id="retry-metrics" hidden>
      <div class="metric"><b id="r-orders">0</b><span>orders created</span></div>
      <div class="metric"><b id="r-units">0</b><span>headphones reserved</span></div>
      <div class="metric"><b id="r-replay">no</b><span>retry replayed</span></div>
      <div class="metric"><b id="r-charge">1</b><span>times the customer asked</span></div>
    </div>
    <div id="problem"></div>`;
  how(`The retry carries an <code>Idempotency-Key</code> header. The API stores the key in the same commit as the order, so even twenty identical retries at once create one order; there's a test for exactly that.`);
}

function msg(dir, kind, left, right, extra = "") {
  const m = document.createElement("div");
  m.className = `msg ${dir} ${kind}`;
  m.innerHTML = `<div class="lbl"><span>${left}</span><em>${right}</em></div><div class="line"></div>${extra}`;
  $("#msgs").append(m);
  requestAnimationFrame(() => m.classList.add("in"));
  return m;
}

async function runRetry() {
  viewRetry();
  await resetLab();
  $("#msgs").innerHTML = "";
  const keysOn = state.settings.idempotency;
  const r = await call("LostResponse", "HDPH-WL-01", 1);
  const keyLabel = (k) => keysOn ? `Idempotency-Key: ${k}` : "no Idempotency-Key";

  msg("right", "req", "POST /v1/orders", keyLabel(r.key));
  await diagram.send("request", { ms: 650 });
  await diagram.send("response", { ms: 900, color: "var(--ok)", cut: 0.55 });
  diagram.lostAt(...diagram.pointOn("response", 0.55));
  msg("left", "lost", `201 Created ${r.first.id}`, "never arrives", `<span class="x">✕ timeout</span>`);
  await wait(700);

  msg("right", "req", "POST /v1/orders (retry)", keyLabel(r.retryKey));
  await diagram.send("request", { ms: 650 });
  if (r.replayed) {
    diagram.flash("store", "var(--evt)");
    await diagram.send("response", { ms: 650, color: "var(--evt)" });
    msg("left", "replay", `201 Created ${r.retry.id}`, "Idempotent-Replayed: true");
  } else {
    diagram.flash("store", "var(--bad)");
    await diagram.send("response", { ms: 650, color: "var(--bad)" });
    msg("left", "dup", `201 Created ${r.retry.id}`, "a second order");
  }

  $("#retry-metrics").hidden = false;
  $("#r-orders").textContent = r.ordersCreated;
  $("#r-units").textContent = r.reserved;
  $("#r-replay").textContent = r.replayed ? "yes" : "no";
  document.querySelectorAll("#retry-metrics .metric").forEach((m, i) => m.className = "metric " + (i < 2 ? (r.ordersCreated > 1 ? "bad" : "ok") : i === 2 ? (r.replayed ? "ok" : "bad") : ""));
  verdict(r.ordersCreated > 1 ? "bad" : "", r.ordersCreated > 1 ? "The customer gets two pairs of headphones" : "One order, however many retries",
    r.ordersCreated > 1
      ? `Without a key the API can't tell a retry from a new order, so it created ${r.first.id} and ${r.retry.id} and reserved ${r.reserved} units. One customer, one click, two shipments.`
      : `The retry came back as ${r.retry.id}, the order created the first time, marked <code>Idempotent-Replayed: true</code>. Nothing new was reserved.`);
}

async function runReuse() {
  if (!$("#msgs") || !$("#msgs").children.length || !$("#msgs .msg")) await runRetry();
  const r = await call("ReuseKey");
  await diagram.send("request", { ms: 600 });
  if (r.ok) {
    await diagram.send("response", { ms: 600, color: "var(--bad)" });
    $("#problem").innerHTML = `<pre class="problem">201 Created ${esc(r.order.id)}\n<span class="n">// With keys switched off, a reused key means nothing: another order.</span></pre>`;
    return;
  }
  diagram.flash("api", "var(--bad)");
  await diagram.send([[262, 62], [72, 62]], { ms: 500, color: "var(--bad)" });
  const p = r.problem;
  $("#problem").innerHTML = `<h3>The API's answer</h3><pre class="problem">HTTP/1.1 ${p.status} Unprocessable Entity
Content-Type: application/problem+json

{
  <span class="k">"type"</span>: <span class="s">".../errors.md#${esc(p.type)}"</span>,
  <span class="k">"title"</span>: <span class="s">"${esc(p.title)}"</span>,
  <span class="k">"status"</span>: <span class="n">${p.status}</span>,
  <span class="k">"detail"</span>: <span class="s">"${esc(p.detail)}"</span>
}</pre>`;
}

/* ---------- 3. The crash ---------- */

const NEXT = { Allocated: "pick", Picking: "pack", Packed: "ship" };

function viewCrash() {
  $("#view").innerHTML = `
    <div class="crash">
      <div class="pane" id="p-order"><h4>The order, in the database</h4></div>
      <div class="pane" id="p-outbox"><h4>Outbox</h4></div>
      <div class="pane" id="p-shop"><h4>The shop's copy, from webhooks</h4></div>
    </div>`;
  how(`The outbox is just rows written by the same commit as the order. That's the whole trick: there's no moment where the order is saved but its event isn't.`);
  return ensureCrashOrder();
}

async function ensureCrashOrder() {
  const snap = state.snap;
  let order = snap.orders.find((o) => o.lines[0].sku === "MUG-CER-12" && !["Shipped", "Cancelled"].includes(o.status));
  if (!order) {
    const r = await call("Place", "MUG-CER-12", 1);
    await diagram.send("request", { ms: 500 });
    if (state.settings.outbox) { await diagram.send("commitEvent", { ms: 300, color: "var(--evt)" }); await diagram.send("dispatch", { ms: 600, color: "var(--evt)" }); }
    else await diagram.send("direct", { ms: 700, color: "var(--evt)" });
    order = r.order;
  }
  state.crashOrder = order.id;
  paintCrash();
}

function paintCrash() {
  const snap = state.snap;
  const order = snap.orders.find((o) => o.id === state.crashOrder);
  if (!order) return;
  const shopSeen = snap.receiver.inbox.find((h) => h.orderId === order.id);
  const deliveries = snap.deliveries.filter((d) => snap.events.find((e) => e.id === d.eventId)?.orderId === order.id);
  $("#p-order").innerHTML = `<h4>The order, in the database</h4><div class="big">${lower(order.status)}</div><div class="mono">${order.id}, version ${order.version}</div>`;
  $("#p-order").classList.toggle("dead", false);
  $("#p-outbox").innerHTML = `<h4>Outbox</h4>` + (snap.settings.outbox
    ? (deliveries.length ? deliveries.slice(0, 4).map((d) => {
        const e = snap.events.find((x) => x.id === d.eventId);
        const cls = d.state === "Delivered" ? "done" : d.state === "Dead" ? "dead" : "";
        return `<div class="env ${cls}">✉ ${esc(e?.type)} <span style="margin-left:auto">${d.state === "Delivered" ? "sent" : lower(d.state)}</span></div>`;
      }).join("") : `<p class="how">Empty.</p>`)
    : `<p class="how">No outbox. The code saves the order, then posts the webhook straight away, and remembers nothing in between.</p>`);
  $("#p-outbox").classList.toggle("dead", false);
  const inSync = shopSeen && lower(shopSeen.status) === lower(order.status);
  $("#p-shop").innerHTML = `<h4>The shop's copy, from webhooks</h4><div class="big">${shopSeen ? lower(shopSeen.status) : "nothing yet"}</div>
    <span class="sync ${inSync ? "yes" : "no"}">${inSync ? "in sync" : "out of sync"}</span>`;
  const next = NEXT[order.status];
  const btn = document.querySelector('#chapter [data-a="0"]');
  if (btn) { btn.textContent = next ? `${next[0].toUpperCase() + next.slice(1)} it, then crash` : "Start a new order"; }
  const restart = document.querySelector('#chapter [data-a="1"]');
  if (restart) restart.hidden = !snap.crashed && snap.settings.outbox;
}

async function runCrash() {
  const snap = state.snap;
  const order = snap.orders.find((o) => o.id === state.crashOrder);
  if (snap.crashed) { verdict("wait", "The process is still down", "Restart it first."); return; }
  if (!order || !NEXT[order.status]) { await resetLab(); state.crashOrder = null; await ensureCrashOrder(); return; }
  const action = NEXT[order.status];
  await diagram.send("request", { ms: 600 });
  const r = await call("CrashAfter", order.id, action);
  if (state.settings.outbox) {
    await diagram.send("commitEvent", { ms: 380, color: "var(--evt)" });
    diagram.flash("engine", "var(--bad)");
    diagram.flash("dispatcher", "var(--bad)");
    verdict("wait", "Crashed, but nothing is lost", `The order is now ${lower(r.order.status)}, and its event is sitting in the outbox, written by the same commit. The shop still thinks it's ${lower(state.snap.receiver.inbox.find((h) => h.orderId === order.id)?.status ?? "unknown")}. Restart the process.`);
  } else {
    await diagram.send("direct", { ms: 900, color: "var(--evt)", cut: 0.35 });
    diagram.lostAt(...diagram.pointOn("direct", 0.35));
    diagram.flash("engine", "var(--bad)");
    verdict("bad", "The event is gone for good", `The order is ${lower(r.order.status)} in the database, but the process died before posting the webhook. Nothing remembers that it was owed, so the shop will believe the old status until someone notices.`);
  }
  paintCrash();
  if (state.settings.outbox) { $("#p-order").classList.add("dead"); $("#p-outbox").classList.add("dead"); }
}

async function runRestart() {
  const pendingBefore = state.snap.stats.pending;
  const r = await call("Restart");
  if (state.settings.outbox && r.attempts.length) {
    for (const a of r.attempts) await diagram.send("dispatch", { ms: 650, color: a.ok ? "var(--evt)" : "var(--bad)" });
    diagram.flash("receiver", "var(--ok)");
  }
  paintCrash();
  if (state.settings.outbox) verdict("", "Back in sync", pendingBefore ? `The new dispatcher found ${plural(pendingBefore, "pending delivery", "pending deliveries")} in the outbox and sent ${pendingBefore === 1 ? "it" : "them"}, signed. The shop's copy matches the database again.` : "Nothing was waiting.");
  else verdict("bad", "Restarted, still out of sync", "There was nothing to recover: the event only ever existed in memory. Switch the outbox on and try the same crash.");
}

/* ---------- 4. The receiver is down ---------- */

function viewFlaky() {
  $("#view").innerHTML = `
    <div class="toolbar"><label>The receiver
      <select id="fail"><option value="2">fails the next 2 requests</option><option value="4" selected>fails the next 4 requests</option><option value="-1">stays down</option></select></label></div>
    <div class="timeline"><h3>Delivery attempts, in simulated seconds</h3><svg id="tl" viewBox="0 0 900 150" preserveAspectRatio="none"></svg><p class="how" id="tl-note">Press "Send an event".</p></div>
    <h3>What the receiver accepted</h3><div class="inbox" id="inbox"><p class="how">Nothing yet.</p></div>`;
  how(`Backoff doubles from 1 s with ±15% jitter, up to 6 attempts, then the delivery is marked dead for someone to look at. Simulated time runs at about four seconds per real second.`);
  drawTimeline([]);
}

function drawTimeline(attempts, t0) {
  const svg = $("#tl");
  if (!svg) return;
  const span = Math.max(20, ...attempts.map((a) => (Date.parse(a.at) - t0) / 1000 + 3));
  const x = (s) => 30 + (s / span) * 840;
  let h = `<line class="axis" x1="30" y1="96" x2="870" y2="96"/>`;
  const step = span > 40 ? 10 : 5;
  for (let s = 0; s <= span; s += step) h += `<line class="axis" x1="${x(s)}" y1="92" x2="${x(s)}" y2="100"/><text class="tick" x="${x(s)}" y="118" text-anchor="middle">${s}s</text>`;
  attempts.forEach((a, i) => {
    const s = (Date.parse(a.at) - t0) / 1000;
    if (i > 0) {
      const p = (Date.parse(attempts[i - 1].at) - t0) / 1000;
      h += `<path d="M${x(p)},84 Q${(x(p) + x(s)) / 2},${44} ${x(s)},84" fill="none" stroke="var(--line-2)" stroke-dasharray="3 3"/>`;
      h += `<text class="gap" x="${(x(p) + x(s)) / 2}" y="56" text-anchor="middle">+${(s - p).toFixed(1)}s</text>`;
    }
    h += `<circle cx="${x(s)}" cy="96" r="8" fill="${a.ok ? "var(--ok)" : "var(--bad)"}"/><text class="tick" x="${x(s)}" y="140" text-anchor="middle">#${a.attempt}</text>`;
  });
  svg.innerHTML = h;
}

async function runFlaky() {
  viewFlaky();
  const fail = +$("#fail").value;
  $("#fail").value = String(fail);
  await resetLab({ outbox: true });
  await call("SetReceiver", fail >= 0, Math.max(0, fail));
  const placed = await call("Place", "TEE-ORG-M", 1);
  await diagram.send("request", { ms: 500 });
  await diagram.send("commitEvent", { ms: 300, color: "var(--evt)" });

  const runId = state.run;
  let attempts = [...state.snap.attempts].reverse().filter((a) => a.orderId === placed.order.id);
  const t0 = attempts.length ? Date.parse(attempts[0].at) : Date.parse(state.snap.clock);
  const show = async (list) => {
    for (const a of list) {
      if (a.ok) { await diagram.send("dispatch", { ms: 520, color: "var(--evt)" }); diagram.flash("receiver", "var(--ok)"); }
      else { await diagram.send("dispatch", { ms: 520, color: "var(--evt)", cut: 0.96 }); diagram.flash("receiver", "var(--bad)"); await diagram.send("failBack", { ms: 300, color: "var(--bad)", r: 3.5 }); }
    }
  };
  await show(attempts);
  drawTimeline(attempts, t0);
  for (let i = 0; i < 90 && runId === state.run; i++) {
    const last = attempts.at(-1);
    if (last && (last.ok || last.dead)) break;
    const r = await call("Tick", 1);
    const mine = r.attempts.filter((a) => a.orderId === placed.order.id);
    if (mine.length) { attempts = attempts.concat(mine); await show(mine); drawTimeline(attempts, t0); }
    else await wait(220);
    const next = attempts.at(-1);
    $("#tl-note").textContent = next?.nextAt ? `Pending: next attempt at +${((Date.parse(next.nextAt) - t0) / 1000).toFixed(1)} s.` : "";
  }
  const last = attempts.at(-1);
  const inbox = state.snap.receiver.inbox;
  $("#inbox").innerHTML = inbox.length ? inbox.map((h) => `<div class="hook"><span>${esc(h.type)}</span><span class="t">${esc(h.orderId)}, ${esc(h.eventId.slice(0, 16))}…</span><span class="${h.signatureOk ? "sig" : "dup"}">${h.signatureOk ? "signature ✓" : "bad signature"}</span></div>`).join("") : `<p class="how">Nothing yet.</p>`;
  if (last?.ok) {
    $("#tl-note").textContent = `Delivered on attempt ${last.attempt}. Each wait roughly doubled.`;
    verdict("", `Delivered on attempt ${last.attempt}`, `The receiver turned away ${plural(last.attempt - 1, "attempt")}; the dispatcher backed off each time and kept the event in the outbox until it got through. The receiver checked the HMAC signature on the exact body.`);
  } else if (last?.dead) {
    $("#tl-note").textContent = `Dead after ${last.attempt} attempts.`;
    verdict("wait", "Marked dead after 6 attempts", "The receiver never came back, so the delivery stopped retrying and is listed as dead, with its last error, for an operator to replay. It isn't silently dropped.");
  }
}

/* ---------- 5. Run the floor ---------- */

const COLS = ["Allocated", "Backordered", "Picking", "Packed", "Shipped", "Cancelled"];
const ALLOWED = { Allocated: ["pick", "cancel"], Picking: ["pack", "cancel"], Packed: ["ship", "cancel"], Backordered: ["cancel"], Shipped: [], Cancelled: [] };
const TOO_EARLY = { Allocated: "ship", Picking: "ship", Backordered: "pick" };

async function viewBoard() {
  const skus = state.snap.inventory;
  $("#view").innerHTML = `
    <div class="toolbar">
      <select id="b-sku">${skus.map((i) => `<option value="${i.sku}">${esc(i.name)}</option>`).join("")}</select>
      <input id="b-qty" type="number" min="1" max="1000" value="2" aria-label="Quantity">
      <button class="btn" id="b-place">Place order</button>
      <button class="btn ghost" id="b-restock">Receive 10 of this SKU</button>
    </div>
    <div class="stock" id="stock"></div>
    <div class="board" id="board"></div>`;
  how(`Every button here is a real call on the engine: invalid moves come back as the same 409 and 412 problem details the HTTP API returns.`);
  $("#b-place").addEventListener("click", () => busy(async () => {
    await diagram.send("request", { ms: 450 });
    const r = await call("Place", $("#b-sku").value, +$("#b-qty").value || 1);
    if (!r.ok) showProblem(r.problem);
    paintBoard(r.order?.id);
  }));
  $("#b-restock").addEventListener("click", () => busy(async () => {
    await diagram.send("request", { ms: 450, color: "var(--ok)" });
    const r = await call("Restock", $("#b-sku").value, 10);
    if (!r.ok) showProblem(r.problem);
    paintBoard();
  }));
  if (!state.snap.orders.length) {
    for (const [sku, q] of [["MUG-CER-12", 2], ["KB-MECH-TKL", 20], ["HDPH-WL-01", 1]]) await call("Place", sku, q);
  }
  paintBoard();
}

function paintBoard(highlight) {
  const snap = state.snap;
  $("#stock").innerHTML = snap.inventory.slice(0, 8).map((i) => {
    const total = Math.max(1, i.onHand);
    return `<div class="sku"><b>${esc(i.sku)}</b>${i.available} available, ${i.reserved} reserved<div class="bar2"><i style="width:${(i.reserved / total) * 100}%;background:var(--wait)"></i><i style="width:${(i.available / total) * 100}%;background:var(--ok)"></i></div></div>`;
  }).join("");
  $("#board").innerHTML = COLS.map((c) => {
    const orders = snap.orders.filter((o) => o.status === c);
    return `<div class="col"><h4>${c}<span>${orders.length}</span></h4>${orders.map((o) => card(o, o.id === highlight)).join("")}</div>`;
  }).join("");
  document.querySelectorAll("#board [data-act]").forEach((b) => b.addEventListener("click", () => busy(async () => {
    const [id, action, ifMatch] = [b.dataset.id, b.dataset.act, +b.dataset.v];
    await diagram.send("request", { ms: 420 });
    const r = await call("Act", id, action, ifMatch);
    if (!r.ok) { diagram.flash("api", "var(--bad)"); showProblem(r.problem); }
    else await diagram.send("response", { ms: 420, color: "var(--ok)" });
    paintBoard(r.ok ? id : null);
  })));
}

function card(o, moved) {
  const acts = ALLOWED[o.status].map((a) => `<button data-id="${o.id}" data-act="${a}" data-v="${o.version}">${a}</button>`);
  if (TOO_EARLY[o.status]) acts.push(`<button class="stale" data-id="${o.id}" data-act="${TOO_EARLY[o.status]}" data-v="${o.version}" title="Not allowed yet: see what the API says">${TOO_EARLY[o.status]}?</button>`);
  if (ALLOWED[o.status].length) acts.push(`<button class="stale" data-id="${o.id}" data-act="${ALLOWED[o.status][0]}" data-v="${o.version - 1}" title="Act with an out-of-date ETag (If-Match: &quot;${o.version - 1}&quot;)">stale ${ALLOWED[o.status][0]}</button>`);
  return `<div class="card ${moved ? "moved" : ""}"><div class="id">${o.id}<em>v${o.version}</em></div>
    <div class="ln">${o.lines.map((l) => `${l.quantity} × ${esc(l.sku)}`).join("<br>")}</div>
    ${acts.length ? `<div class="acts">${acts.join("")}</div>` : ""}</div>`;
}

let toastTimer = 0;
function showProblem(p) {
  document.querySelector(".toast")?.remove();
  const box = document.createElement("pre");
  box.className = "problem toast";
  box.innerHTML = `HTTP/1.1 ${p.status} ${esc(p.title)}
Content-Type: application/problem+json

{ <span class="k">"type"</span>: <span class="s">"…#${esc(p.type)}"</span>,
  <span class="k">"status"</span>: <span class="n">${p.status}</span>,
  <span class="k">"detail"</span>: <span class="s">"${esc(p.detail)}"</span> }`;
  document.body.append(box);
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => box.remove(), 6500);
}

/* ---------- Start ---------- */

document.querySelectorAll("#chapters button").forEach((b) => b.addEventListener("click", () => select(b.dataset.ch)));
addEventListener("keydown", (e) => {
  if (e.target.closest("input, select, textarea")) return;
  const n = +e.key;
  if (n >= 1 && n <= 5) select(Object.keys(CHAPTERS)[n - 1]);
});

(async () => {
  try {
    engine = await connect();
    const badge = $("#engine");
    badge.classList.add("ready");
    badge.lastElementChild.textContent = engine.kind;
    $("#boot").classList.add("gone");
    const fromHash = location.hash.slice(1);
    await select(CHAPTERS[fromHash] ? fromHash : "race");
  } catch (e) {
    console.error(e);
    $("#engine").classList.add("failed");
    $("#engine").lastElementChild.textContent = "Engine didn't start";
    $("#boot-sub").textContent = "Your browser couldn't start the WebAssembly engine. Try a current Chrome, Edge, Firefox or Safari; the code and tests are on GitHub either way.";
  }
})();
