/* Academic ERD: hand-placed thesis layout. Keys and optionality are read from the schema dump, never typed here. */
const fs = require('fs');
const puppeteer = require('puppeteer-core');

const OUT = process.env.PMO_BACKEND + '/docs/erd';
const BASE = OUT + '/PMO-Academic-ERD';
const schema = JSON.parse(fs.readFileSync(process.env.PMO_SCHEMA, 'utf8').replace(/^\uFEFF/, ''));
const byName = Object.fromEntries(schema.model.map(t => [t.name, t]));

const FONT = 'Arial, Helvetica, sans-serif';
const W = 1640, H = 1244, HEAD = 48, ROW = 25, BADGEW = 74;
const F = { title: 30, sub: 15, entity: 18, table: 13, row: 15, note: 13, badge: 11, label: 14, legend: 14 };
const TITLE = 'Palestinian Mathematics Olympiad — Entity Relationship Diagram';
const COLORS = {
  identity: { head: '#DCE8F7', line: '#3E6DA8', label: 'Users & profiles' },
  groups: { head: '#DDF0DE', line: '#3F8A4C', label: 'Groups & memberships' },
  contests: { head: '#FCE8D2', line: '#C0732A', label: 'Contests & participation' },
  problems: { head: '#E9E0F5', line: '#7253A8', label: 'Problems & versioning' },
  work: { head: '#D6EFEF', line: '#22807F', label: 'Submissions, grading & discussion' },
};
const BADGE = { PK: ['#FFE08A', '#6B4E00'], FK: ['#CFE0FF', '#1D4ED8'], UK: ['#E7D7FA', '#5B21B6'] };

/* ---------- entities ---------- */
const E = (id, x, y, w, module, title, sub, cols, notes = {}, extra = {}) => {
  const t = byName[id];
  const fk = new Set(t.fks.flatMap(f => f.cols));
  const uq = t.indexes.filter(i => i.unique);
  const rows = cols.map(c => {
    if (!t.columns.some(x => x.name === c)) throw new Error(`no column ${id}.${c}`);
    const badges = [];
    if (t.pk.includes(c)) badges.push('PK');
    if (fk.has(c)) badges.push('FK');
    for (const i of uq) if (i.cols.includes(c)) badges.push((i.cols.length > 1 ? 'UK1' : 'UK') + (i.filter ? '*' : ''));
    return { col: c, badges, note: notes[c] || '' };
  });
  for (const c of [...t.pk, ...fk]) if (!cols.includes(c)) throw new Error(`key column ${id}.${c} missing`);
  return { id, x, y, w, h: HEAD + rows.length * ROW + 4, module, title, sub, rows, ...extra };
};

