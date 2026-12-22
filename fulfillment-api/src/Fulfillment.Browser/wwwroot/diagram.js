// The system diagram: nodes, wires, and packets that travel along them. Packets run under the nodes, so
// a request disappears into the API and comes out the other side, the way a request does.

const NS = "http://www.w3.org/2000/svg";
const W = 1060, H = 240, NW = 132, NH = 54;
const reduced = matchMedia("(prefers-reduced-motion: reduce)").matches;

const NODES = {
  clients: { x: 72, y: 62, t: "Clients", s: "HTTP" },
  api: { x: 262, y: 62, t: "API", s: "ASP.NET Core" },
  engine: { x: 452, y: 62, t: "Engine", s: "C# order rules" },
  store: { x: 652, y: 62, t: "Store", s: "versioned rows" },
  outbox: { x: 652, y: 188, t: "Outbox", s: "same commit" },
  dispatcher: { x: 832, y: 188, t: "Dispatcher", s: "retries, backoff" },
  receiver: { x: 996, y: 188, t: "Receiver", s: "client webhook" },
};

const P = (n) => [NODES[n].x, NODES[n].y];
export const ROUTES = {
  request: [P("clients"), P("api"), P("engine"), P("store")],
  response: [P("store"), P("engine"), P("api"), P("clients")],
  retry: [P("store"), [552, 30], P("engine"), [552, 94], P("store")],
  commitEvent: [P("store"), P("outbox")],
  dispatch: [P("outbox"), P("dispatcher"), P("receiver")],
  failBack: [P("receiver"), P("dispatcher")],
  direct: [P("engine"), [452, 132], [996, 132], P("receiver")],
};

const el = (name, attrs = {}, parent) => {
  const e = document.createElementNS(NS, name);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
  parent?.append(e);
  return e;
};
const pathOf = (pts) => "M" + pts.map((p) => p.join(",")).join("L");

