// Per-car history: tax renewals (ประวัติการต่อภาษี), insurance / พ.ร.บ. (ประวัติประกัน) and maintenance (ประวัติการบำรุงรักษา).
// Each record with a date and an amount can be posted as an expense row on the month sheet of that date
// (expense_rows.source = '<kind>:<id>'). Editing the record moves/updates that row; editing the amount on the
// sheet writes it back to the record (see service.setCells); deleting the row on the sheet just unlinks it.
const express = require('express');

const isDate = v => /^\d{4}-\d{2}-\d{2}$/.test(v);
const date = v => (isDate(String(v ?? '').trim()) ? String(v).trim() : '');
const text = v => String(v ?? '').trim();
const money = v => (v === '' || v == null ? null : Number(String(v).replace(/,/g, '')) || 0);
const int = v => { const n = parseInt(String(v ?? '').replace(/[,\s]/g, ''), 10); return Number.isFinite(n) && n >= 0 ? n : null; };

const MAINT_KINDS = ['เช็คระยะ', 'เปลี่ยนน้ำมันเครื่อง', 'ยาง', 'แบตเตอรี่', 'เบรก', 'แอร์', 'ซ่อม', 'ทำสี/เคลมตัวถัง', 'ล้าง/ดูแลรถ', 'อื่นๆ'];

const KINDS = {
  taxes: {
    table: 'car_taxes', order: 't.expiry_date DESC, t.paid_date DESC, t.id DESC',
    fields: { paid_date: date, expiry_date: date, amount: money, note: text },
    expense: { date: r => r.paid_date, amount: r => r.amount, desc: () => 'ภาษี', note: r => (r.expiry_date ? `ต่อภาษี ถึง ${r.expiry_date}` : 'ต่อภาษี') },
  },
  insurances: {
    table: 'car_insurances', order: 't.end_date DESC, t.start_date DESC, t.id DESC',
    fields: {
      kind: v => (['ประกันภัย', 'พ.ร.บ.'].includes(v) ? v : 'ประกันภัย'),
      company: text, policy_no: text, coverage: text, start_date: date, end_date: date, premium: money, sum_insured: money, note: text,
    },
    expense: {
      date: r => r.start_date, amount: r => r.premium,
      desc: r => (r.kind === 'พ.ร.บ.' ? 'พ.ร.บ.' : 'ประกัน'),
      note: r => [r.company, r.coverage].filter(Boolean).join(' '),
    },
  },
  maintenance: {
    table: 'car_maintenance', order: 't.service_date DESC, t.id DESC',
    fields: {
      service_date: date, kind: v => (MAINT_KINDS.includes(v) ? v : (text(v) || 'อื่นๆ')),
      mileage: int, garage: text, description: text, amount: money, next_date: date, next_mileage: int, note: text,
    },
    expense: {
      date: r => r.service_date, amount: r => r.amount, desc: r => r.kind,
      note: r => [r.description, r.garage].filter(Boolean).join(' · ').slice(0, 200),
    },
  },
};