const nodes = [
  E('Users', 70, 150, 310, 'identity', 'Users', null, ['Id', 'UserName', 'Email', 'EmailVerifiedAt', 'FirstName', 'LastName', 'RoleID', 'IsActive'], { RoleID: 'Admin / Trainer / Student' }),
  E('Students', 70, 460, 310, 'identity', 'Students', null, ['Id', 'UserId', 'GradeLevel', 'SchoolName', 'City', 'IsAccepted'], { IsAccepted: 'account approval' }),
  E('ProblemBankSubmissions', 70, 740, 310, 'work', 'Problem Bank Submissions', 'table: ProblemBankSubmissions', ['Id', 'ProblemId', 'StudentId', 'SolutionText', 'SolutionPhotoKey', 'SubmittedAt', 'IsPublished']),
  E('Trainers', 480, 150, 300, 'identity', 'Trainers', null, ['Id', 'UserId', 'Specialization', 'IsAccepted'], { IsAccepted: 'account approval' }),
  E('GroupStudents', 480, 390, 300, 'groups', 'Group Memberships', 'table: GroupStudents', ['Id', 'GroupId', 'StudentId', 'JoinDate']),
  E('ProblemStudents', 480, 660, 300, 'work', 'Contest Submissions', 'table: ProblemStudents', ['Id', 'ContestId', 'ProblemId', 'StudentId', 'SubmittedSolutionText', 'SubmittedSolutionPhotoKey', 'SubmittedAt', 'Score', 'Feedback', 'GradedAt', 'IsPublished'], { Score: 'grade' }),
  E('Groups', 880, 150, 290, 'groups', 'Training Groups', 'table: Groups', ['Id', 'TrainerId', 'Name', 'StartDate', 'IsArchived']),
  E('ContestStudents', 880, 390, 290, 'contests', 'ContestStudents (LEGACY)', 'not the source of participation', ['Id', 'ContestId', 'StudentId', 'Score', 'ProblemSolved'], {}, { legacy: true }),
  E('Problems', 880, 660, 290, 'problems', 'Problems', null, ['ID', 'TrainerID', 'OriginProblemId', 'VersionNumber', 'Title', 'Statement', 'Topic', 'Difficulty', 'Points', 'IsPublished', 'IsBankProblem', 'IsBankVisible'], { OriginProblemId: 'original' }),
  E('GroupContests', 1290, 150, 290, 'groups', 'Group Contest Assignments', 'table: GroupContests', ['Id', 'GroupId', 'ContestId', 'AddDate']),
  E('Contests', 1290, 390, 290, 'contests', 'Contests', null, ['Id', 'TrainerId', 'Title', 'Difficulty', 'StartAt', 'EndAt', 'Status', 'CancelledAt']),
  E('ContestProblem', 1290, 720, 290, 'contests', 'ContestProblem', 'junction: Contests ↔ Problems (M:N)', ['ContestsId', 'ProblemsID']),
  E('ProblemComments', 1290, 870, 290, 'work', 'Problem Comments', 'table: ProblemComments', ['Id', 'ProblemId', 'UserId', 'ParentCommentId', 'Body', 'CreatedAt']),
];
const N = Object.fromEntries(nodes.map(n => [n.id, n]));
const rowY = (id, col) => { const i = N[id].rows.findIndex(r => r.col === col); if (i < 0) throw new Error(id + '.' + col); return N[id].y + HEAD + i * ROW + 12; };

/* ---------- relationships: child.fkColumn, hand-routed points (parent end first), verb, label position ---------- */
const links = [];
const L = (child, col, pts, label, lx, ly) => {
  const t = byName[child];
  const f = t.fks.find(k => k.cols[0] === col);
  if (!f) throw new Error(`no FK ${child}.${col}`);
  const nullable = t.columns.find(c => c.name === col).nullable;
  const unique = t.indexes.some(i => i.unique && i.cols.length === 1 && i.cols[0] === col);
  links.push({ id: f.name, parent: f.refTable, child, col, pts, label, lx, ly, pStyle: nullable ? 'zeroOne' : 'one', cStyle: unique ? 'zeroOne' : 'zeroMany' });
};
const yTU = rowY('Trainers', 'UserId');
L('Trainers', 'UserId', [[380, yTU], [480, yTU]], 'has profile', 394, yTU - 20);
L('Students', 'UserId', [[225, 402], [225, 460]], 'has profile', 234, 423);
L('ProblemComments', 'UserId', [[70, 300], [38, 300], [38, 1060], [1250, 1060], [1250, rowY('ProblemComments', 'UserId')], [1290, rowY('ProblemComments', 'UserId')]], 'writes', 520, 1065);

const yG = rowY('Groups', 'TrainerId');
L('Groups', 'TrainerId', [[780, yG], [880, yG]], 'coaches', 804, yG - 20);
L('Contests', 'TrainerId', [[630, 150], [630, 128], [1608, 128], [1608, rowY('Contests', 'TrainerId')], [1580, rowY('Contests', 'TrainerId')]], 'owns', 1000, 108);
L('Problems', 'TrainerID', [[780, 275], [830, 275], [830, rowY('Problems', 'TrainerID')], [880, rowY('Problems', 'TrainerID')]], 'authors', 835, 637);

