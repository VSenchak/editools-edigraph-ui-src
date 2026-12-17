// Edigraph UI. Draws the dependency map from /api/graph and refreshes it through /api/refresh.
// The drawing code below (layout, routing, tracing) is plain SVG generation; all data comes from the server.

let PKG = {}, GROUPS = {}, GROUP_OF = {}, GROUP_ORDER = [], DEPS = {}, VIEWS = {}, LATEST = {}, PIDX = [];
const GORD = g => GROUP_ORDER.indexOf(g) < 0 ? GROUP_ORDER.length : GROUP_ORDER.indexOf(g);
const GAPI = k => GROUP_ORDER.indexOf(GROUP_OF[k]);

/** Small text next to a version row: fixed per package, or chosen by what that version depends on. */
function rowNote(p, v) {
  const m = PKG[p];
  if (m.rowNote) return m.rowNote;
  for (const [dep] of DEPS[p + '@' + v] || []) if (m.rowNoteByDependency?.[dep]) return m.rowNoteByDependency[dep];
  return '';
}

/** Package cards flagged "showUsers" get a line that says who uses them, computed from the services on screen. */
function prepareNotes(apis) {
  for (const m of Object.values(PKG)) {
    if (!m.showUsers) { m.note = m.baseNote.length ? m.baseNote : null; continue; }
    const users = apis.filter(a => a.refs.some(r => r.pkg === m.key)).map(a => a.title);
    const line = users.length === 1 ? 'Only ' + users[0] + ' uses it' : users.length ? 'Used by ' + users.length + ' services' : '';
    m.note = [...m.baseNote, ...(line ? [line] : [])];
  }
}

function statusOf(pkg, ver) {
  const l = LATEST[pkg]; if (!l) return 'bad';
  if (ver === l) return 'ok';
  const [a, b, c] = ver.split('.').map(Number), [x, y, z] = l.split('.').map(Number);
  if (a !== x) return 'bad';
  if (b !== y) return y - b === 1 ? 'warn' : 'bad';
  return z - c <= 2 ? 'warn' : 'bad';
}
const cmp = (a, b) => { const x = a.split('.').map(Number), y = b.split('.').map(Number);
  for (let i = 0; i < 3; i++) if (x[i] !== y[i]) return x[i] - y[i]; return 0; };

// ---------- graph ----------
function buildGraph(apis) {
  const used = {}, edges = [], seen = new Set();
  const walk = (pkg, ver) => {
    const k = pkg + '@' + ver; (used[pkg] ??= new Set()).add(ver);
    if (seen.has(k)) return; seen.add(k);
    for (const [p, v] of DEPS[k] || []) { edges.push({ from: pkg + '|' + ver, to: p + '|' + v, tone: PKG[p].tone, legacy: !!PKG[p].legacy }); walk(p, v); }
  };
  for (const a of apis) for (const ref of a.refs) {
    edges.push({ from: a.key + '|' + ref.pkg, to: ref.pkg + '|' + ref.ver, tone: PKG[ref.pkg].tone, legacy: !!PKG[ref.pkg].legacy });
    walk(ref.pkg, ref.ver);
  }
  return { used, edges };
}

const COLW = [256, 236, 236, 236], GAPX = 170, MX = 16, TOP = 44, ROWH = 24;
const colX = [MX]; for (let i = 1; i < 4; i++) colX[i] = colX[i - 1] + COLW[i - 1] + GAPX;
const WIDTH = colX[3] + COLW[3] + MX;

