const fs = require('fs');
const path = require('path');
const ELK = require('elkjs');
const puppeteer = require('puppeteer-core');

const REPO = process.env.PMO_BACKEND;
const OUT = REPO + '/docs/erd';
const schema = JSON.parse(fs.readFileSync(process.env.PMO_SCHEMA, 'utf8').replace(/^\uFEFF/, ''));
const byName = Object.fromEntries(schema.model.map(t => [t.name, t]));

/* ---------- column order = declaration order in the entity class ---------- */
const entityFile = { EmailOutboxMessage: 'EmailOutboxMessage', MediaUpload: 'MediaUpload' };
function declOrder(t) {
  const f = `${REPO}/Core/Entities/${entityFile[t.entity] || t.entity}.cs`;
  if (!fs.existsSync(f)) return t.columns.map(c => c.name);
  const src = fs.readFileSync(f, 'utf8').split(/\npublic static class/)[0];
  return [...src.matchAll(/public\s+(?:required\s+)?[\w<>\[\]?]+\s+(\w+)\s*\{/g)].map(m => m[1]);
}
for (const t of schema.model) {
  const order = declOrder(t);
  const fkCols = new Set(t.fks.flatMap(f => f.cols));
  const rank = c => t.pk.includes(c.name) ? -2000 + t.pk.indexOf(c.name) : fkCols.has(c.name) ? -1000 + order.indexOf(c.name) : order.indexOf(c.name);
  t.columns.sort((a, b) => rank(a) - rank(b));
}

/* Columns that hold another row's key but have NO database foreign key (verified in Infrastructure/). */
const LOGICAL = {
  'Gallery.AddedByUserId': 'Users.Id', 'Gallery.PublishedByUserId': 'Users.Id', 'Gallery.RefID': 'polymorphic, discriminated by RefType',
  'Uploads.UploadedByUserId': 'Users.Id', 'SystemSettings.UpdatedByUserId': 'Users.Id',
  'EmailOutbox.UserId': 'Users.Id', 'EmailOutbox.UserTokenId': 'UserTokens.Id',
};

function keyInfo(t) {
  const fkCols = new Set(t.fks.flatMap(f => f.cols));
  const uq = t.indexes.filter(i => i.unique);
  const composite = uq.filter(i => i.cols.length > 1);
  const info = {};
  for (const c of t.columns) {
    const b = [];
    if (t.pk.includes(c.name)) b.push('PK');
    if (fkCols.has(c.name)) b.push('FK');
    for (const i of uq) if (i.cols.includes(c.name)) {
      const tag = i.cols.length > 1 ? 'UK' + (composite.length > 1 ? composite.indexOf(i) + 1 : '1') : 'UK';
      b.push(tag + (i.filter ? '*' : ''));
    }
    if (LOGICAL[`${t.name}.${c.name}`]) b.push('LR');
    info[c.name] = b;
  }
  return info;
}

/* ---------- modules, colours ---------- */
const COLORS = {
  identity: { head: '#DCE8F7', line: '#3E6DA8', label: 'Users & profiles' },
  groups:   { head: '#DDF0DE', line: '#3F8A4C', label: 'Groups & memberships' },
  contests: { head: '#FCE8D2', line: '#C0732A', label: 'Contests & participation' },
  problems: { head: '#E9E0F5', line: '#7253A8', label: 'Problems & versioning' },
  work:     { head: '#D6EFEF', line: '#22807F', label: 'Submissions, grading & discussion' },
  security: { head: '#F7DEE1', line: '#B04A5A', label: 'Sessions, tokens & email' },
  media:    { head: '#E8E8E4', line: '#6E6E66', label: 'Media, gallery & settings' },
};
const MODULE_OF = {
  Users: 'identity', Students: 'identity', Trainers: 'identity',
  Groups: 'groups', GroupStudents: 'groups', GroupContests: 'groups',
  Contests: 'contests', ContestStudents: 'contests', ContestProblem: 'contests',
  Problems: 'problems',
  ProblemStudents: 'work', ProblemBankSubmissions: 'work', ProblemComments: 'work',
  UserSessions: 'security', UserTokens: 'security', EmailOutbox: 'security',
  Uploads: 'media', Gallery: 'media', SystemSettings: 'media',
};
const unassigned = schema.model.filter(t => !MODULE_OF[t.name]);
if (unassigned.length) throw new Error('unassigned tables: ' + unassigned.map(t => t.name));

const ROW = 22, HEAD = 34, HEADSUB = 46, SELFPAD = 40;
const FONT = 'Arial, Helvetica, sans-serif';
let measure;

/* ---------- diagram definitions ---------- */
const SNAP = `EF Core 9 · SQL Server · ModelSnapshot at migration ${schema.lastDesigner}`;

function relationsFor(full, stubs) {
  const all = new Set([...full, ...stubs]);
  const rels = [];
  for (const name of all) for (const f of byName[name].fks) {
    if (!all.has(f.refTable)) continue;
    if (!full.includes(name) && !full.includes(f.refTable)) continue;
    const t = byName[name];
    const nullable = f.cols.some(c => t.columns.find(x => x.name === c).nullable);
    const unique = t.indexes.some(i => i.unique && i.cols.length === f.cols.length && i.cols.every(c => f.cols.includes(c)))
      || (t.pk.length === f.cols.length && t.pk.every(c => f.cols.includes(c)));
    rels.push({ id: f.name, parent: f.refTable, child: name, col: f.cols[0], pStyle: nullable ? 'zeroOne' : 'one', cStyle: unique ? 'zeroOne' : 'zeroMany', onDelete: f.onDelete });
  }
  return rels;
}

function physicalNode(name, stub) {
  const t = byName[name], k = keyInfo(t);
  let cols = t.columns;
  if (stub) cols = cols.filter(c => t.pk.includes(c.name));
  return {
    id: name, title: name, module: MODULE_OF[name], stub,
    sub: stub ? `reference · ${COLORS[MODULE_OF[name]].label}` : null,
    rows: cols.map(c => ({ col: c.name, badges: k[c.name], name: c.name, type: c.type, nul: c.nullable ? 'NULL' : 'NOT NULL' })),
  };
}

const MODULES = [
  { file: '01-users-and-profiles', title: 'Users, Authentication & Profiles', full: ['Users', 'Students', 'Trainers'], stubs: [] },
  { file: '02-groups-and-memberships', title: 'Groups & Memberships', full: ['Groups', 'GroupStudents', 'GroupContests'], stubs: ['Trainers', 'Students', 'Contests'] },
  { file: '03-contests-and-participation', title: 'Contests & Participation', full: ['Contests', 'ContestStudents', 'ContestProblem'], stubs: ['Trainers', 'Students', 'Problems'] },
  { file: '04-problems-and-versioning', title: 'Problems & Problem Versioning', full: ['Problems'], stubs: ['Trainers', 'ContestProblem', 'ProblemStudents', 'ProblemBankSubmissions', 'ProblemComments'] },
  { file: '05-submissions-grading-discussion', title: 'Submissions, Grading, Feedback & Discussion', full: ['ProblemStudents', 'ProblemBankSubmissions', 'ProblemComments'], stubs: ['Contests', 'Problems', 'Students', 'Users'] },
  { file: '06-sessions-tokens-email', title: 'Account Security, Sessions & Email', full: ['UserSessions', 'UserTokens', 'EmailOutbox'], stubs: ['Users'] },
  { file: '07-media-gallery-settings', title: 'Media, Gallery & System Settings', full: ['Uploads', 'Gallery', 'SystemSettings'], stubs: ['Users'] },
];

/* ---------- sizing ---------- */
async function size(nodes) {
  for (const n of nodes) {
    const texts = [];
    const badgeW = await measure(n.rows.map(r => r.badges.join(' ')), 'bold 10px');
    n.cBadge = Math.max(30, ...badgeW) + 12;
    n.cName = Math.max(...await measure(n.rows.map(r => r.name), 'bold 12px')) + 16;
    if (n.academic) { n.cType = Math.max(0, ...await measure(n.rows.map(r => r.note), 'italic 11px')); n.cType += n.cType ? 14 : 4; n.cNull = 0; }
    else { n.cType = Math.max(...await measure(n.rows.map(r => r.type), '11px')) + 14; n.cNull = (await measure(['NOT NULL'], '10px'))[0] + 14; }
    const headW = Math.max((await measure([n.title], 'bold 14px'))[0], n.sub ? (await measure([n.sub], 'italic 11px'))[0] : 0) + 28;
    let w = n.cBadge + n.cName + n.cType + n.cNull;
    if (headW > w) { n.cName += headW - w; w = headW; }
    n.w = Math.ceil(w);
    n.head = n.sub ? HEADSUB : HEAD;
    n.h = n.head + n.rows.length * ROW + 4;
  }
}

/* ---------- layout ---------- */
const rowY = (n, col) => { const i = n.rows.findIndex(r => r.col === col); return i < 0 ? n.head / 2 : n.head + i * ROW + ROW / 2; };

async function layout(nodes, rels, opts) {
  const elk = new ELK();
  const N = Object.fromEntries(nodes.map(n => [n.id, n]));
  const normal = rels.filter(r => r.parent !== r.child);
  const selfs = rels.filter(r => r.parent === r.child);
  for (const n of nodes) n.pad = selfs.some(r => r.child === n.id) ? SELFPAD : 0;
  const labelW = {};
  for (const r of rels) if (r.label) labelW[r.id] = (await measure([r.label], 'italic 11px'))[0] + 8;

  const build = (fixed, outY) => ({
    id: 'root',
    layoutOptions: {
      'elk.algorithm': 'layered', 'elk.direction': 'RIGHT', 'elk.edgeRouting': 'ORTHOGONAL',
      'elk.layered.spacing.nodeNodeBetweenLayers': String(opts.layerGap),
      'elk.spacing.nodeNode': String(opts.nodeGap),
      'elk.spacing.edgeEdge': '14', 'elk.spacing.edgeNode': '30',
      'elk.layered.spacing.edgeEdgeBetweenLayers': '14',
      'elk.layered.spacing.edgeNodeBetweenLayers': '34',
      'elk.layered.thoroughness': '200', 'elk.randomSeed': String(opts.seed),
      'elk.layered.mergeEdges': 'false',
      'elk.layered.nodePlacement.strategy': opts.placement,
      'elk.layered.layering.strategy': opts.layering,
      'elk.separateConnectedComponents': 'true', 'elk.spacing.componentComponent': '50',
      'elk.edgeLabels.inline': 'false',
    },
    children: nodes.map(n => {
      const ports = [];
      for (const r of normal) {
        if (r.child === n.id) ports.push({ id: r.id + ':c', x: 0, y: n.pad + rowY(n, r.col), width: 0, height: 0, layoutOptions: { 'elk.port.side': 'WEST' } });
        if (r.parent === n.id) ports.push({ id: r.id + ':p', x: n.w, y: fixed ? outY[r.id] : 0, width: 0, height: 0, layoutOptions: { 'elk.port.side': 'EAST' } });
      }
      return { id: n.id, width: n.w, height: n.h + n.pad, ports, layoutOptions: { 'elk.portConstraints': fixed ? 'FIXED_POS' : 'FIXED_SIDE' } };
    }),
    edges: normal.map(r => ({ id: r.id, sources: [r.id + ':p'], targets: [r.id + ':c'],
      labels: r.label ? [{ text: r.label, width: labelW[r.id], height: 15, layoutOptions: { 'elk.edgeLabels.placement': 'HEAD' } }] : [] })),
  });

  const first = await elk.layout(build(false));
  const pos = Object.fromEntries(first.children.map(c => [c.id, c]));
  const outY = {};
  for (const n of nodes) {
    const outs = normal.filter(r => r.parent === n.id)
      .sort((a, b) => (pos[a.child].y + rowY(N[a.child], a.col)) - (pos[b.child].y + rowY(N[b.child], b.col)));
    outs.forEach((r, i) => { outY[r.id] = n.pad + Math.round(n.h * (i + 1) / (outs.length + 1)); });
  }
  const g = await elk.layout(build(true, outY));
  for (const c of g.children) { N[c.id].x = Math.round(c.x); N[c.id].y = Math.round(c.y + N[c.id].pad); }
  const edges = (g.edges || []).map(e => {
    const r = normal.find(x => x.id === e.id), s = e.sections[0];
    const pts = [s.startPoint, ...(s.bendPoints || []), s.endPoint].map(p => [Math.round(p.x), Math.round(p.y)]);
    const lab = e.labels && e.labels[0];
    return { ...r, pts, lab: lab ? { x: lab.x, y: lab.y, w: lab.width, h: lab.height, text: lab.text } : null };
  });
  for (const r of selfs) {
    const n = N[r.child], x1 = n.x + n.w - 110, x2 = n.x + n.w - 36, top = n.y - 30;
    const lw = r.label ? labelW[r.id] : 0;
    edges.push({ ...r, self: true, pts: [[x1, n.y], [x1, top], [x2, top], [x2, n.y]],
      lab: r.label ? { x: x1 - lw - 6, y: top - 7, w: lw, h: 15, text: r.label } : null });
  }
  return edges;
}

/* ---------- geometry checks ---------- */
function metrics(nodes, edges) {
  let overlaps = 0, through = 0, crossings = 0, labelHits = 0, shortEnds = 0;
  const boxes = nodes.map(n => ({ id: n.id, x1: n.x, y1: n.y, x2: n.x + n.w, y2: n.y + n.h }));
  const hit = (a, b) => a.x1 < b.x2 && b.x1 < a.x2 && a.y1 < b.y2 && b.y1 < a.y2;
  boxes.forEach((a, i) => boxes.slice(i + 1).forEach(b => { if (hit(a, b)) overlaps++; }));
  const segs = [];
  for (const e of edges) for (let i = 1; i < e.pts.length; i++) {
    const [a, b] = [e.pts[i - 1], e.pts[i]];
    const s = { e: e.id, x1: Math.min(a[0], b[0]), x2: Math.max(a[0], b[0]), y1: Math.min(a[1], b[1]), y2: Math.max(a[1], b[1]), h: a[1] === b[1], ends: [e.parent, e.child] };
    segs.push(s);
    for (const bx of boxes) if (s.x1 < bx.x2 - 1 && s.x2 > bx.x1 + 1 && s.y1 < bx.y2 - 1 && s.y2 > bx.y1 + 1) through++;
    if ((i === 1 || i === e.pts.length - 1) && Math.hypot(a[0] - b[0], a[1] - b[1]) < 24) shortEnds++;
  }
  for (const h of segs.filter(s => s.h)) for (const v of segs.filter(s => !s.h))
    if (h.e !== v.e && v.x1 > h.x1 && v.x1 < h.x2 && h.y1 > v.y1 && h.y1 < v.y2) crossings++;
  const labs = edges.filter(e => e.lab).map(e => ({ x1: e.lab.x, y1: e.lab.y, x2: e.lab.x + e.lab.w, y2: e.lab.y + e.lab.h }));
  labs.forEach((l, i) => { boxes.forEach(b => { if (hit(l, b)) labelHits++; }); labs.slice(i + 1).forEach(m => { if (hit(l, m)) labelHits++; }); });
  return { overlaps, through, crossings, labelHits, shortEnds };
}

async function bestLayout(nodes, rels, opts) {
  let best;
  for (const placement of ['NETWORK_SIMPLEX', 'BRANDES_KOEPF'])
    for (const layering of ['NETWORK_SIMPLEX', 'LONGEST_PATH'])
      for (let seed = 1; seed <= 8; seed++) {
        const copy = nodes.map(n => ({ ...n }));
        const edges = await layout(copy, rels, { ...opts, placement, layering, seed });
        const m = metrics(copy, edges);
        const w = Math.max(...copy.map(n => n.x + n.w)) - Math.min(...copy.map(n => n.x));
        const h = Math.max(...copy.map(n => n.y + n.h)) - Math.min(...copy.map(n => n.y));
        const score = (m.overlaps + m.through + m.labelHits) * 1000 + m.shortEnds * 50 + m.crossings * 10 + Math.abs(Math.log((w / h) / 1.41)) * 120 + (w * h) / 100000;
        if (!best || score < best.score) best = { score, nodes: copy, edges, m };
      }
  return best;
}

/* ---------- SVG ---------- */
const esc = s => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
const txt = (x, y, s, size = 12, extra = '') => `<text x="${x}" y="${y}" font-size="${size}" ${extra}>${esc(s)}</text>`;
const BADGE = { PK: ['#FFE08A', '#6B4E00'], FK: ['#CFE0FF', '#1D4ED8'], UK: ['#E7D7FA', '#5B21B6'], LR: ['#FFFFFF', '#666666'] };

function glyph(p, q, kind, color) {
  // p = point on the entity border, q = next point of the line (defines direction)
  const d = Math.hypot(q[0] - p[0], q[1] - p[1]) || 1, ux = (q[0] - p[0]) / d, uy = (q[1] - p[1]) / d;
  const at = (a, o) => [p[0] + ux * a - uy * o, p[1] + uy * a + ux * o];
  const ln = (a, b) => `<line x1="${a[0]}" y1="${a[1]}" x2="${b[0]}" y2="${b[1]}" stroke="${color}" stroke-width="1.4"/>`;
  const circ = a => { const c = at(a, 0); return `<circle cx="${c[0]}" cy="${c[1]}" r="4" fill="#FFFFFF" stroke="${color}" stroke-width="1.4"/>`; };
  const bar = a => ln(at(a, -6), at(a, 6));
  if (kind === 'one') return bar(7) + bar(12);
  if (kind === 'zeroOne') return bar(7) + circ(16);
  return ln(at(11, 0), at(0, -6)) + ln(at(11, 0), at(0, 6)) + circ(16);
}

function svgEdge(e, nodesById) {
  const color = COLORS[nodesById[e.child].module].line;
  const d = 'M' + e.pts.map(p => p.join(' ')).join(' L');
  return `<g><path d="${d}" fill="none" stroke="#FFFFFF" stroke-width="6"/><path d="${d}" fill="none" stroke="${color}" stroke-width="1.4"/>`
    + glyph(e.pts[0], e.pts[1], e.pStyle, color) + glyph(e.pts[e.pts.length - 1], e.pts[e.pts.length - 2], e.cStyle, color) + '</g>';
}

function svgNode(n) {
  const c = COLORS[n.module];
  let s = `<g${n.stub ? ' opacity="0.75"' : ''}>`;
  s += `<rect x="${n.x}" y="${n.y}" width="${n.w}" height="${n.h}" rx="4" fill="#FFFFFF" stroke="${c.line}" stroke-width="1.3"${n.stub ? ' stroke-dasharray="5 3"' : ''}/>`;
  s += `<path d="M${n.x} ${n.y + n.head} V${n.y + 4} Q${n.x} ${n.y} ${n.x + 4} ${n.y} H${n.x + n.w - 4} Q${n.x + n.w} ${n.y} ${n.x + n.w} ${n.y + 4} V${n.y + n.head} Z" fill="${c.head}" stroke="${c.line}" stroke-width="1.3"/>`;
  s += txt(n.x + n.w / 2, n.y + (n.sub ? 20 : 22), n.title, 14, 'text-anchor="middle" font-weight="bold" fill="#111111"');
  if (n.sub) s += txt(n.x + n.w / 2, n.y + 37, n.sub, 11, 'text-anchor="middle" font-style="italic" fill="#444444"');
  n.rows.forEach((r, i) => {
    const y = n.y + n.head + i * ROW;
    if (i) s += `<line x1="${n.x + 1}" y1="${y}" x2="${n.x + n.w - 1}" y2="${y}" stroke="#E3E3E3"/>`;
    let bx = n.x + 6;
    for (const b of r.badges) {
      const st = BADGE[b.startsWith('UK') ? 'UK' : b], w = b.length * 6.6 + 5;
      r.bw = w;
    }
    const total = r.badges.reduce((a, b) => a + b.length * 6.6 + 8, 0);
    const scale = Math.min(1, (n.cBadge - 8) / (total || 1));
    for (const b of r.badges) {
      const st = BADGE[b.startsWith('UK') ? 'UK' : b], w = (b.length * 6.6 + 5) * scale;
      s += `<rect x="${bx}" y="${y + 4}" width="${w}" height="14" rx="2" fill="${st[0]}"${b === 'LR' ? ' stroke="#999999" stroke-dasharray="2 2"' : ''}/>`;
      s += txt(bx + w / 2, y + 14.5, b, +(10 * scale).toFixed(1), `text-anchor="middle" font-weight="bold" fill="${st[1]}"`);
      bx += w + 3 * scale;
    }
    const pk = r.badges.includes('PK'), fk = r.badges.includes('FK');
    s += txt(n.x + n.cBadge + 4, y + 15.5, r.name, 12, `${pk ? 'font-weight="bold" text-decoration="underline"' : ''} ${fk ? 'font-style="italic" fill="#1D4ED8"' : 'fill="#111111"'}`);
    if (n.academic) { if (r.note) s += txt(n.x + n.w - 8, y + 15.5, r.note, 11, 'text-anchor="end" font-style="italic" fill="#666666"'); }
    else {
      s += txt(n.x + n.cBadge + n.cName + 4, y + 15.5, r.type, 11, 'fill="#333333"');
      s += txt(n.x + n.w - 8, y + 15.5, r.nul, 10, `text-anchor="end" fill="${r.nul === 'NULL' ? '#8A8A8A' : '#222222'}"`);
    }
  });
  return s + '</g>';
}

const NOTATION = [['one', 'Exactly one (mandatory parent)'], ['zeroOne', 'Zero or one (optional)'], ['zeroMany', 'Zero or many']];
function legendData(nodes, academicMode) {
  const mods = Object.keys(COLORS).filter(m => nodes.some(n => n.module === m));
  const notes = academicMode
    ? ['PK = primary key · FK = foreign key · UK = unique · UK1 = part of a composite unique key',
       'Line colour = module of the child (many) side. Only selected attributes are shown.']
    : ['PK = primary key · FK = enforced foreign key · UK = unique · UK1 = part of composite unique key · * = filtered unique index',
       'LR = logical reference: stores another row\'s key but has NO database FK, so no line is drawn.',
       'Line colour = module of the child (many) side; each line ends at its FK column.' + (nodes.some(n => n.stub) ? ' Dashed boxes belong to other modules.' : '')];
  return { mods, notes };
}

async function legendSize(nodes, academicMode) {
  const { mods, notes } = legendData(nodes, academicMode);
  const w = Math.max(...await measure(notes, '11px'), 250 + 250) + 32;
  const rows = Math.max(NOTATION.length, Math.ceil(mods.length / 1));
  return { mods, notes, w, h: 30 + rows * 22 + 8 + notes.length * 17 + 10 };
}

function freeSpot(w, h, nodes, edges, fromBottom) {
  const rects = nodes.map(n => [n.x - 28, n.y - 28, n.x + n.w + 28, n.y + n.h + 28]);
  for (const e of edges) {
    for (let i = 1; i < e.pts.length; i++) { const [a, b] = [e.pts[i - 1], e.pts[i]]; rects.push([Math.min(a[0], b[0]) - 20, Math.min(a[1], b[1]) - 20, Math.max(a[0], b[0]) + 20, Math.max(a[1], b[1]) + 20]); }
    if (e.lab) rects.push([e.lab.x - 10, e.lab.y - 10, e.lab.x + e.lab.w + 10, e.lab.y + e.lab.h + 10]);
  }
  const x1 = Math.min(...nodes.map(n => n.x)), x2 = Math.max(...nodes.map(n => n.x + n.w));
  const y1 = Math.min(...nodes.map(n => n.y)), y2 = Math.max(...nodes.map(n => n.y + n.h), ...edges.flatMap(e => e.pts.map(p => p[1])));
  for (let x = x1; x + w <= x2; x += 10) {
    const ys = []; for (let y = y1; y + h <= y2; y += 10) ys.push(y);
    if (fromBottom) ys.reverse();
    for (const y of ys) if (!rects.some(r => x < r[2] && r[0] < x + w && y < r[3] && r[1] < y + h)) return { x, y };
  }
  return null;
}

/* tables without any relationship are slotted into empty space instead of widening the canvas */
async function layoutWithIslands(nodes, rels, opts) {
  const linked = new Set(rels.flatMap(r => [r.parent, r.child]));
  const main = nodes.filter(n => linked.has(n.id)), islands = nodes.filter(n => !linked.has(n.id));
  const best = await bestLayout(main, rels, opts);
  for (const n of islands.sort((a, b) => b.h - a.h)) {
    const spot = freeSpot(n.w, n.h, best.nodes, best.edges, false)
      || { x: Math.min(...best.nodes.map(m => m.x)) - n.w - 60, y: Math.min(...best.nodes.map(m => m.y)) };
    best.nodes.push({ ...n, ...spot });
  }
  best.m = metrics(best.nodes, best.edges);
  return best;
}

function place(nodes, edges, lg) {
  const xs = [], ys = [];
  nodes.forEach(n => { xs.push(n.x, n.x + n.w); ys.push(n.y, n.y + n.h); });
  edges.forEach(e => { e.pts.forEach(p => { xs.push(p[0]); ys.push(p[1]); }); if (e.lab) { xs.push(e.lab.x, e.lab.x + e.lab.w); ys.push(e.lab.y); } });
  const M = 36, TOP = 84;
  const dx = M - Math.min(...xs), dy = TOP - Math.min(...ys);
  nodes.forEach(n => { n.x += dx; n.y += dy; });
  edges.forEach(e => { e.pts = e.pts.map(p => [p[0] + dx, p[1] + dy]); if (e.lab) { e.lab.x += dx; e.lab.y += dy; } });
  const cw = Math.max(...xs) + dx, ch = Math.max(...ys) + dy;
  const W = Math.ceil(Math.max(cw + M, lg.w + 2 * M, 760));
  const spot = freeSpot(lg.w, lg.h, nodes, edges, true);
  if (spot) return { W: Math.ceil(Math.max(cw + M, 760)), H: Math.ceil(ch + M), legend: { ...spot, w: lg.w, h: lg.h } };
  return { W, H: Math.ceil(ch + 30 + lg.h + M), legend: { x: M, y: ch + 30, w: lg.w, h: lg.h } };
}

function buildSvg(diag) {
  const { nodes, edges, W, H, legend: L, lg, title, subtitle } = diag;
  const N = Object.fromEntries(nodes.map(n => [n.id, n]));
  let s = `<svg xmlns="http://www.w3.org/2000/svg" width="${W}" height="${H}" viewBox="0 0 ${W} ${H}" font-family="${FONT}">\n<title>${esc(title)}</title>\n<rect width="${W}" height="${H}" fill="#FFFFFF"/>\n`;
  s += txt(36, 36, title, 22, 'font-weight="bold" fill="#111111"') + txt(36, 58, subtitle, 12, 'fill="#555555"') + '\n';
  for (const e of edges) s += svgEdge(e, N) + '\n';
  for (const n of nodes) s += svgNode(n) + '\n';
  for (const e of edges) if (e.lab) s += `<rect x="${e.lab.x}" y="${e.lab.y}" width="${e.lab.w}" height="${e.lab.h}" fill="#FFFFFF" opacity="0.92"/>` + txt(e.lab.x + 4, e.lab.y + 11.5, e.lab.text, 11, 'font-style="italic" fill="#222222"') + '\n';
  s += `<rect x="${L.x}" y="${L.y}" width="${L.w}" height="${L.h}" rx="4" fill="#FCFCFC" stroke="#BBBBBB"/>` + txt(L.x + 14, L.y + 20, "Legend (Crow's Foot notation)", 13, 'font-weight="bold"');
  NOTATION.forEach(([k, label], i) => {
    const y = L.y + 40 + i * 22;
    s += `<line x1="${L.x + 14}" y1="${y}" x2="${L.x + 70}" y2="${y}" stroke="#333333" stroke-width="1.4"/>` + glyph([L.x + 70, y], [L.x + 14, y], k, '#333333') + txt(L.x + 82, y + 4, label, 11);
  });
  lg.mods.forEach((m, i) => {
    const col = Math.floor(i / 4), y = L.y + 34 + (i % 4) * 20, x = L.x + 280 + col * 220;
    s += `<rect x="${x}" y="${y}" width="16" height="12" fill="${COLORS[m].head}" stroke="${COLORS[m].line}"/>` + txt(x + 23, y + 10, COLORS[m].label, 11);
  });
  const ny = L.y + 30 + Math.max(3, Math.min(4, lg.mods.length)) * 22 + 14;
  lg.notes.forEach((t, i) => { s += txt(L.x + 14, ny + i * 17, t, 11, 'fill="#333333"'); });
  return s + '</svg>\n';
}

/* ---------- draw.io ---------- */
const AR = { one: 'ERmandOne', zeroOne: 'ERzeroToOne', zeroMany: 'ERzeroToMany' };
function buildDrawio(diag) {
  const { nodes, edges, W, H, legend: L, lg, title, subtitle } = diag;
  const N = Object.fromEntries(nodes.map(n => [n.id, n]));
  const cells = [];
  const v = (id, value, style, x, y, w, h, parent = '1', extra = '') =>
    cells.push(`<mxCell id="${id}" value="${esc(value)}" style="${style}" vertex="1" parent="${parent}" ${extra}><mxGeometry x="${x}" y="${y}" width="${w}" height="${h}" as="geometry"/></mxCell>`);
  const text = (id, value, x, y, w, h, size, extra = '') => v(id, value, `text;html=1;align=left;verticalAlign=middle;fontFamily=Arial;fontSize=${size};${extra}`, x, y, w, h);
  text('title', `<b>${esc(title)}</b>`, 36, 14, W - 72, 30, 22);
  text('subtitle', esc(subtitle), 36, 46, W - 72, 18, 12, 'fontColor=#555555;');
  for (const n of nodes) {
    const c = COLORS[n.module];
    const head = n.sub ? `<b>${esc(n.title)}</b><br><i style="font-size:11px">${esc(n.sub)}</i>` : `<b>${esc(n.title)}</b>`;
    v(`t_${n.id}`, head, `shape=table;startSize=${n.head};container=1;collapsible=0;childLayout=tableLayout;fixedRows=1;rowLines=1;columnLines=0;html=1;whiteSpace=wrap;align=center;fontFamily=Arial;fontSize=14;fillColor=${c.head};swimlaneFillColor=#FFFFFF;strokeColor=${c.line};${n.stub ? 'dashed=1;opacity=75;' : ''}`, n.x, n.y, n.w, n.h);
    n.rows.forEach((r, i) => {
      const rid = `r_${n.id}_${r.col}`;
      v(rid, '', 'shape=tableRow;horizontal=0;startSize=0;swimlaneHead=0;swimlaneBody=0;fillColor=none;collapsible=0;dropTarget=0;points=[[0,0.5],[1,0.5]];portConstraint=eastwest;top=0;left=0;right=0;bottom=0;', 0, n.head + i * ROW, n.w, ROW, `t_${n.id}`);
      const pk = r.badges.includes('PK'), fk = r.badges.includes('FK');
      const base = 'shape=partialRectangle;connectable=0;fillColor=none;top=0;left=0;bottom=0;right=0;overflow=hidden;html=1;fontFamily=Arial;';
      let x = 0;
      const part = (k, value, width, style) => { if (!width) return; v(`${rid}_${k}`, value, base + style, x, 0, width, ROW, rid); x += width; };
      part('k', esc(r.badges.join(' ')), n.cBadge, `align=left;spacingLeft=4;fontSize=${r.badges.length > 2 ? 8 : 10};fontStyle=1;fontColor=${pk ? '#8A6400' : fk ? '#1D4ED8' : '#5B21B6'};`);
      part('n', esc(r.name), n.cName, `align=left;spacingLeft=4;fontSize=12;fontStyle=${(pk ? 5 : 0) | (fk ? 2 : 0)};fontColor=${fk ? '#1D4ED8' : '#111111'};`);
      if (n.academic) part('t', esc(r.note), n.cType, 'align=right;spacingRight=6;fontSize=11;fontStyle=2;fontColor=#666666;');
      else {
        part('t', esc(r.type), n.cType, 'align=left;spacingLeft=4;fontSize=11;');
        part('u', r.nul, n.cNull, `align=right;spacingRight=6;fontSize=10;fontColor=${r.nul === 'NULL' ? '#8A8A8A' : '#222222'};`);
      }
    });
  }
  const frac = (val, start, len) => +((val - start) / len).toFixed(4);
  for (const e of edges) {
    const p = N[e.parent], c = N[e.child], a = e.pts[0], b = e.pts[e.pts.length - 1];
    const color = COLORS[c.module].line;
    let source = `t_${p.id}`, target = `t_${c.id}`, ends;
    if (e.self) ends = `exitX=${frac(a[0], p.x, p.w)};exitY=0;entryX=${frac(b[0], c.x, c.w)};entryY=0;`;
    else {
      const row = e.col && c.rows.some(r => r.col === e.col);
      if (row) target = `r_${c.id}_${e.col}`;
      ends = `exitX=1;exitY=${frac(a[1], p.y, p.h)};entryX=0;entryY=${row ? 0.5 : frac(b[1], c.y, c.h)};`;
    }
    const inner = e.pts.slice(1, -1).map(q => `<mxPoint x="${q[0]}" y="${q[1]}"/>`).join('');
    cells.push(`<mxCell id="e_${esc(e.id)}" value="" style="edgeStyle=orthogonalEdgeStyle;rounded=0;html=1;jumpStyle=arc;jumpSize=8;startArrow=${AR[e.pStyle]};startFill=0;startSize=10;endArrow=${AR[e.cStyle]};endFill=0;endSize=10;strokeColor=${color};strokeWidth=1.3;${ends}exitDx=0;exitDy=0;entryDx=0;entryDy=0;" edge="1" parent="1" source="${source}" target="${target}"><mxGeometry relative="1" as="geometry"><Array as="points">${inner}</Array></mxGeometry></mxCell>`);
  }
  edges.filter(e => e.lab).forEach((e, i) => text(`lab${i}`, esc(e.lab.text), e.lab.x, e.lab.y, e.lab.w, e.lab.h, 11, 'fontStyle=2;labelBackgroundColor=#FFFFFF;spacingLeft=2;'));
  v('legend', '', 'rounded=1;arcSize=3;fillColor=#FCFCFC;strokeColor=#BBBBBB;', L.x, L.y, L.w, L.h);
  text('lg_t', "<b>Legend (Crow's Foot notation)</b>", L.x + 12, L.y + 8, 260, 18, 13);
  NOTATION.forEach(([k, label], i) => {
    const y = L.y + 40 + i * 22;
    cells.push(`<mxCell id="lg_e${i}" style="endArrow=${AR[k]};endFill=0;endSize=10;startArrow=none;strokeColor=#333333;html=1;" edge="1" parent="1"><mxGeometry relative="1" as="geometry"><mxPoint x="${L.x + 14}" y="${y}" as="sourcePoint"/><mxPoint x="${L.x + 70}" y="${y}" as="targetPoint"/></mxGeometry></mxCell>`);
    text(`lg_l${i}`, label, L.x + 80, y - 9, 190, 18, 11);
  });
  lg.mods.forEach((m, i) => {
    const col = Math.floor(i / 4), y = L.y + 34 + (i % 4) * 20, x = L.x + 280 + col * 220;
    v(`lg_s${i}`, '', `fillColor=${COLORS[m].head};strokeColor=${COLORS[m].line};`, x, y, 16, 12);
    text(`lg_m${i}`, esc(COLORS[m].label), x + 20, y - 3, 200, 18, 11);
  });
  const ny = L.y + 30 + Math.max(3, Math.min(4, lg.mods.length)) * 22 + 14;
  lg.notes.forEach((t, i) => text(`lg_n${i}`, esc(t), L.x + 12, ny + i * 17 - 12, L.w - 20, 17, 11));
  return `<mxfile host="app.diagrams.net">\n<diagram id="erd" name="${esc(title)}">\n<mxGraphModel dx="1200" dy="800" grid="1" gridSize="10" guides="1" tooltips="1" connect="1" arrows="1" fold="1" page="1" pageScale="1" pageWidth="${W}" pageHeight="${H}" math="0" shadow="0" background="#FFFFFF">\n<root>\n<mxCell id="0"/>\n<mxCell id="1" parent="0"/>\n${cells.join('\n')}\n</root>\n</mxGraphModel>\n</diagram>\n</mxfile>\n`;
}

/* ---------- PNG / PDF ---------- */
const PAPER = { A4: [297, 210], A3: [420, 297], A2: [594, 420], A1: [841, 594] };
async function render(browser, svg, W, H, base, paper) {
  const page = await browser.newPage();
  const scale = Math.min(3, 15500 / Math.max(W, H));
  await page.setViewport({ width: W, height: H, deviceScaleFactor: scale });
  await page.setContent(`<html><body style="margin:0;background:#fff">${svg}</body></html>`);
  await page.screenshot({ path: base + '.png', clip: { x: 0, y: 0, width: W, height: H }, captureBeyondViewport: true });
  let [pw, ph] = PAPER[paper];
  if (H > W) [pw, ph] = [ph, pw];
  const fitted = svg.replace(/width="\d+" height="\d+" viewBox/, `width="${pw - 16}mm" height="${ph - 17}mm" viewBox`);
  await page.setContent(`<html><head><style>@page{size:${pw}mm ${ph}mm;margin:0}html,body{margin:0;padding:0}svg{display:block;margin:8mm}</style></head><body>${fitted}</body></html>`);
  await page.pdf({ path: base + '.pdf', preferCSSPageSize: true, printBackground: true });
  await page.close();
  const fit = Math.min((pw - 16) / W, (ph - 17) / H);
  return { png: [Math.round(W * scale), Math.round(H * scale)], paper: `${paper} ${H > W ? 'portrait' : 'landscape'}`, textPt: +(12 * fit * 2.8346).toFixed(1) };
}

/* ---------- main ---------- */
(async () => {
  const browser = await puppeteer.launch({ executablePath: process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe', headless: true });
  const mp = await browser.newPage();
  await mp.setContent('<canvas></canvas>');
  measure = (list, font) => mp.evaluate((list, font, fam) => {
    const c = document.querySelector('canvas').getContext('2d'); c.font = `${font} ${fam}`;
    return list.map(s => Math.ceil(c.measureText(s).width));
  }, list, font, FONT);

  fs.mkdirSync(OUT + '/modules', { recursive: true });
  const all = schema.model.map(t => t.name);
  const specs = [
    { base: OUT + '/PMO-Complete-ERD', title: 'PMO Platform — Complete Physical ERD', nodes: all.map(n => physicalNode(n)), rels: relationsFor(all, []), paper: 'A2', opts: { layerGap: 120, nodeGap: 36 } },
    ...MODULES.map(m => ({ base: `${OUT}/modules/${m.file}`, title: `PMO ERD — ${m.title}`, nodes: [...m.full.map(n => physicalNode(n)), ...m.stubs.map(n => physicalNode(n, true))], rels: relationsFor(m.full, m.stubs), paper: 'A4', opts: { layerGap: 120, nodeGap: 36 } })),
  ];
  const report = [];
  for (const sp of specs) {
    await size(sp.nodes);
    const best = await layoutWithIslands(sp.nodes, sp.rels, sp.opts);
    const lg = await legendSize(best.nodes, sp.academic);
    const diag = { nodes: best.nodes, edges: best.edges, lg, title: sp.title, subtitle: `${SNAP} · ${sp.nodes.length} ${sp.academic ? 'entities' : 'tables shown'} · ${sp.rels.length} relationships` };
    Object.assign(diag, place(best.nodes, best.edges, lg));
    const svg = buildSvg(diag);
    fs.writeFileSync(sp.base + '.svg', svg);
    fs.writeFileSync(sp.base + '.drawio', buildDrawio(diag));
    const out = await render(browser, svg, diag.W, diag.H, sp.base, sp.paper);
    const r = { file: path.relative(OUT, sp.base).replace(/\\/g, '/'), tables: sp.nodes.length, relationships: sp.rels.length, size: [diag.W, diag.H], ...out, ...best.m };
    report.push(r);
    console.log(JSON.stringify(r));
  }
  fs.writeFileSync(__dirname + '/report.json', JSON.stringify(report, null, 1));

  /* coverage: every table fully shown in exactly one module, every FK drawn in at least one */
  const fullCount = {}; MODULES.forEach(m => m.full.forEach(n => fullCount[n] = (fullCount[n] || 0) + 1));
  const badTables = all.filter(n => fullCount[n] !== 1);
  const inModules = new Set(MODULES.flatMap(m => relationsFor(m.full, m.stubs).map(r => r.id)));
  const allFk = schema.model.flatMap(t => t.fks.map(f => f.name));
  console.log('tables', all.length, 'fks', allFk.length, '| module coverage problems:', badTables, allFk.filter(f => !inModules.has(f)));
  await browser.close();
})().catch(e => { console.error(e); process.exit(1); });