L('GroupStudents', 'GroupId', [[880, 300], [856, 300], [856, rowY('GroupStudents', 'GroupId')], [780, rowY('GroupStudents', 'GroupId')]], 'has', 798, 455);
L('GroupStudents', 'StudentId', [[380, rowY('GroupStudents', 'StudentId')], [480, rowY('GroupStudents', 'StudentId')]], 'joins', 410, rowY('GroupStudents', 'StudentId') - 20);
L('GroupContests', 'GroupId', [[1170, rowY('GroupContests', 'GroupId')], [1290, rowY('GroupContests', 'GroupId')]], 'is assigned', 1193, rowY('GroupContests', 'GroupId') - 20);
L('GroupContests', 'ContestId', [[1435, 390], [1435, 302]], 'assigned via', 1444, 338);

L('ContestStudents', 'ContestId', [[1290, rowY('ContestStudents', 'ContestId')], [1170, rowY('ContestStudents', 'ContestId')]], 'enrolled (legacy)', 1176, rowY('ContestStudents', 'ContestId') - 20);
L('ContestStudents', 'StudentId', [[380, 600], [930, 600], [930, 567]], 'enrolled (legacy)', 500, 580);
L('ContestProblem', 'ContestsId', [[1435, 642], [1435, 720]], 'includes', 1444, 672);
L('ContestProblem', 'ProblemsID', [[1170, rowY('ContestProblem', 'ProblemsID')], [1290, rowY('ContestProblem', 'ProblemsID')]], 'appears in', 1194, rowY('ContestProblem', 'ProblemsID') - 20);

L('ProblemStudents', 'ContestId', [[1290, 628], [700, 628], [700, 660]], 'receives', 1192, 608);
L('ProblemStudents', 'StudentId', [[380, 640], [430, 640], [430, rowY('ProblemStudents', 'StudentId')], [480, rowY('ProblemStudents', 'StudentId')]], 'submits', 374, 690);
L('ProblemStudents', 'ProblemId', [[880, rowY('ProblemStudents', 'ProblemId')], [780, rowY('ProblemStudents', 'ProblemId')]], 'answered by', 793, rowY('ProblemStudents', 'ProblemId') + 5);

L('ProblemBankSubmissions', 'StudentId', [[225, 662], [225, 740]], 'submits', 234, 690);
L('ProblemBankSubmissions', 'ProblemId', [[1025, 1012], [1025, 1032], [225, 1032], [225, 967]], 'practised by', 420, 1012);

L('ProblemComments', 'ProblemId', [[1170, 900], [1215, 900], [1215, rowY('ProblemComments', 'ProblemId')], [1290, rowY('ProblemComments', 'ProblemId')]], 'discussed in', 1173, 880);
L('Problems', 'OriginProblemId', [[1170, 686], [1214, 686], [1214, 734], [1170, 734]], 'version of', 1178, 740);
L('ProblemComments', 'ParentCommentId', [[1580, 892], [1622, 892], [1622, 940], [1580, 940]], 'replies to', 1548, 846);

/* every foreign key between the shown tables must be drawn exactly once */
const expected = nodes.flatMap(n => byName[n.id].fks.filter(f => N[f.refTable]).map(f => f.name)).sort();
if (expected.join() !== links.map(l => l.id).sort().join()) throw new Error('relationship set differs from schema');
for (const l of links) {
  const onBorder = (p, n) => (p[0] === n.x || p[0] === n.x + n.w) ? p[1] >= n.y && p[1] <= n.y + n.h : (p[1] === n.y || p[1] === n.y + n.h) && p[0] >= n.x && p[0] <= n.x + n.w;
  if (!onBorder(l.pts[0], N[l.parent]) || !onBorder(l.pts[l.pts.length - 1], N[l.child])) throw new Error('detached line ' + l.id);
}

/* ---------- legend and participation note ---------- */
const LEG = { x: 30, y: 1096, w: 990, h: 132 };
const NOTE = { x: 1040, y: 1096, w: 582, h: 132 };
const NOTATION = [['one', 'Exactly one (mandatory)'], ['zeroOne', 'Zero or one (optional)'], ['zeroMany', 'Zero or many']];
const KEYS = ['PK primary key  ·  FK foreign key  ·  UK unique', 'UK1 part of a composite unique key  ·  * filtered index', 'Dashed border: legacy table  ·  Selected attributes only'];
const NOTE_LINES = [
  ['bold', 'How contest participation is determined'],
  ['', 'Participants are the distinct students with at least one submission for the'],
  ['', 'contest in Contest Submissions (ProblemStudents).'],
  ['', 'ContestStudents is legacy: direct enrolment is retired, and it does not drive'],
  ['', 'participant counts or the leaderboard.'],
  ['', 'Eligibility: accepted, active student in a group assigned to the contest.'],
];