function layout(apis, g) {
  const cards = [], rowPos = {}, outgoing = new Set(g.edges.map(e => e.from));
  // APIs
  let y = TOP + 20, pg = null;
  for (const a of apis) {
    if (pg !== null && GROUP_OF[a.key] !== pg) y += 44;
    pg = GROUP_OF[a.key];
    const head = a.dirty ? 80 : 66;
    const order = ['val', 'conv', 'spec', 'av', 'client', 'parser', 'core'];
    const refs = [...a.refs].sort((p, q) => order.indexOf(p.pkg) - order.indexOf(q.pkg));
    const c = { key: a.key, kind: 'api', col: 0, group: GROUP_OF[a.key], x: colX[0], y, w: COLW[0], head, api: a,
      rows: refs.map(ref => ({ id: a.key + '|' + ref.pkg, label: PKG[ref.pkg].title, ver: ref.ver, tip: PKG[ref.pkg].id + ' ' + ref.ver + '\nReferenced by: ' + ref.projects.join(', '), out: true, tone: PKG[ref.pkg].tone })) };
    c.h = head + c.rows.length * ROWH + 8;
    cards.push(c); y += c.h + 24;
    c.rows.forEach((row, i) => rowPos[row.id] = { x: c.x, y: c.y + head + i * ROWH + ROWH / 2, card: c });
  }
  // packages without dependencies go to the last column
  const colOf = {};
  for (const p of Object.keys(g.used)) colOf[p] = g.edges.some(e => e.from.startsWith(p + '|')) ? PKG[p].col : 3;
  // packages, column by column, placed near the rows that point at them
  for (let col = 1; col <= 3; col++) {
    const pcs = Object.keys(g.used).filter(p => colOf[p] === col).map(p => {
      const meta = PKG[p], vers = [...g.used[p]].sort((a, b) => cmp(b, a));
      const c = { key: p, kind: 'pkg', col, group: meta.group, x: colX[col], w: COLW[col], head: 50, meta,
        rows: vers.map(v => ({ id: p + '|' + v, ver: v, note: rowNote(p, v), tip: meta.id + ' ' + v, out: outgoing.has(p + '|' + v) })) };
      c.h = c.head + c.rows.length * ROWH + 8 + (meta.note ? meta.note.length * 14 + 6 : 0);
      const ins = g.edges.filter(e => e.to.startsWith(p + '|')).map(e => rowPos[e.from].y);
      c.want = ins.reduce((s, v) => s + v, 0) / ins.length - c.h / 2;
      return c;
    }).sort((a, b) => GORD(a.group) - GORD(b.group) || a.want - b.want);
    let bottom = TOP - (col === 1 ? 56 : 40), prev;
    for (const c of pcs) {
      const sp = col === 1 ? 56 : 40, gap = c.group !== prev ? 76 : sp;
      c.y = Math.max(c.want, bottom + gap, TOP + 20); prev = c.group;
      bottom = c.y + c.h; cards.push(c);
      c.rows.forEach((row, i) => rowPos[row.id] = { x: c.x, y: c.y + c.head + i * ROWH + ROWH / 2, card: c });
    }
  }
  // corridors for edges that skip a column: edges heading to the same package row share ONE lane (a bundle)
  const lanes = {}, bundles = {};
  for (const e of g.edges) {
    const a = rowPos[e.from], b = rowPos[e.to];
    e.via = [];
    for (let col = a.card.col + 1; col < b.card.col; col++) {
      const bk = e.to + '@' + col;
      const t = (colX[col] + COLW[col] / 2 - (a.card.x + a.card.w)) / (b.card.x - (a.card.x + a.card.w));
      const bd = (bundles[bk] ??= { col, edges: [], a, b, want: 0 });
      bd.edges.push(e); bd.want += a.y + (b.y - a.y) * t;
    }
  }
  const blist = Object.values(bundles).sort((p, q) => p.b.y - q.b.y);
  for (const bd of blist) {
    const col = bd.col; bd.want /= bd.edges.length;
    const cs = cards.filter(c => c.col === col).sort((p, q) => p.y - q.y);
    if (!cs.length) { bd.free = true; continue; }
    const gaps = [];
    gaps.push([Math.max(cs[0].y - 120, TOP + 4), cs[0].y]);
    for (let i = 1; i < cs.length; i++) gaps.push([cs[i - 1].y + cs[i - 1].h, cs[i].y]);
    gaps.push([cs[cs.length - 1].y + cs[cs.length - 1].h, cs[cs.length - 1].y + cs[cs.length - 1].h + 160]);
    let best = -1, dist = Infinity;
    const cap = gp => Math.max(1, Math.floor((gp[1] - gp[0] - 8) / 12) + 1);
    gaps.forEach((gp, i) => { if (gp[1] - gp[0] < 14) return; if ((lanes[col + ':' + i]?.list.length || 0) >= cap(gp)) return; const d = bd.want < gp[0] ? gp[0] - bd.want : bd.want > gp[1] ? bd.want - gp[1] : 0; if (d < dist) { dist = d; best = i; } });
    if (best < 0) gaps.forEach((gp, i) => { const d = Math.abs((gp[0] + gp[1]) / 2 - bd.want); if (d < dist) { dist = d; best = i; } });
    const lk = col + ':' + best; (lanes[lk] ??= { gap: gaps[best], col, list: [] }).list.push(bd);
    bd.edges.forEach(e => e.via.push(lk));
  }
  for (const bd of blist) if (bd.free) bd.edges.forEach(e => (e.laneY ??= {})[bd.col] = bd.want);
  for (const lane of Object.values(lanes)) {
    lane.list.sort((p, q) => p.want - q.want || p.b.y - q.b.y);
    const n = lane.list.length, step = Math.min(14, (lane.gap[1] - lane.gap[0] - 8) / Math.max(1, n - 1));
    const mid = (lane.gap[0] + lane.gap[1]) / 2;
    lane.list.forEach((bd, i) => { const y = mid + (i - (n - 1) / 2) * step; bd.edges.forEach(e => (e.laneY ??= {})[lane.col] = y); });
  }
  const groups = [];
  for (let col = 0; col < 4; col++) for (const gk of Object.keys(GROUPS)) {
    const label = col === 0 ? GROUPS[gk].api : GROUPS[gk].pkg; if (!label) continue;
    const cs = cards.filter(c => c.col === col && c.group === gk); if (!cs.length) continue;
    const y0 = Math.min(...cs.map(c => c.y)), y1 = Math.max(...cs.map(c => c.y + c.h));
    groups.push({ key: gk, x: colX[col] - 8, y: y0 - 30, w: COLW[col] + 16, h: y1 - y0 + 38, label: label.toUpperCase() });
  }
  const height = Math.max(...cards.map(c => c.y + c.h), ...g.edges.flatMap(e => Object.values(e.laneY || {}))) + 24;
  return { cards, rowPos, height, groups };
}

