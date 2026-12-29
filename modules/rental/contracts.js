// Long-term rental contracts. Form fields are stored as JSON in contracts.data;
// key columns are copied out for listing. Tenant/guarantor are linked to core customers.
const express = require('express');

const LESSOR_KEYS = ['written_at', 'lessor_name', 'lessor_reg_no', 'lessor_addr_no', 'lessor_moo', 'lessor_road', 'lessor_subdistrict',
  'lessor_district', 'lessor_province', 'lessor_rep_name', 'lessor_rep_id_card', 'bank_account_name', 'bank_account_no', 'bank_name',
  'pay_before_time', 'pay_every_days', 'payoff_days', 'proof_every_months', 'tires_times', 'battery12v_times', 'insurance_times',
  'late_penalty_per_day', 'late_max_days', 'transfer_cost_note'];

const addr = (d, p) => [d[p + 'addr_no'] && `เลขที่ ${d[p + 'addr_no']}`, d[p + 'moo'] && `หมู่ ${d[p + 'moo']}`, d[p + 'road'] && `ถนน ${d[p + 'road']}`,
  d[p + 'subdistrict'] && `ต.${d[p + 'subdistrict']}`, d[p + 'district'] && `อ.${d[p + 'district']}`, d[p + 'province'] && `จ.${d[p + 'province']}`].filter(Boolean).join(' ');

module.exports = function contracts({ db, router, core }) {
  const customers = core.customers;
  const getSetting = k => { const r = db.prepare('SELECT value FROM settings WHERE key = ?').get(k); return r ? JSON.parse(r.value) : null; };
  const setSetting = (k, v) => db.prepare('INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value').run(k, JSON.stringify(v));

  const load = id => {
    const r = db.prepare('SELECT * FROM contracts WHERE id = ?').get(id);
    if (!r) return null;
    return { ...r, data: JSON.parse(r.data || '{}') };
  };

  // Link (or create) a core customer for tenant/guarantor and fill in missing details.
  function syncCustomer(d, prefix, currentId) {
    const name = String(d[prefix + 'name'] || '').trim();
    if (!name) return null;
    let c = currentId ? customers.get(currentId) : null;
    if (!c || c.name !== name) c = customers.findOrCreateByName(name);
    customers.update(c.id, { id_card: d[prefix + 'id_card'], phone: d[prefix + 'phone'], address: addr(d, prefix) });
    customers.addGroup(c.id, 'rental');
    return c.id;
  }

  function save(id, body) {
    const d = body.data || {};
    const prev = id ? load(id) : null;
    if (id && !prev) throw new Error('ไม่พบสัญญา');
    const customerId = syncCustomer(d, 'tenant_', prev?.customer_id);
    const guarantorId = syncCustomer(d, 'guarantor_', prev?.guarantor_id);
    const row = {
      contract_no: String(d.contract_no || '').trim(),
      car_id: body.car_id ? Number(body.car_id) : null,
      customer_id: customerId, guarantor_id: guarantorId,
      start_date: d.start_date || null, end_date: d.end_date || null,
      rate: d.rate ? Number(String(d.rate).replace(/,/g, '')) || null : null,
      status: ['draft', 'active', 'closed'].includes(body.status) ? body.status : prev?.status || 'draft',
      data: JSON.stringify(d),
    };
    const keys = Object.keys(row);
    if (id) {
      db.prepare(`UPDATE contracts SET ${keys.map(k => `${k} = ?`).join(', ')}, updated_at = datetime('now') WHERE id = ?`).run(...keys.map(k => row[k]), id);
      return load(id);
    }
    const r = db.prepare(`INSERT INTO contracts (${keys.join(',')}) VALUES (${keys.map(() => '?').join(',')})`).run(...keys.map(k => row[k]));
    return load(r.lastInsertRowid);
  }

  const r = express.Router();
  const wrap = fn => (req, res) => { try { res.json(fn(req) ?? { ok: true }); } catch (e) { res.status(400).json({ error: e.message }); } };

  r.get('/', wrap(() => db.prepare(`SELECT c.id, c.contract_no, c.car_id, c.customer_id, c.start_date, c.end_date, c.rate, c.status, c.updated_at,
      json_extract(c.data, '$.tenant_name') AS tenant_name, json_extract(c.data, '$.plate') AS plate, cars.name AS car_name
    FROM contracts c LEFT JOIN cars ON cars.id = c.car_id ORDER BY c.id DESC`).all()));
  r.get('/defaults', wrap(() => getSetting('contract_defaults') || {}));
  r.put('/defaults', wrap(req => {
    const d = req.body || {};
    setSetting('contract_defaults', Object.fromEntries(LESSOR_KEYS.filter(k => k in d).map(k => [k, d[k]])));
    return getSetting('contract_defaults');
  }));
  r.get('/:id', wrap(req => { const c = load(Number(req.params.id)); if (!c) throw new Error('ไม่พบสัญญา'); return c; }));
  r.post('/', wrap(req => save(null, req.body || {})));
  r.put('/:id', wrap(req => save(Number(req.params.id), req.body || {})));
  r.delete('/:id', wrap(req => { db.prepare('DELETE FROM contracts WHERE id = ?').run(Number(req.params.id)); }));
  router.use('/contracts', r);

  customers.registerUsage(id => [{
    module: 'rental', label: 'สัญญาเช่า',
    count: db.prepare('SELECT COUNT(*) AS n FROM contracts WHERE customer_id = ? OR guarantor_id = ?').get(id, id).n,
  }]);
};