/* ---------- SVG ---------- */
const esc = s => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
const texts = []; // every text placed in the SVG, for the fit check
const txt = (x, y, s, size, extra = '', within = null) => { if (within) texts.push({ s, size, extra, within }); return `<text x="${x}" y="${y}" font-size="${size}" ${extra}>${esc(s)}</text>`; };
function glyph(p, q, kind, color) {
  const d = Math.hypot(q[0] - p[0], q[1] - p[1]) || 1, ux = (q[0] - p[0]) / d, uy = (q[1] - p[1]) / d;
  const at = (a, o) => [p[0] + ux * a - uy * o, p[1] + uy * a + ux * o];
  const ln = (a, b) => `<line x1="${a[0]}" y1="${a[1]}" x2="${b[0]}" y2="${b[1]}" stroke="${color}" stroke-width="1.7"/>`;
  const circ = a => { const c = at(a, 0); return `<circle cx="${c[0]}" cy="${c[1]}" r="4.5" fill="#FFFFFF" stroke="${color}" stroke-width="1.7"/>`; };
  if (kind === 'one') return ln(at(7, -7), at(7, 7)) + ln(at(12, -7), at(12, 7));
  if (kind === 'zeroOne') return ln(at(6, -7), at(6, 7)) + circ(14);
  return ln(at(10, 0), at(0, -7)) + ln(at(10, 0), at(0, 7)) + circ(15);
}
const badgeWidth = b => b.length * 7 + 6;