function curve(x1, y1, x2, y2) { const dx = Math.max(24, (x2 - x1) / 2); return ` C${x1 + dx},${y1} ${x2 - dx},${y2} ${x2},${y2}`; }
// Orthogonal routing: every package owns one vertical "trunk" x position inside each column gap, so edges
// of the same colour merge into a bundle and cross other colours only at right angles.
function rounded(pts, r = 7) {
  const P = pts.filter((p, i) => i === 0 || p[0] !== pts[i - 1][0] || p[1] !== pts[i - 1][1]);
  let d = 'M' + P[0][0] + ',' + P[0][1];
  for (let i = 1; i < P.length - 1; i++) {
    const p0 = P[i - 1], p1 = P[i], p2 = P[i + 1];
    const l1 = Math.hypot(p1[0] - p0[0], p1[1] - p0[1]), l2 = Math.hypot(p2[0] - p1[0], p2[1] - p1[1]);
    const u = [(p1[0] - p0[0]) / l1, (p1[1] - p0[1]) / l1], v = [(p2[0] - p1[0]) / l2, (p2[1] - p1[1]) / l2];
    if (Math.abs(u[0] * v[1] - u[1] * v[0]) < 1e-6) { d += ' L' + p1[0] + ',' + p1[1]; continue; }
    const rr = Math.min(r, l1 / 2, l2 / 2);
    d += ' L' + (p1[0] - u[0] * rr) + ',' + (p1[1] - u[1] * rr) + ' Q' + p1[0] + ',' + p1[1] + ' ' + (p1[0] + v[0] * rr) + ',' + (p1[1] + v[1] * rr);
  }
  const z = P[P.length - 1]; return d + ' L' + z[0] + ',' + z[1];
}
function edgePath(e, L) {
  const a = L.rowPos[e.from], b = L.rowPos[e.to], k = Math.max(0, PIDX.indexOf(e.to.split('|')[0]));
  const pts = [[a.card.x + a.card.w, a.y]]; let y = a.y;
  for (let c = a.card.col + 1; c <= b.card.col; c++) {
    const xv = colX[c - 1] + COLW[c - 1] + 16 + k * 9, ny = c < b.card.col ? e.laneY[c] : b.y;
    pts.push([xv, y], [xv, ny]); y = ny;
    if (c < b.card.col) pts.push([colX[c] + COLW[c], ny]);
  }
  pts.push([b.card.x - 6, y]);
  return rounded(pts);
}

