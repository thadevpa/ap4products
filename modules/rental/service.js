// Data access for the rental module. Used by the HTTP routes and by the Excel import script.

// '' -> clear, '1,250' -> amount 1250, anything else -> text mark ('-', 'ศ', 'ฟ', ...)
function parseCell(raw) {
  if (raw == null) return null;
  if (typeof raw === 'number') return Number.isFinite(raw) ? { amount: raw, mark: null } : null;
  const s = String(raw).trim();
  if (!s) return null;
  const n = s.replace(/,/g, '');
  if (/^-?\d+(\.\d+)?$/.test(n)) return { amount: Number(n), mark: null };
  return { amount: null, mark: s.slice(0, 40) };
}

// "พิชา (810)*" -> { name: 'พิชา', rate: 810 }
function parseRenter(text) {
  const s = String(text ?? '').replace(/\s+/g, ' ').trim();
  const m = s.match(/\((\d+(?:\.\d+)?)\)/);
  const name = s.replace(/\(.*?\)/g, '').replace(/\*/g, '').replace(/\s+/g, ' ').trim();
  return { name: name === '-' ? '' : name, rate: m ? Number(m[1]) : null };
}

const { AMOUNT_COLUMN } = require('./car-history');

const daysIn = (y, m) => new Date(y, m, 0).getDate();
const TABLE = { income: ['income_rows', 'income_cells'], expense: ['expense_rows', 'expense_cells'] };

