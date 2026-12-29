// Customer service. Modules never touch core.db directly; they get this API through ctx.core.customers.
const express = require('express');

const FIELDS = ['name', 'nickname', 'phone', 'id_card', 'address', 'note', 'rent_type'];
const RENT_TYPES = ['รายวัน', 'รายเดือน']; // ประเภทการเช่า ('' = ไม่ระบุ)
const clean = s => String(s ?? '').replace(/\s+/g, ' ').trim();
// normalise one field value (rent_type only accepts the known types)
const value = (f, v) => { const s = clean(v); return f === 'rent_type' ? (RENT_TYPES.includes(s) ? s : '') : s; };

function createCustomers(db) {
  const usageProviders = []; // modules register fn(customerId) -> [{module, label, count}]

  const api = {
    get: id => db.prepare('SELECT * FROM customers WHERE id = ?').get(id) || null,
    getMany(ids) {
      const uniq = [...new Set(ids.filter(Boolean).map(Number))];
      if (!uniq.length) return {};
      const rows = db.prepare(`SELECT * FROM customers WHERE id IN (${uniq.map(() => '?').join(',')})`).all(...uniq);
      return Object.fromEntries(rows.map(r => [r.id, r]));
    },
    search(q = '', limit = 50, rentType = '', group = '') {
      const like = `%${clean(q)}%`;
      const t = rentType === 'none' ? '' : value('rent_type', rentType);
      const where = ['(name LIKE ? OR nickname LIKE ? OR phone LIKE ?)'];
      const args = [like, like, like];
      if (rentType) { where.push('rent_type = ?'); args.push(t); }
      if (group === 'none') where.push("groups = ''");
      else if (group) { where.push('groups LIKE ?'); args.push(`%,${group},%`); }
      return db.prepare(`SELECT * FROM customers WHERE ${where.join(' AND ')} ORDER BY name LIMIT ?`).all(...args, limit);
    },
    create(data) {
      const d = Object.fromEntries(FIELDS.map(f => [f, value(f, data[f])]));
      if (!d.name) throw new Error('ต้องระบุชื่อลูกค้า');
      const r = db.prepare(`INSERT INTO customers (${FIELDS.join(',')}) VALUES (${FIELDS.map(() => '?').join(',')})`)
        .run(...FIELDS.map(f => d[f]));
      return api.get(r.lastInsertRowid);
    },
    findOrCreateByName(name) {
      const n = clean(name);
      if (!n) return null;
      return db.prepare('SELECT * FROM customers WHERE name = ? ORDER BY id LIMIT 1').get(n) || api.create({ name: n });
    },
    // Updates only the fields given (non-empty values); used by modules to keep customer details current.
    update(id, data) {
      const c = api.get(id);
      if (!c) return null;
      const keys = FIELDS.filter(f => f in data && clean(data[f]));
      if (keys.length) {
        db.prepare(`UPDATE customers SET ${keys.map(k => `${k} = ?`).join(', ')}, updated_at = datetime('now') WHERE id = ?`)
          .run(...keys.map(k => value(k, data[k])), id);
      }
      return api.get(id);
    },
    RENT_TYPES,
    // tag a customer as belonging to a module's group (e.g. 'rental'); safe to call repeatedly
    addGroup(id, key) {
      if (!id || !/^[a-z0-9_-]+$/.test(key)) return;
      db.prepare("UPDATE customers SET groups = CASE WHEN groups = '' THEN ',' || ? || ',' ELSE groups || ? || ',' END WHERE id = ? AND groups NOT LIKE ?")
        .run(key, key, id, `%,${key},%`);
    },
    registerUsage(fn) { usageProviders.push(fn); },
    usage(id) { return usageProviders.flatMap(fn => fn(id) || []).filter(u => u.count > 0); },
  };

  // replace all groups from the customer form: ['rental', 'rooms'] -> ',rental,rooms,'
  const setGroups = (id, list) => {
    const keys = [...new Set(list.map(String).filter(k => /^[a-z0-9_-]+$/.test(k)))];
    db.prepare('UPDATE customers SET groups = ? WHERE id = ?').run(keys.length ? `,${keys.join(',')},` : '', id);
  };

  const router = express.Router();
  router.get('/', (req, res) => res.json(api.search(req.query.q || '', Number(req.query.limit) || 500, String(req.query.type || ''), String(req.query.group || ''))));
  router.get('/:id', (req, res) => {
    const c = api.get(Number(req.params.id));
    if (!c) return res.status(404).json({ error: 'ไม่พบลูกค้า' });
    res.json({ ...c, usage: api.usage(c.id) });
  });
  router.post('/', (req, res) => {
    try {
      const c = api.create(req.body || {});
      if (Array.isArray(req.body?.groups)) setGroups(c.id, req.body.groups);
      res.json(api.get(c.id));
    } catch (e) { res.status(400).json({ error: e.message }); }
  });
  router.put('/:id', (req, res) => {
    const c = api.get(Number(req.params.id));
    if (!c) return res.status(404).json({ error: 'ไม่พบลูกค้า' });
    const d = { ...c, ...Object.fromEntries(FIELDS.filter(f => f in (req.body || {})).map(f => [f, value(f, req.body[f])])) };
    if (!d.name) return res.status(400).json({ error: 'ต้องระบุชื่อลูกค้า' });
    db.prepare(`UPDATE customers SET ${FIELDS.map(f => `${f} = ?`).join(', ')}, updated_at = datetime('now') WHERE id = ?`)
      .run(...FIELDS.map(f => d[f]), c.id);
    if (Array.isArray(req.body?.groups)) setGroups(c.id, req.body.groups);
    res.json(api.get(c.id));
  });
  router.delete('/:id', (req, res) => {
    const id = Number(req.params.id);
    const used = api.usage(id);
    if (used.length) return res.status(400).json({ error: 'ลูกค้านี้ถูกใช้งานอยู่: ' + used.map(u => `${u.label} (${u.count})`).join(', ') });
    db.prepare('DELETE FROM customers WHERE id = ?').run(id);
    res.json({ ok: true });
  });

  return { api, router };
}

module.exports = { createCustomers };