function buildSvg() {
  let s = `<svg xmlns="http://www.w3.org/2000/svg" width="${W}" height="${H}" viewBox="0 0 ${W} ${H}" font-family="${FONT}">\n<title>${esc(TITLE)}</title>\n<rect width="${W}" height="${H}" fill="#FFFFFF"/>\n`;
  s += txt(W / 2, 46, TITLE, F.title, 'font-weight="bold" text-anchor="middle" fill="#111111"');
  s += txt(W / 2, 74, subtitle, F.sub, 'text-anchor="middle" fill="#555555"');
  for (const l of links) {
    const color = COLORS[N[l.child].module].line, d = 'M' + l.pts.map(p => p.join(' ')).join(' L');
    const dash = l.child === 'ContestStudents' ? ' stroke-dasharray="7 4"' : '';
    s += `<path d="${d}" fill="none" stroke="#FFFFFF" stroke-width="7"/><path d="${d}" fill="none" stroke="${color}" stroke-width="1.7"${dash}/>`;
    s += glyph(l.pts[0], l.pts[1], l.pStyle, color) + glyph(l.pts[l.pts.length - 1], l.pts[l.pts.length - 2], l.cStyle, color) + '\n';
  }
  for (const n of nodes) {
    const c = COLORS[n.module];
    s += `<rect x="${n.x}" y="${n.y}" width="${n.w}" height="${n.h}" fill="#FFFFFF" stroke="${c.line}" stroke-width="1.6"${n.legacy ? ' stroke-dasharray="7 4"' : ''}/>`;
    s += `<rect x="${n.x}" y="${n.y}" width="${n.w}" height="${HEAD}" fill="${c.head}" stroke="${c.line}" stroke-width="1.6"${n.legacy ? ' stroke-dasharray="7 4"' : ''}/>`;
    s += txt(n.x + n.w / 2, n.y + (n.sub ? 22 : 30), n.title, F.entity, 'text-anchor="middle" font-weight="bold" fill="#111111"', n.w - 8);
    if (n.sub) s += txt(n.x + n.w / 2, n.y + 40, n.sub, F.table, 'text-anchor="middle" font-style="italic" fill="#333333"', n.w - 8);
    n.rows.forEach((r, i) => {
      const y = n.y + HEAD + i * ROW;
      if (i) s += `<line x1="${n.x + 1}" y1="${y}" x2="${n.x + n.w - 1}" y2="${y}" stroke="#E2E2E2"/>`;
      let bx = n.x + 6;
      for (const b of r.badges) {
        const st = BADGE[b.startsWith('UK') ? 'UK' : b], w = badgeWidth(b);
        s += `<rect x="${bx}" y="${y + 4}" width="${w}" height="17" rx="2" fill="${st[0]}"/>` + txt(bx + w / 2, y + 16.5, b, F.badge, `text-anchor="middle" font-weight="bold" fill="${st[1]}"`);
        bx += w + 3;
      }
      const pk = r.badges.includes('PK'), fk = r.badges.includes('FK');
      s += txt(n.x + BADGEW, y + 17.5, r.col, F.row, `${pk ? 'font-weight="bold" text-decoration="underline"' : ''} ${fk ? 'font-style="italic" fill="#1D4ED8"' : 'fill="#111111"'}`, n.w - BADGEW - 6);
      if (r.note) s += txt(n.x + n.w - 8, y + 17.5, r.note, F.note, 'text-anchor="end" font-style="italic" fill="#555555"');
    });
  }
  for (const l of links) s += txt(l.lx + 2, l.ly + 13, l.label, F.label, 'font-style="italic" fill="#222222"');

  s += `<rect x="${LEG.x}" y="${LEG.y}" width="${LEG.w}" height="${LEG.h}" rx="5" fill="#FCFCFC" stroke="#999999"/>`;
  s += txt(LEG.x + 14, LEG.y + 24, "Legend (Crow's Foot)", 16, 'font-weight="bold"', 200);
  NOTATION.forEach(([k, label], i) => {
    const y = LEG.y + 52 + i * 28;
    s += `<line x1="${LEG.x + 14}" y1="${y}" x2="${LEG.x + 66}" y2="${y}" stroke="#333333" stroke-width="1.7"/>` + glyph([LEG.x + 66, y], [LEG.x + 14, y], k, '#333333');
    s += txt(LEG.x + 76, y + 5, label, F.legend, '', 170);
  });
  Object.values(COLORS).forEach((c, i) => {
    const y = LEG.y + 16 + i * 22, x = LEG.x + 270;
    s += `<rect x="${x}" y="${y}" width="18" height="14" fill="${c.head}" stroke="${c.line}"/>` + txt(x + 26, y + 12, c.label, F.legend, '', 250);
  });
  KEYS.forEach((k, i) => { s += txt(LEG.x + 570, LEG.y + 46 + i * 28, k, F.legend, '', LEG.w - 580); });

  s += `<rect x="${NOTE.x}" y="${NOTE.y}" width="${NOTE.w}" height="${NOTE.h}" rx="5" fill="#FFF7EC" stroke="${COLORS.contests.line}" stroke-width="1.6"/>`;
  NOTE_LINES.forEach(([weight, line], i) => { s += txt(NOTE.x + 14, NOTE.y + 23 + i * 20, line, F.legend, weight ? 'font-weight="bold"' : '', NOTE.w - 24); });
  return s + '</svg>\n';
}
const subtitle = `Core domain · ${nodes.length} entities · ${links.length} relationships · SQL Server / EF Core 9 (model at migration ${schema.lastDesigner})`;