module.exports = function carHistory({ db, router, tx }) {
  const r = express.Router();
  const wrap = fn => (req, res) => { try { res.json(fn(req) ?? { ok: true }); } catch (e) { res.status(400).json({ error: e.message }); } };
  const kindOf = name => { const k = KINDS[name]; if (!k) throw new Error('ประเภทไม่ถูกต้อง'); return k; };
  const pick = (k, body, all) => Object.fromEntries(Object.entries(k.fields).filter(([f]) => all || f in body).map(([f, conv]) => [f, conv(body[f])]));

  const select = (k, name) => `SELECT t.*, e.id AS expense_id, e.year AS expense_year, e.month AS expense_month
    FROM ${k.table} t LEFT JOIN expense_rows e ON e.source = '${name}:' || t.id`;
  const list = (name, carId) => { const k = KINDS[name]; return db.prepare(`${select(k, name)} WHERE t.car_id = ? ORDER BY ${k.order}`).all(carId); };
  const getOne = (name, id) => db.prepare(`${select(KINDS[name], name)} WHERE t.id = ?`).get(id);

  const removeExpense = source => {
    const row = db.prepare('SELECT id FROM expense_rows WHERE source = ?').get(source);
    if (row) { db.prepare('DELETE FROM expense_cells WHERE row_id = ?').run(row.id); db.prepare('DELETE FROM expense_rows WHERE id = ?').run(row.id); }
  };

  // want: true = post/update the expense row, false = remove it, undefined = keep the current state,
  // 'auto' = post it when the record has a date and an amount
  function syncExpense(name, rec, want) {
    const spec = KINDS[name].expense;
    const source = `${name}:${rec.id}`;
    const ex = db.prepare('SELECT * FROM expense_rows WHERE source = ?').get(source);
    const d = spec.date(rec), amt = spec.amount(rec);
    const on = want === undefined ? !!ex : want === 'auto' ? !!(isDate(d) && amt) : !!want;
    if (!on) { removeExpense(source); return; }
    if (!isDate(d)) throw new Error('ต้องระบุวันที่ก่อน จึงจะบันทึกเป็นรายจ่ายได้');
    if (!amt) throw new Error('ต้องระบุจำนวนเงินก่อน จึงจะบันทึกเป็นรายจ่ายได้');
    const [y, m, day] = d.split('-').map(Number);
    let rowId = ex?.id;
    if (ex) {
      db.prepare('UPDATE expense_rows SET year = ?, month = ?, car_id = ?, description = ?, note = ? WHERE id = ?')
        .run(y, m, rec.car_id, spec.desc(rec), spec.note(rec), ex.id);
      db.prepare('DELETE FROM expense_cells WHERE row_id = ?').run(ex.id);
    } else {
      const sort = (db.prepare('SELECT MAX(sort) AS m FROM expense_rows WHERE year = ? AND month = ?').get(y, m).m || 0) + 1;
      rowId = Number(db.prepare('INSERT INTO expense_rows (year, month, car_id, description, recurring, note, sort, source) VALUES (?,?,?,?,0,?,?,?)')
        .run(y, m, rec.car_id, spec.desc(rec), spec.note(rec), sort, source).lastInsertRowid);
    }
    db.prepare('INSERT INTO expense_cells (row_id, day, amount) VALUES (?, ?, ?)').run(rowId, day, amt);
  }

  // everything the car detail page needs in one call
  r.get('/cars/:id/history', wrap(req => {
    const id = Number(req.params.id);
    return { taxes: list('taxes', id), insurances: list('insurances', id), maintenance: list('maintenance', id), maint_kinds: MAINT_KINDS };
  }));
  r.post('/cars/:id/:kind', wrap(req => {
    const name = req.params.kind;
    const k = kindOf(name);
    const carId = Number(req.params.id);
    if (!db.prepare('SELECT id FROM cars WHERE id = ?').get(carId)) throw new Error('ไม่พบรถ');
    const body = req.body || {};
    const f = pick(k, body, true);
    const keys = Object.keys(f);
    return tx(() => {
      const id = Number(db.prepare(`INSERT INTO ${k.table} (car_id, ${keys.join(',')}) VALUES (?, ${keys.map(() => '?').join(',')})`)
        .run(carId, ...keys.map(c => f[c])).lastInsertRowid);
      syncExpense(name, db.prepare(`SELECT * FROM ${k.table} WHERE id = ?`).get(id), 'to_expense' in body ? !!body.to_expense : 'auto');
      return getOne(name, id);
    });
  }));
  r.put('/car-history/:kind/:id', wrap(req => {
    const name = req.params.kind;
    const k = kindOf(name);
    const id = Number(req.params.id);
    const body = req.body || {};
    const f = pick(k, body, false);
    const keys = Object.keys(f);
    return tx(() => {
      if (keys.length) db.prepare(`UPDATE ${k.table} SET ${keys.map(c => `${c} = ?`).join(', ')} WHERE id = ?`).run(...keys.map(c => f[c]), id);
      const rec = db.prepare(`SELECT * FROM ${k.table} WHERE id = ?`).get(id);
      if (!rec) throw new Error('ไม่พบรายการ');
      syncExpense(name, rec, 'to_expense' in body ? !!body.to_expense : undefined);
      return getOne(name, id);
    });
  }));
  r.delete('/car-history/:kind/:id', wrap(req => {
    const name = req.params.kind;
    const k = kindOf(name);
    const id = Number(req.params.id);
    tx(() => { removeExpense(`${name}:${id}`); db.prepare(`DELETE FROM ${k.table} WHERE id = ?`).run(id); });
  }));
  router.use(r);
};

// amount column of each history table, for writing sheet edits back (service.setCells)
module.exports.AMOUNT_COLUMN = { taxes: ['car_taxes', 'amount'], insurances: ['car_insurances', 'premium'], maintenance: ['car_maintenance', 'amount'] };