function esc(s) { return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;'); }

function render(view) {
  const apis = [...VIEWS[view]].sort((p, q) => GAPI(p.key) - GAPI(q.key));
  prepareNotes(apis);
  const g = buildGraph(apis), L = layout(apis, g);
  const svg = document.getElementById('map');
  svg.setAttribute('viewBox', `0 0 ${WIDTH} ${L.height}`);
  let s = `<defs><marker id="ah" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="8" markerHeight="8" markerUnits="userSpaceOnUse" orient="auto"><path d="M0,0 L8,4 L0,8 z" fill="context-stroke"/></marker></defs><text class="colhead" x="${colX[0]}" y="24">API REPOS</text>
    <text class="colhead" x="${colX[1]}" y="24">NUGET PACKAGES  →  WHAT THEY DEPEND ON</text>
    <text class="colhead" x="${colX[3]}" y="24">NO FURTHER DEPENDENCIES</text>`;
  s += '<g class="groups">';
  for (const gr of L.groups) s += `<rect class="grp grp-${gr.key}" x="${gr.x}" y="${gr.y}" width="${gr.w}" height="${gr.h}" rx="12"/><text class="grplabel grpt-${gr.key}" x="${gr.x + 12}" y="${gr.y + 17}">${esc(gr.label)}</text>`;
  s += '</g>';
  s += '<g class="edges">';
  g.edges.forEach((e, i) => { s += `<path class="edge pk-${e.to.split('|')[0]}${e.legacy ? ' legacy' : ''}" marker-end="url(#ah)" data-i="${i}" data-pk="${e.to.split('|')[0]}" d="${edgePath(e, L)}"/>`; });
  s += '</g>';
  for (const c of L.cards) {
    s += `<g class="card ${c.kind}" data-card="${c.key}" tabindex="0" transform="translate(${c.x},${c.y})">`;
    s += `<rect class="cardbg" width="${c.w}" height="${c.h}" rx="8"/>`;
    if (c.kind === 'api') {
      const a = c.api;
      s += `<circle class="tone-api" cx="16" cy="16.5" r="3.5"/><text class="eyebrow" x="25" y="20">${esc(a.repo)}</text>`;
      s += `<text class="ctitle" x="14" y="39">${esc(a.title)}</text>`;
      s += `<text class="meta" x="14" y="55">${esc(a.branch)} · ${esc(a.commit)}</text>`;
      if (a.dirty) s += `<text class="dirty" x="14" y="70">Uncommitted edits not shown</text>`;
    } else {
      const m = c.meta;
      s += `<title>${esc(m.id)}</title>`;
      s += `<circle class="tone-${m.tone}" cx="16" cy="16.5" r="3.5"/><text class="eyebrow" x="25" y="20">${esc(m.eyebrow || m.repo || '')}</text>`;
      s += `<text class="ctitle" x="14" y="39">${esc(m.title)}</text>`;
    }
    s += `<line class="sep" x1="0" x2="${c.w}" y1="${c.head - 4}" y2="${c.head - 4}"/>`;
    c.rows.forEach((row, i) => {
      const cy = c.head + i * ROWH + ROWH / 2;
      s += `<g class="row" data-row="${row.id}"><title>${esc(row.tip)}</title>`;
      s += `<rect class="rowhit" x="4" y="${cy - ROWH / 2 + 1}" width="${c.w - 8}" height="${ROWH - 2}" rx="4"/>`;
      if (c.kind === 'api') {
        s += `<text class="rlabel" x="14" y="${cy + 4}">${esc(row.label)}</text>`;
        const st = statusOf(row.id.split('|')[1], row.ver), pw = row.ver.length * 7.3 + 14;
        s += `<rect class="pill pill-${st}" x="${c.w - 7 - pw}" y="${cy - 9}" width="${pw}" height="18" rx="9"/><text class="rver ${st}" x="${c.w - 14}" y="${cy + 4}" text-anchor="end">${esc(row.ver)}</text>`;
        s += `<circle class="port pkf-${row.id.split('|')[1]}" cx="${c.w}" cy="${cy}" r="3.5"/>`;
      } else {
        const st = statusOf(c.key, row.ver), pw = row.ver.length * 7.3 + 14;
        s += `<rect class="pill pill-${st}" x="7" y="${cy - 9}" width="${pw}" height="18" rx="9"/><text class="rver ${st}" x="14" y="${cy + 4}">${esc(row.ver)}</text>`;
        if (row.note) s += `<text class="rnote" x="${c.w - 14}" y="${cy + 4}" text-anchor="end">${esc(row.note)}</text>`;
        s += `<circle class="port pkf-${c.key}" cx="0" cy="${cy}" r="3.5"/>`;
        if (row.out) s += `<circle class="port pkf-${c.key}" cx="${c.w}" cy="${cy}" r="3.5"/>`;
      }
      s += '</g>';
    });
    if (c.kind === 'pkg' && c.meta.note) {
      const base = c.head + c.rows.length * ROWH + 18;
      c.meta.note.forEach((ln, j) => { s += `<text class="cnote" x="14" y="${base + j * 14}">${esc(ln)}</text>`; });
    }
    s += '</g>';
  }
  svg.innerHTML = s;
  wire(svg, g, L);
}

// ---------- tracing ----------
let pinned = null;
function wire(svg, g, L) {
  const out = {}, inc = {};
  g.edges.forEach((e, i) => { (out[e.from] ??= []).push(i); (inc[e.to] ??= []).push(i); });
  const cardRows = {}; L.cards.forEach(c => cardRows[c.key] = c.rows.map(r => r.id));
  const rowCard = {}; L.cards.forEach(c => c.rows.forEach(r => rowCard[r.id] = c.key));
  const paths = svg.querySelectorAll('.edge'), rowsEl = svg.querySelectorAll('.row'), cardsEl = svg.querySelectorAll('.card');

  function trace(start) {
    const rows = new Set(start), es = new Set();
    let q = [...start];
    while (q.length) { const id = q.pop(); for (const i of out[id] || []) { es.add(i); const t = g.edges[i].to; if (!rows.has(t)) { rows.add(t); q.push(t); } } }
    const up = new Set(start); q = [...start];
    while (q.length) { const id = q.pop(); for (const i of inc[id] || []) { es.add(i); const f = g.edges[i].from; if (!up.has(f)) { up.add(f); rows.add(f); q.push(f); } } }
    return { rows, es };
  }
  function show(target) {
    if (!target) { svg.classList.remove('tracing'); return; }
    const start = target.row ? [target.row] : cardRows[target.card];
    const { rows, es } = trace(start), cardsOn = new Set([...rows].map(id => rowCard[id]));
    svg.classList.add('tracing');
    paths.forEach(p => p.classList.toggle('on', es.has(+p.dataset.i)));
    rowsEl.forEach(el => el.classList.toggle('on', rows.has(el.dataset.row)));
    cardsEl.forEach(el => el.classList.toggle('on', cardsOn.has(el.dataset.card)));
  }
  const targetOf = el => { const row = el.closest('.row'); if (row) return { row: row.dataset.row }; const c = el.closest('.card'); return c ? { card: c.dataset.card } : null; };
  svg.onpointerover = ev => { if (ev.pointerType !== 'touch') show(targetOf(ev.target) || pinned); };
  svg.onpointerleave = () => show(pinned);
  svg.onclick = ev => { const t = targetOf(ev.target); pinned = t && JSON.stringify(t) !== JSON.stringify(pinned) ? t : null; show(pinned); };
  svg.onfocusin = ev => show(targetOf(ev.target));
  svg.onfocusout = () => show(pinned);
  svg.onkeydown = ev => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); svg.onclick(ev); } if (ev.key === 'Escape') { pinned = null; show(null); } };
  show(pinned && (pinned.row ? rowCard[pinned.row] : cardRows[pinned.card]) ? pinned : (pinned = null));
}