export function createDiagram(host) {
  const svg = el("svg", { viewBox: `0 0 ${W} ${H}`, role: "img", "aria-label": "Clients send requests to the API, which runs the engine against the store; events go through the outbox and dispatcher to the client's webhook receiver." }, host);
  const wires = el("g", {}, svg);
  const packets = el("g", {}, svg);
  const nodes = el("g", {}, svg);
  const fx = el("g", {}, svg);

  const wire = (name, cls = "wire") => el("path", { d: pathOf(ROUTES[name]), class: cls }, wires);
  wire("request");
  wire("commitEvent");
  wire("dispatch");
  const directWire = wire("direct", "wire dash off");
  const outboxWires = [wires.children[1], wires.children[2]];

  const tags = [["commit", 664, 128, "same commit as the order"], ["direct", 700, 124, ""]];
  for (const [, x, y, text] of tags) el("text", { x, y, class: "tag" }, wires).textContent = text;

  const handles = {};
  for (const [key, n] of Object.entries(NODES)) {
    const g = el("g", { class: "node", transform: `translate(${n.x - NW / 2},${n.y - NH / 2})` }, nodes);
    el("rect", { width: NW, height: NH, rx: 10 }, g);
    if (key === "clients") {
      const crowd = el("g", { class: "crowd" }, g);
      for (let i = 0; i < 12; i++) el("circle", { cx: 14 + (i % 4) * 8, cy: 17 + Math.floor(i / 4) * 9, r: 2.6 }, crowd);
      el("text", { x: 52, y: 25, class: "t" }, g).textContent = n.t;
      el("text", { x: 52, y: 40, class: "s" }, g).textContent = n.s;
    } else {
      el("text", { x: 14, y: 24, class: "t" }, g).textContent = n.t;
      el("text", { x: 14, y: 40, class: "s" }, g).textContent = n.s;
    }
    const badge = el("text", { x: NW / 2, y: key === "outbox" || key === "dispatcher" || key === "receiver" ? NH + 16 : -9, "text-anchor": "middle", class: "badge" }, g);
    handles[key] = { g, badge, n };
  }

  /* ---------- Packets ---------- */
  const live = new Set();
  let raf = 0;
  function frame(now) {
    for (const p of live) {
      const t = Math.min(1, (now - p.t0) / p.ms);
      const e = t < 0 ? 0 : p.ease(t);
      const d = e * p.len;
      let i = 0;
      while (i < p.segs.length - 1 && p.segs[i].end < d) i++;
      const s = p.segs[i];
      const k = s.len ? (d - s.start) / s.len : 0;
      p.c.setAttribute("cx", s.a[0] + (s.b[0] - s.a[0]) * k);
      p.c.setAttribute("cy", s.a[1] + (s.b[1] - s.a[1]) * k);
      if (t >= 1) { live.delete(p); if (p.keep) p.done(p.c); else { p.c.remove(); p.done(); } }
    }
    raf = live.size ? requestAnimationFrame(frame) : 0;
  }

  /** Sends a packet along a route. Resolves when it arrives. */
  function send(route, { color = "var(--req)", ms = 700, delay = 0, r = 5, keep = false, cut = 1 } = {}) {
    let pts = typeof route === "string" ? ROUTES[route] : route;
    const segs = [];
    let len = 0;
    for (let i = 0; i < pts.length - 1; i++) {
      const a = pts[i], b = pts[i + 1], l = Math.hypot(b[0] - a[0], b[1] - a[1]);
      segs.push({ a, b, len: l, start: len, end: len + l });
      len += l;
    }
    len *= cut; // a packet can stop part-way, as a lost one does
    if (reduced) return Promise.resolve();
    return new Promise((done) => {
      const c = el("circle", { r, fill: color, cx: pts[0][0], cy: pts[0][1], opacity: 0.95 }, packets);
      live.add({ c, segs, len, t0: performance.now() + delay, ms: ms * cut, ease: (t) => t * t * (3 - 2 * t), done, keep });
      if (!raf) raf = requestAnimationFrame(frame);
    });
  }

  /** A ring that expands and fades at a node: a commit refused, a delivery failed, an arrival. */
  function flash(node, color = "var(--bad)") {
    if (reduced) return;
    const { n } = handles[node];
    const ring = el("rect", { x: n.x - NW / 2, y: n.y - NH / 2, width: NW, height: NH, rx: 10, class: "flash", stroke: color }, fx);
    ring.animate([{ opacity: 0.9, transform: "scale(1)" }, { opacity: 0, transform: "scale(1.12)" }], { duration: 520, easing: "ease-out" }).onfinish = () => ring.remove();
    ring.style.transformOrigin = `${n.x}px ${n.y}px`;
    ring.style.transformBox = "view-box";
  }

  /** Drops a "lost" mark where a packet vanished. */
  function lostAt(x, y) {
    const t = el("text", { x, y: y - 10, "text-anchor": "middle", class: "badge", fill: "var(--bad)" }, fx);
    t.textContent = "lost";
    t.animate([{ opacity: 1 }, { opacity: 1, offset: 0.7 }, { opacity: 0 }], { duration: 1800 }).onfinish = () => t.remove();
  }

  return {
    send, flash, lostAt,
    pointOn(route, f) {
      const pts = ROUTES[route];
      let total = 0;
      const lens = pts.slice(1).map((b, i) => { const l = Math.hypot(b[0] - pts[i][0], b[1] - pts[i][1]); total += l; return l; });
      let d = total * f;
      for (let i = 0; i < lens.length; i++) {
        if (d <= lens[i]) { const k = d / lens[i]; return [pts[i][0] + (pts[i + 1][0] - pts[i][0]) * k, pts[i][1] + (pts[i + 1][1] - pts[i][1]) * k]; }
        d -= lens[i];
      }
      return pts.at(-1);
    },
    badge(node, text, color = "var(--muted)") { const b = handles[node].badge; b.textContent = text; b.setAttribute("fill", color); },
    down(nodesDown) { for (const [k, h] of Object.entries(handles)) h.g.classList.toggle("down", nodesDown.includes(k)); },
    hot(list) { for (const [k, h] of Object.entries(handles)) h.g.classList.toggle("hot", list.includes(k)); },
    /** With the outbox off, events go straight from the engine to the receiver. */
    outbox(on) {
      for (const w of outboxWires) w.classList.toggle("off", !on);
      directWire.classList.toggle("off", on);
      handles.outbox.g.style.opacity = on ? 1 : 0.35;
      handles.dispatcher.g.style.opacity = on ? 1 : 0.35;
    },
    clear() { for (const p of [...live]) { p.c.remove(); live.delete(p); p.done(); } },
  };
}
