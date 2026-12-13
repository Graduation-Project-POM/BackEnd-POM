/* Independent check: draw.io files against the CREATE script EF Core generates from the model. */
const fs = require('fs');
const OUT = process.env.PMO_BACKEND + '/docs/erd';
const sql = fs.readFileSync(process.env.PMO_SQL, 'utf8');
const tables = {}, fks = [];
for (const m of sql.matchAll(/CREATE TABLE \[(\w+)\] \(([\s\S]*?)\r?\n\);/g)) {
  const cols = {};
  for (const line of m[2].split(/\r?\n/)) {
    const c = line.match(/^\s*\[(\w+)\] (\S+?)(?: IDENTITY)? (NOT NULL|NULL)/);
    if (c) cols[c[1]] = `${c[2]} ${c[3]}`;
    const f = line.match(/CONSTRAINT \[(FK_\w+)\] FOREIGN KEY \(\[(\w+)\]\) REFERENCES \[(\w+)\]/);
    if (f) fks.push({ name: f[1], child: m[1], col: f[2], parent: f[3], nullable: null });
  }
  tables[m[1]] = cols;
}
for (const f of fks) f.nullable = !tables[f.child][f.col].endsWith('NOT NULL');
const errors = [];
const dec = s => s.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&amp;/g, '&');
function load(file) {
  const xml = fs.readFileSync(file, 'utf8');
  const cells = [...xml.matchAll(/<mxCell ([^>]*?)\/?>/g)].map(m => Object.fromEntries([...m[1].matchAll(/(\w+)="([^"]*)"/g)].map(a => [a[1], dec(a[2])])));
  const ids = new Set(cells.map(c => c.id));
  if (ids.size !== cells.length) errors.push(`${file}: duplicate cell ids`);
  for (const c of cells) for (const k of ['parent', 'source', 'target']) if (c[k] && !ids.has(c[k])) errors.push(`${file}: ${c.id} has unknown ${k}`);
  return Object.fromEntries(cells.map(c => [c.id, c]));
}
const complete = load(OUT + '/PMO-Complete-ERD.drawio');
const drawnTables = Object.keys(complete).filter(i => i.startsWith('t_')).map(i => i.slice(2));
if (drawnTables.sort().join() !== Object.keys(tables).sort().join()) errors.push('complete: table set differs');
for (const [t, cols] of Object.entries(tables)) {
  const rows = Object.keys(complete).filter(i => i.startsWith(`r_${t}_`) && complete[i].parent === `t_${t}`);
  if (rows.length !== Object.keys(cols).length) errors.push(`complete: ${t} has ${rows.length} rows, SQL has ${Object.keys(cols).length}`);
  for (const [c, spec] of Object.entries(cols)) {
    const r = `r_${t}_${c}`;
    const got = complete[r + '_t'] && `${complete[r + '_t'].value} ${complete[r + '_u'].value}`;
    if (got !== spec) errors.push(`complete: ${t}.${c} drawn "${got}", SQL "${spec}"`);
  }
}
const edges = Object.values(complete).filter(c => c.id.startsWith('e_'));
if (edges.length !== fks.length) errors.push(`complete: ${edges.length} edges, SQL has ${fks.length} FKs`);
for (const f of fks) {
  const e = complete['e_' + f.name];
  if (!e) { errors.push('missing ' + f.name); continue; }
  const self = f.parent === f.child;
  if (e.source !== 't_' + f.parent || !(e.target === (self ? 't_' + f.child : `r_${f.child}_${f.col}`))) errors.push(`${f.name}: wrong endpoints`);
  if (e.style.includes('startArrow=ERzeroToOne') !== f.nullable) errors.push(`${f.name}: parent optionality wrong`);
}
const academic = load(OUT + '/PMO-Academic-ERD.drawio');
const shown = Object.keys(academic).filter(i => i.startsWith('t_')).map(i => i.slice(2));
for (const i of Object.keys(academic).filter(i => i.startsWith('r_') && academic[i].parent.startsWith('t_'))) {
  const t = academic[i].parent.slice(2), c = i.slice(t.length + 3);
  if (!tables[t] || !(c in tables[t])) errors.push(`academic: ${t}.${c} is not in the SQL`);
}
const expectedFks = fks.filter(f => shown.includes(f.parent) && shown.includes(f.child));
const drawn = Object.values(academic).filter(c => c.id.startsWith('e_'));
if (drawn.length !== expectedFks.length) errors.push(`academic: ${drawn.length} edges, SQL has ${expectedFks.length} FKs among shown tables`);
for (const f of expectedFks) {
  const e = academic['e_' + f.name];
  if (!e || e.source !== 't_' + f.parent || e.target !== 't_' + f.child) errors.push(`academic: ${f.name} missing or wrong endpoints`);
  else if (e.style.includes('startArrow=ERzeroToOne') !== f.nullable) errors.push(`academic: ${f.name} parent optionality wrong`);
}
console.log(`academic: ${shown.length} entities, ${drawn.length} relationships`);
const all = [...fs.readdirSync(OUT), ...fs.readdirSync(OUT + '/modules').map(f => 'modules/' + f)].filter(f => f.endsWith('.drawio'));
all.forEach(f => load(OUT + '/' + f));
for (const f of all) for (const ext of ['svg', 'png', 'pdf']) {
  const p = `${OUT}/${f.replace(/drawio$/, ext)}`;
  const head = fs.existsSync(p) ? fs.readFileSync(p).subarray(0, 4).toString('latin1') : '';
  if (head !== { svg: '<svg', png: '\x89PNG', pdf: '%PDF' }[ext]) errors.push('bad or missing ' + p);
}
const optional = fks.filter(f => f.nullable).length;
console.log(`SQL: ${Object.keys(tables).length} tables, ${Object.values(tables).reduce((a, c) => a + Object.keys(c).length, 0)} columns, ${fks.length} FKs (${fks.length - optional} mandatory, ${optional} optional)`);
console.log(`${all.length} draw.io files checked; errors: ${errors.length}`);
errors.forEach(e => console.log('  ' + e));
process.exit(errors.length ? 1 : 0);