// ---------- data, view switch, refresh ----------
const $ = id => document.getElementById(id);
let current = 'dev';

async function load() {
  const res = await fetch('/api/graph');
  if (!res.ok) throw new Error('Cannot load the graph (' + res.status + ')');
  const { config, snapshot } = await res.json();
  PKG = {}; PIDX = [];
  for (const p of config.packages) { PKG[p.key] = { ...p, baseNote: p.note ?? [], note: p.note ?? null }; PIDX.push(p.key); }
  GROUPS = {}; GROUP_ORDER = [];
  for (const g of config.groups) { GROUPS[g.key] = { api: g.api, pkg: g.pkg ?? null }; GROUP_ORDER.push(g.key); }
  GROUP_OF = Object.fromEntries(config.services.map(s => [s.key, s.group]));
  LATEST = snapshot?.latest ?? {}; DEPS = snapshot?.deps ?? {}; VIEWS = snapshot?.views ?? {};
  return snapshot;
}

function buildViewButtons() {
  const box = $('views');
  box.innerHTML = '';
  for (const v of Object.keys(VIEWS)) {
    const b = document.createElement('button');
    b.type = 'button'; b.dataset.view = v; b.textContent = 'origin/' + v;
    b.addEventListener('click', () => setView(v));
    box.appendChild(b);
  }
  box.hidden = Object.keys(VIEWS).length === 0;
}