/* ---------- draw.io ---------- */
function buildDrawio() {
  const AR = { one: 'ERmandOne', zeroOne: 'ERzeroToOne', zeroMany: 'ERzeroToMany' };
  const cells = [];
  const v = (id, value, style, x, y, w, h, parent = '1') => cells.push(`<mxCell id="${id}" value="${esc(value)}" style="${style}" vertex="1" parent="${parent}"><mxGeometry x="${x}" y="${y}" width="${w}" height="${h}" as="geometry"/></mxCell>`);
  const text = (id, value, x, y, w, h, size, extra = '') => v(id, value, `text;html=1;align=left;verticalAlign=middle;fontFamily=Arial;fontSize=${size};${extra}`, x, y, w, h);
  text('title', `<b>${esc(TITLE)}</b>`, 0, 24, W, 32, F.title, 'align=center;');
  text('subtitle', esc(subtitle), 0, 62, W, 20, F.sub, 'align=center;fontColor=#555555;');
  for (const n of nodes) {
    const c = COLORS[n.module];
    const head = `<b>${esc(n.title)}</b>` + (n.sub ? `<br><i style="font-size:${F.table}px">${esc(n.sub)}</i>` : '');
    v(`t_${n.id}`, head, `shape=table;startSize=${HEAD};container=1;collapsible=0;childLayout=tableLayout;fixedRows=1;rowLines=1;columnLines=0;html=1;whiteSpace=wrap;align=center;fontFamily=Arial;fontSize=${F.entity};fillColor=${c.head};swimlaneFillColor=#FFFFFF;strokeColor=${c.line};${n.legacy ? 'dashed=1;' : ''}`, n.x, n.y, n.w, n.h);
    n.rows.forEach((r, i) => {
      const rid = `r_${n.id}_${r.col}`;
      v(rid, '', 'shape=tableRow;horizontal=0;startSize=0;swimlaneHead=0;swimlaneBody=0;fillColor=none;collapsible=0;dropTarget=0;points=[[0,0.5],[1,0.5]];portConstraint=eastwest;top=0;left=0;right=0;bottom=0;', 0, HEAD + i * ROW, n.w, ROW, `t_${n.id}`);
      const pk = r.badges.includes('PK'), fk = r.badges.includes('FK');
      const base = 'shape=partialRectangle;connectable=0;fillColor=none;top=0;left=0;bottom=0;right=0;overflow=hidden;html=1;fontFamily=Arial;';
      v(`${rid}_k`, r.badges.join(' '), base + `align=left;spacingLeft=4;fontSize=${F.badge};fontStyle=1;fontColor=${pk ? '#8A6400' : fk ? '#1D4ED8' : '#5B21B6'};`, 0, 0, BADGEW - 4, ROW, rid);
      const noteW = r.note ? Math.ceil(r.note.length * 6.6) + 12 : 0;
      v(`${rid}_n`, r.col, base + `align=left;spacingLeft=4;fontSize=${F.row};fontStyle=${(pk ? 5 : 0) | (fk ? 2 : 0)};fontColor=${fk ? '#1D4ED8' : '#111111'};`, BADGEW - 4, 0, n.w - BADGEW + 4 - noteW, ROW, rid);
      if (r.note) v(`${rid}_t`, r.note, base + `align=right;spacingRight=6;fontSize=${F.note};fontStyle=2;fontColor=#555555;`, n.w - noteW, 0, noteW, ROW, rid);
    });
  }
  const frac = (val, start, len) => +((val - start) / len).toFixed(4);
  for (const l of links) {
    const p = N[l.parent], c = N[l.child], a = l.pts[0], b = l.pts[l.pts.length - 1];
    const ends = `exitX=${frac(a[0], p.x, p.w)};exitY=${frac(a[1], p.y, p.h)};entryX=${frac(b[0], c.x, c.w)};entryY=${frac(b[1], c.y, c.h)};exitDx=0;exitDy=0;entryDx=0;entryDy=0;exitPerimeter=0;entryPerimeter=0;`;
    const inner = l.pts.slice(1, -1).map(q => `<mxPoint x="${q[0]}" y="${q[1]}"/>`).join('');
    cells.push(`<mxCell id="e_${l.id}" value="" style="edgeStyle=orthogonalEdgeStyle;rounded=0;html=1;jumpStyle=gap;jumpSize=8;startArrow=${AR[l.pStyle]};startFill=0;startSize=11;endArrow=${AR[l.cStyle]};endFill=0;endSize=11;strokeColor=${COLORS[c.module].line};strokeWidth=1.6;${c.legacy ? 'dashed=1;' : ''}${ends}" edge="1" parent="1" source="t_${p.id}" target="t_${c.id}"><mxGeometry relative="1" as="geometry"><Array as="points">${inner}</Array></mxGeometry></mxCell>`);
  }
  links.forEach((l, i) => text(`lab${i}`, l.label, l.lx, l.ly, Math.ceil(l.label.length * 6.8) + 6, 17, F.label, 'fontStyle=2;'));
  v('legend', '', 'rounded=1;arcSize=4;fillColor=#FCFCFC;strokeColor=#999999;', LEG.x, LEG.y, LEG.w, LEG.h);
  text('lg_t', "<b>Legend (Crow's Foot)</b>", LEG.x + 12, LEG.y + 8, 200, 22, 16);
  NOTATION.forEach(([k, label], i) => {
    const y = LEG.y + 52 + i * 28;
    cells.push(`<mxCell id="lg_e${i}" style="endArrow=${AR[k]};endFill=0;endSize=11;startArrow=none;strokeColor=#333333;html=1;" edge="1" parent="1"><mxGeometry relative="1" as="geometry"><mxPoint x="${LEG.x + 14}" y="${y}" as="sourcePoint"/><mxPoint x="${LEG.x + 66}" y="${y}" as="targetPoint"/></mxGeometry></mxCell>`);
    text(`lg_l${i}`, label, LEG.x + 74, y - 10, 184, 20, F.legend);
  });
  Object.values(COLORS).forEach((c, i) => {
    const y = LEG.y + 16 + i * 22, x = LEG.x + 270;
    v(`lg_s${i}`, '', `fillColor=${c.head};strokeColor=${c.line};`, x, y, 18, 14);
    text(`lg_m${i}`, esc(c.label), x + 24, y - 3, 260, 20, F.legend);
  });
  KEYS.forEach((k, i) => text(`lg_k${i}`, k, LEG.x + 568, LEG.y + 31 + i * 28, LEG.w - 574, 20, F.legend));
  v('note', '', `rounded=1;arcSize=4;fillColor=#FFF7EC;strokeColor=${COLORS.contests.line};strokeWidth=1.6;`, NOTE.x, NOTE.y, NOTE.w, NOTE.h);
  NOTE_LINES.forEach(([weight, line], i) => text(`note${i}`, weight ? `<b>${esc(line)}</b>` : esc(line), NOTE.x + 12, NOTE.y + 8 + i * 20, NOTE.w - 18, 20, F.legend));
  return `<mxfile host="app.diagrams.net">\n<diagram id="academic" name="Academic ERD">\n<mxGraphModel dx="1200" dy="800" grid="1" gridSize="10" guides="1" tooltips="1" connect="1" arrows="1" fold="1" page="1" pageScale="1" pageWidth="${W}" pageHeight="${H}" math="0" shadow="0" background="#FFFFFF">\n<root>\n<mxCell id="0"/>\n<mxCell id="1" parent="0"/>\n${cells.join('\n')}\n</root>\n</mxGraphModel>\n</diagram>\n</mxfile>\n`;
}