function createService(db, customers, tx) {
  const s = {
    parseCell, parseRenter, daysIn,

    // ---------- cars ----------
    listCars(all = true) {
      // latest tax / insurance / พ.ร.บ. expiry for the list's reminder columns
      return db.prepare(`SELECT cars.*,
          (SELECT MAX(expiry_date) FROM car_taxes WHERE car_id = cars.id AND expiry_date <> '') AS tax_expiry,
          (SELECT MAX(end_date) FROM car_insurances WHERE car_id = cars.id AND kind = 'ประกันภัย' AND end_date <> '') AS ins_expiry,
          (SELECT MAX(end_date) FROM car_insurances WHERE car_id = cars.id AND kind = 'พ.ร.บ.' AND end_date <> '') AS act_expiry
        FROM cars ${all ? '' : 'WHERE active = 1'} ORDER BY sort, id`).all();
    },
    getCar(id) {
      return s.listCars().find(c => c.id === id) || null;
    },
    saveCar(data, id) {
      const str = k => String(data[k] ?? '').trim();
      const conv = {
        code: () => str('code'), name: () => str('name'), plate: () => str('plate'), partner: () => str('partner'),
        cost_type: () => str('cost_type') || 'ค่างวด',
        default_rate: () => (data.default_rate === '' || data.default_rate == null ? null : Number(String(data.default_rate).replace(/,/g, '')) || null),
        sort: () => Number(data.sort) || 0, active: () => (data.active === false || data.active === 0 || data.active === '0' ? 0 : 1),
        note: () => str('note'),
        brand: () => str('brand'), model: () => str('model'), color: () => str('color'), reg_year: () => str('reg_year'),
        reg_date: () => (/^\d{4}-\d{2}-\d{2}$/.test(str('reg_date')) ? str('reg_date') : ''),
        plate_province: () => str('plate_province'), vin: () => str('vin').toUpperCase(), engine_no: () => str('engine_no').toUpperCase(),
      };
      // update: only the fields sent; create: every field (defaults for missing ones)
      const f = Object.fromEntries(Object.keys(conv).filter(k => !id || k in data).map(k => [k, conv[k]()]));
      if ((!id || 'name' in f) && !f.name) throw new Error('ต้องระบุชื่อรถ');
      const keys = Object.keys(f);
      if (id) {
        if (!keys.length) return s.getCar(id);
        db.prepare(`UPDATE cars SET ${keys.map(k => `${k} = ?`).join(', ')} WHERE id = ?`).run(...keys.map(k => f[k]), id);
        return s.getCar(id);
      }
      if (data.sort == null || data.sort === '') f.sort = (db.prepare('SELECT MAX(sort) AS m FROM cars').get().m || 0) + 1;
      const r = db.prepare(`INSERT INTO cars (${keys.join(',')}) VALUES (${keys.map(() => '?').join(',')})`).run(...keys.map(k => f[k]));
      return s.getCar(Number(r.lastInsertRowid));
    },
    deleteCar(id) {
      const used = db.prepare('SELECT (SELECT COUNT(*) FROM income_rows WHERE car_id = ?) + (SELECT COUNT(*) FROM expense_rows WHERE car_id = ?)'
        + ' + (SELECT COUNT(*) FROM car_taxes WHERE car_id = ?) + (SELECT COUNT(*) FROM car_insurances WHERE car_id = ?)'
        + ' + (SELECT COUNT(*) FROM car_maintenance WHERE car_id = ?) AS n').get(id, id, id, id, id).n;
      if (used) { db.prepare('UPDATE cars SET active = 0 WHERE id = ?').run(id); return { deactivated: true }; }
      db.prepare('DELETE FROM cars WHERE id = ?').run(id);
      return { deleted: true };
    },

    // ---------- month sheet ----------
    getMonth(year, month) {
      const load = kind => {
        const [rt, ct] = TABLE[kind];
        const rows = db.prepare(`SELECT * FROM ${rt} WHERE year = ? AND month = ? ORDER BY sort, id`).all(year, month);
        const cells = db.prepare(`SELECT c.* FROM ${ct} c JOIN ${rt} r ON r.id = c.row_id WHERE r.year = ? AND r.month = ?`).all(year, month);
        const byRow = {};
        for (const c of cells) (byRow[c.row_id] ||= {})[c.day] = { amount: c.amount, mark: c.mark };
        return rows.map(r => ({ ...r, cells: byRow[r.id] || {} }));
      };
      const income = load('income');
      const cust = customers.getMany(income.map(r => r.customer_id));
      for (const r of income) r.customer_name = cust[r.customer_id]?.name || r.renter_name;
      return { year, month, days: daysIn(year, month), cars: s.listCars(), income, expense: load('expense') };
    },

    nextSort(kind, year, month) {
      return (db.prepare(`SELECT MAX(sort) AS m FROM ${TABLE[kind][0]} WHERE year = ? AND month = ?`).get(year, month).m || 0) + 1;
    },

    addIncomeRow(year, month, data = {}) {
      const r = db.prepare('INSERT INTO income_rows (year, month, sort) VALUES (?, ?, ?)').run(year, month, data.sort ?? s.nextSort('income', year, month));
      return s.updateIncomeRow(r.lastInsertRowid, data);
    },
    updateIncomeRow(id, data) {
      const row = db.prepare('SELECT * FROM income_rows WHERE id = ?').get(id);
      if (!row) throw new Error('ไม่พบแถว');
      const next = { ...row };
      if ('car_id' in data) {
        next.car_id = data.car_id ? Number(data.car_id) : null;
        const car = next.car_id && db.prepare('SELECT default_rate FROM cars WHERE id = ?').get(next.car_id);
        if (car && next.rate == null && !('rate' in data)) next.rate = car.default_rate;
      }
      if ('renter_name' in data) {
        const p = parseRenter(data.renter_name);
        next.renter_name = p.name;
        next.customer_id = p.name ? customers.findOrCreateByName(p.name).id : null;
        if (next.customer_id) customers.addGroup(next.customer_id, 'rental');
        if (p.rate != null && !('rate' in data)) next.rate = p.rate;
      }
      if ('customer_id' in data && !('renter_name' in data)) {
        const c = data.customer_id ? customers.get(Number(data.customer_id)) : null;
        next.customer_id = c?.id ?? null; next.renter_name = c?.name ?? '';
      }
      if ('rate' in data) next.rate = data.rate === '' || data.rate == null ? null : Number(String(data.rate).replace(/,/g, '')) || null;
      for (const k of ['deposit', 'note']) if (k in data) next[k] = String(data[k] ?? '').trim();
      if ('sort' in data) next.sort = Number(data.sort) || 0;
      db.prepare('UPDATE income_rows SET car_id=?, customer_id=?, renter_name=?, rate=?, deposit=?, note=?, sort=? WHERE id=?')
        .run(next.car_id, next.customer_id, next.renter_name, next.rate, next.deposit, next.note, next.sort, id);
      return s.getRow('income', id);
    },

    addExpenseRow(year, month, data = {}) {
      const r = db.prepare('INSERT INTO expense_rows (year, month, sort) VALUES (?, ?, ?)').run(year, month, data.sort ?? s.nextSort('expense', year, month));
      return s.updateExpenseRow(r.lastInsertRowid, data);
    },
    updateExpenseRow(id, data) {
      const row = db.prepare('SELECT * FROM expense_rows WHERE id = ?').get(id);
      if (!row) throw new Error('ไม่พบแถว');
      const next = { ...row };
      if ('car_id' in data) {
        next.car_id = data.car_id ? Number(data.car_id) : null;
        if (next.car_id && !next.description && !('description' in data)) {
          next.description = db.prepare('SELECT cost_type FROM cars WHERE id = ?').get(next.car_id)?.cost_type || '';
          next.recurring = 1;
        }
      }
      for (const k of ['description', 'note']) if (k in data) next[k] = String(data[k] ?? '').trim();
      if ('recurring' in data) next.recurring = data.recurring ? 1 : 0;
      if ('sort' in data) next.sort = Number(data.sort) || 0;
      db.prepare('UPDATE expense_rows SET car_id=?, description=?, recurring=?, note=?, sort=? WHERE id=?')
        .run(next.car_id, next.description, next.recurring, next.note, next.sort, id);
      return s.getRow('expense', id);
    },

    getRow(kind, id) {
      const [rt, ct] = TABLE[kind];
      const row = db.prepare(`SELECT * FROM ${rt} WHERE id = ?`).get(id);
      if (!row) return null;
      row.cells = {};
      for (const c of db.prepare(`SELECT * FROM ${ct} WHERE row_id = ?`).all(id)) row.cells[c.day] = { amount: c.amount, mark: c.mark };
      if (kind === 'income') row.customer_name = (row.customer_id && customers.get(row.customer_id)?.name) || row.renter_name;
      return row;
    },
    deleteRow(kind, id) {
      db.prepare(`DELETE FROM ${TABLE[kind][0]} WHERE id = ?`).run(id);
    },

    // changes: [{ row_id, day, value }]
    setCells(kind, changes) {
      const [rt, ct] = TABLE[kind];
      const del = db.prepare(`DELETE FROM ${ct} WHERE row_id = ? AND day = ?`);
      const up = db.prepare(`INSERT INTO ${ct} (row_id, day, amount, mark) VALUES (?, ?, ?, ?)
                             ON CONFLICT(row_id, day) DO UPDATE SET amount = excluded.amount, mark = excluded.mark`);
      const exists = db.prepare(`SELECT 1 FROM ${rt} WHERE id = ?`);
      return tx(() => {
        let n = 0;
        const touched = new Set();
        for (const ch of changes) {
          const day = Number(ch.day), rowId = Number(ch.row_id);
          if (!(day >= 1 && day <= 31) || !exists.get(rowId)) continue;
          const v = parseCell(ch.value);
          if (v) up.run(rowId, day, v.amount, v.mark); else del.run(rowId, day);
          touched.add(rowId);
          n++;
        }
        if (kind === 'expense') for (const rowId of touched) s.writeBackHistory(rowId);
        return n;
      });
    },

    // an expense row made from a car history record (tax/insurance/maintenance): copy the sheet total back to the record
    writeBackHistory(rowId) {
      const src = db.prepare('SELECT source FROM expense_rows WHERE id = ?').get(rowId)?.source;
      const [name, recId] = String(src || '').split(':');
      const target = AMOUNT_COLUMN[name];
      if (!target) return;
      const total = db.prepare('SELECT SUM(amount) AS t FROM expense_cells WHERE row_id = ? AND amount IS NOT NULL').get(rowId).t;
      db.prepare(`UPDATE ${target[0]} SET ${target[1]} = ? WHERE id = ?`).run(total ?? null, Number(recId));
    },

    // Start a new month from the previous one: same cars/renters/rates, and recurring expenses with their amounts.
    copyFromPrevious(year, month) {
      const py = month === 1 ? year - 1 : year, pm = month === 1 ? 12 : month - 1;
      const has = db.prepare('SELECT (SELECT COUNT(*) FROM income_rows WHERE year=? AND month=?) + (SELECT COUNT(*) FROM expense_rows WHERE year=? AND month=?) AS n').get(year, month, year, month).n;
      if (has) throw new Error('เดือนนี้มีข้อมูลแล้ว คัดลอกได้เฉพาะเดือนที่ว่าง');
      const days = daysIn(year, month);
      return tx(() => {
        const inc = db.prepare('SELECT * FROM income_rows WHERE year=? AND month=? ORDER BY sort, id').all(py, pm);
        for (const r of inc) {
          db.prepare('INSERT INTO income_rows (year, month, car_id, customer_id, renter_name, rate, deposit, note, sort) VALUES (?,?,?,?,?,?,?,?,?)')
            .run(year, month, r.car_id, r.customer_id, r.renter_name, r.rate, r.deposit, '', r.sort);
        }
        const exp = db.prepare('SELECT * FROM expense_rows WHERE year=? AND month=? AND recurring = 1 ORDER BY sort, id').all(py, pm);
        for (const r of exp) {
          const nr = db.prepare('INSERT INTO expense_rows (year, month, car_id, description, recurring, note, sort) VALUES (?,?,?,?,1,?,?)')
            .run(year, month, r.car_id, r.description, '', r.sort);
          for (const c of db.prepare('SELECT * FROM expense_cells WHERE row_id = ? AND amount IS NOT NULL').all(r.id)) {
            db.prepare(`INSERT INTO expense_cells (row_id, day, amount) VALUES (?,?,?)
                        ON CONFLICT(row_id, day) DO UPDATE SET amount = amount + excluded.amount`)
              .run(nr.lastInsertRowid, Math.min(c.day, days), c.amount);
          }
        }
        return { income: inc.length, expense: exp.length, from: { year: py, month: pm } };
      });
    },

    // ---------- year summary (like sheet "2569") ----------
    getSummary(year) {
      const empty = () => Array(12).fill(0);
      const income = {}, expense = {}, general = {};
      for (const r of db.prepare(`SELECT r.month, r.car_id, SUM(c.amount) AS total FROM income_rows r JOIN income_cells c ON c.row_id = r.id
                                  WHERE r.year = ? AND c.amount IS NOT NULL GROUP BY r.month, r.car_id`).all(year)) {
        (income[r.car_id ?? 0] ||= empty())[r.month - 1] += r.total;
      }
      for (const r of db.prepare(`SELECT r.month, r.car_id, r.description, SUM(c.amount) AS total FROM expense_rows r JOIN expense_cells c ON c.row_id = r.id
                                  WHERE r.year = ? AND c.amount IS NOT NULL GROUP BY r.month, r.car_id, r.description`).all(year)) {
        if (r.car_id) (expense[r.car_id] ||= empty())[r.month - 1] += r.total;
        else (general[r.description || 'อื่นๆ'] ||= empty())[r.month - 1] += r.total;
      }
      const usedIds = new Set([...Object.keys(income), ...Object.keys(expense)].map(Number));
      const cars = s.listCars().filter(c => c.active || usedIds.has(c.id));
      // per-car expense detail by description, for drill-down
      const detail = db.prepare(`SELECT r.car_id, r.description, r.month, SUM(c.amount) AS total FROM expense_rows r JOIN expense_cells c ON c.row_id = r.id
                                 WHERE r.year = ? AND r.car_id IS NOT NULL AND c.amount IS NOT NULL GROUP BY r.car_id, r.description, r.month`).all(year);
      return { year, cars, income, expense, general, detail };
    },

    customerUsage(customerId) {
      const n = db.prepare('SELECT COUNT(*) AS n FROM income_rows WHERE customer_id = ?').get(customerId).n;
      return [{ module: 'rental', label: 'รถเช่า (แถวรายได้)', count: n }];
    },
  };
  return s;
}

module.exports = { createService, parseCell, parseRenter };