function setView(v) {
  if (!VIEWS[v]) v = Object.keys(VIEWS)[0];
  if (!v) { $('map').innerHTML = ''; $('empty').hidden = false; return; }
  current = v; $('empty').hidden = true;
  document.querySelectorAll('#views button').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.view === v)));
  pinned = null; render(v);
}

function showSnapshot(snapshot) {
  const stamp = $('stamp'), notes = $('notes');
  stamp.classList.remove('err');
  stamp.textContent = snapshot ? 'Updated ' + new Date(snapshot.generatedAt).toLocaleString() : 'No data yet';
  notes.innerHTML = '';
  const block = (title, items) => {
    if (!items?.length) return;
    const d = document.createElement('details'), s = document.createElement('summary'), ul = document.createElement('ul');
    s.textContent = title + ' (' + items.length + ')'; d.appendChild(s);
    for (const t of items) { const li = document.createElement('li'); li.textContent = t; ul.appendChild(li); }
    d.appendChild(ul); notes.appendChild(d);
  };
  block('Changed since the previous refresh', snapshot?.changes);
  block('Warnings', snapshot?.warnings);
}

function setBusy(busy, text) {
  const b = $('refresh');
  b.disabled = busy;
  b.innerHTML = busy ? '<span class="spin" aria-hidden="true"></span><span></span>' : '<span>Refresh</span>';
  if (busy) b.lastChild.textContent = text;
}

const sleep = ms => new Promise(r => setTimeout(r, ms));

async function refresh() {
  setBusy(true, 'Starting…');
  try {
    const start = await fetch('/api/refresh', { method: 'POST' });
    if (!start.ok && start.status !== 202) throw new Error('Cannot start the refresh (' + start.status + ')');
    for (;;) {
      await sleep(700);
      const s = await (await fetch('/api/refresh/status')).json();
      if (s.state === 'failed') throw new Error(s.error || 'Refresh failed');
      if (s.state !== 'running') break;
      setBusy(true, 'Refreshing… ' + s.done + '/' + s.total);
    }
    const snapshot = await load();
    buildViewButtons(); setView(current); showSnapshot(snapshot);
  } catch (e) {
    $('stamp').classList.add('err'); $('stamp').textContent = e.message;
  } finally { setBusy(false); }
}

async function init() {
  $('refresh').addEventListener('click', refresh);
  try {
    const snapshot = await load();
    buildViewButtons(); setView(current); showSnapshot(snapshot);
  } catch (e) { $('stamp').classList.add('err'); $('stamp').textContent = e.message; }
}
init();