/* ---------- render and check ---------- */
(async () => {
  const browser = await puppeteer.launch({ executablePath: process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe', headless: true });
  const page = await browser.newPage();
  const svg = buildSvg();
  fs.writeFileSync(BASE + '.svg', svg);
  fs.writeFileSync(BASE + '.drawio', buildDrawio());
  await page.setViewport({ width: W, height: H, deviceScaleFactor: 3.5 });
  await page.setContent(`<html><body style="margin:0;background:#fff">${svg}</body></html>`);

  /* measured geometry of every rendered text, to catch overflow and collisions */
  const boxes = await page.evaluate(() => [...document.querySelectorAll('svg text')].map(t => { const b = t.getBBox(); return { s: t.textContent, x: b.x, y: b.y, w: b.width, h: b.height, italic: t.getAttribute('font-style') === 'italic', size: +t.getAttribute('font-size') }; }));
  const problems = [];
  for (const t of texts) { const b = boxes.find(b => b.s === t.s && b.size === t.size); if (b.w > t.within) problems.push(`too wide: "${t.s}" ${Math.round(b.w)} > ${t.within}`); }
  for (const n of nodes) for (const r of n.rows) if (r.note) {
    const [a, b] = [boxes.find(q => q.s === r.col && q.x >= n.x && q.x < n.x + n.w), boxes.find(q => q.s === r.note && q.x >= n.x && q.x < n.x + n.w)];
    if (a.x + a.w + 6 > b.x) problems.push(`note collides: ${n.id}.${r.col}`);
  }
  const segs = links.flatMap(l => l.pts.slice(1).map((b, i) => { const a = l.pts[i]; return { id: l.id, x1: Math.min(a[0], b[0]), x2: Math.max(a[0], b[0]), y1: Math.min(a[1], b[1]), y2: Math.max(a[1], b[1]), h: a[1] === b[1] }; }));
  const hit = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
  const labels = links.map(l => ({ ...boxes.find(b => b.italic && b.s === l.label && Math.abs(b.x - l.lx - 2) < 1 && Math.abs(b.y - l.ly) < 5), id: l.id }));
  const panels = [...nodes, LEG, NOTE];
  labels.forEach((l, i) => {
    const ink = { x: l.x, y: l.y + 2, w: l.w, h: l.h - 4 };
    if (panels.some(n => hit(ink, n))) problems.push('label on a box: ' + l.s);
    if (segs.some(g => hit(ink, { x: g.x1, y: g.y1, w: g.x2 - g.x1 + 0.1, h: g.y2 - g.y1 + 0.1 }))) problems.push('label on a line: ' + l.s + ' / ' + l.id);
    if (labels.slice(i + 1).some(m => hit(ink, m))) problems.push('labels collide: ' + l.s);
    if (l.x < 0 || l.x + l.w > W) problems.push('label off page: ' + l.s);
  });
  for (const g of segs) for (const n of panels) if (g.x1 < n.x + n.w - 1 && g.x2 > n.x + 1 && g.y1 < n.y + n.h - 1 && g.y2 > n.y + 1) problems.push(`line through box: ${g.id} / ${n.id || 'legend'}`);
  panels.forEach((a, i) => panels.slice(i + 1).forEach(b => { if (hit(a, b)) problems.push('boxes overlap: ' + (a.id || 'legend') + ' ' + (b.id || 'note')); }));
  let crossings = 0; const crossed = [];
  for (const h of segs.filter(s => s.h)) for (const v of segs.filter(s => !s.h))
    if (h.id !== v.id && v.x1 > h.x1 && v.x1 < h.x2 && h.y1 > v.y1 && h.y1 < v.y2) { crossings++; crossed.push(`${h.id} x ${v.id}`); }
  for (const h of segs) for (const g of segs) if (h.id < g.id && h.h === g.h && (h.h ? Math.abs(h.y1 - g.y1) < 8 && h.x1 < g.x2 && g.x1 < h.x2 : Math.abs(h.x1 - g.x1) < 8 && h.y1 < g.y2 && g.y1 < h.y2)) problems.push(`lines run together: ${h.id} / ${g.id}`);

  await page.screenshot({ path: BASE + '.png', clip: { x: 0, y: 0, width: W, height: H }, captureBeyondViewport: true });
  const fit = Math.min(404 / W, 280 / H);
  const fitted = svg.replace(/width="\d+" height="\d+" viewBox/, `width="${W * fit}mm" height="${H * fit}mm" viewBox`);
  await page.setContent(`<html><head><style>@page{size:420mm 297mm;margin:0}html,body{margin:0;padding:0}svg{display:block;margin:${(297 - H * fit) / 2}mm 0 0 ${(420 - W * fit) / 2}mm}</style></head><body>${fitted}</body></html>`);
  await page.pdf({ path: BASE + '.pdf', preferCSSPageSize: true, printBackground: true });
  await browser.close();

  console.log(`academic: ${nodes.length} entities, ${links.length} relationships, ${crossings} crossings, attribute text ${(F.row * fit * 2.8346).toFixed(1)} pt on A3 landscape, PNG ${W * 3.5}x${H * 3.5}`);
  crossed.forEach(c => console.log('  crossing', c));
  console.log('layout problems:', problems.length); problems.forEach(p => console.log('  ' + p));
  process.exit(problems.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });
