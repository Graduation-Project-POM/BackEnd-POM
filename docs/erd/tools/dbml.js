const fs = require('fs');
const { Parser } = require('@dbml/core');
const schema = JSON.parse(fs.readFileSync(process.env.PMO_SCHEMA, 'utf8').replace(/^\uFEFF/, ''));
const OUT = process.env.PMO_BACKEND + '/docs/erd/PMO-ERD.dbml';
const NOTES = {
  'Users.RoleID': 'enum Role: 1=Admin, 2=Trainer, 3=Student (no Roles table)',
  'Users.Gender': 'enum Gender stored as string: Male, Female',
  'Contests.Status': 'enum ContestStatus: 1=Upcoming, 2=Running, 3=Ended, 4=Cancelled',
  'Contests.Difficulty': 'enum Difficulty: 1=Easy, 2=Medium, 3=Hard',
  'Problems.Difficulty': 'enum Difficulty: 1=Easy, 2=Medium, 3=Hard',
  'Gallery.Category': 'enum MediaCategory 1..7',
  'Gallery.AddedByUserId': 'logical reference to Users.Id (no FK)',
  'Gallery.PublishedByUserId': 'logical reference to Users.Id (no FK)',
  'Gallery.RefID': 'polymorphic logical reference, discriminated by RefType (no FK)',
  'Uploads.UploadedByUserId': 'logical reference to Users.Id (no FK)',
  'SystemSettings.UpdatedByUserId': 'logical reference to Users.Id (no FK)',
  'EmailOutbox.UserId': 'logical reference to Users.Id (no FK)',
  'EmailOutbox.UserTokenId': 'logical reference to UserTokens.Id (no FK)',
};
const q = s => `'${String(s).replace(/\\/g, '\\\\').replace(/'/g, "\\'")}'`;
const n = s => `"${s}"`;
let out = `// PMO platform database (SQL Server, EF Core 9). Generated from the model at migration ${schema.lastDesigner}.\n// Paste into https://dbdiagram.io or parse with @dbml/core.\n\nProject PMO {\n  database_type: 'SQL Server'\n}\n\n`;
for (const t of schema.model) {
  out += `Table ${n(t.name)} {\n`;
  for (const c of t.columns) {
    const a = [];
    if (t.pk.length === 1 && t.pk[0] === c.name) a.push('pk');
    if (c.identity) a.push('increment');
    a.push(c.nullable ? 'null' : 'not null');
    if (c.def != null) a.push(`default: ${c.def}`);
    if (NOTES[`${t.name}.${c.name}`]) a.push(`note: ${q(NOTES[`${t.name}.${c.name}`])}`);
    out += `  ${n(c.name)} ${n(c.type)} [${a.join(', ')}]\n`;
  }
  const idx = [];
  if (t.pk.length > 1) idx.push(`(${t.pk.map(n).join(', ')}) [pk]`);
  for (const i of t.indexes) {
    const cols = i.cols.length > 1 ? `(${i.cols.map(n).join(', ')})` : n(i.cols[0]);
    const a = [`name: ${q(i.name)}`];
    if (i.unique) a.push('unique');
    if (i.filter) a.push(`note: ${q('filtered: ' + i.filter)}`);
    idx.push(`${cols} [${a.join(', ')}]`);
  }
  if (idx.length) out += `\n  indexes {\n    ${idx.join('\n    ')}\n  }\n`;
  if (t.checks.length) out += `\n  Note: '''\n  Check constraints:\n${t.checks.map(c => `  ${c.name}: ${c.sql.replace(/'/g, "\\'")}`).join('\n')}\n  '''\n`;
  out += '}\n\n';
}
const DEL = { Cascade: 'cascade', Restrict: 'restrict', NoAction: 'no action' };
for (const t of schema.model) for (const f of t.fks) {
  const unique = t.indexes.some(i => i.unique && i.cols.length === 1 && f.cols.length === 1 && i.cols[0] === f.cols[0]);
  out += `Ref ${n(f.name)}: ${n(t.name)}.${n(f.cols[0])} ${unique ? '-' : '>'} ${n(f.refTable)}.${n(f.refCols[0])} [delete: ${DEL[f.onDelete]}]\n`;
}
fs.writeFileSync(OUT, out);
const db = new Parser().parse(out, 'dbml').schemas[0];
console.log(`dbml parsed: ${db.tables.length} tables, ${db.refs.length} refs`);
