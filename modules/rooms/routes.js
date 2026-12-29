// Room rental API: buildings, rooms (+ tenant), meters, bills (invoice -> receipt), LINE, public share link.
const crypto = require('crypto');
const fs = require('fs');
const path = require('path');

const MONTHS = ['มกราคม', 'กุมภาพันธ์', 'มีนาคม', 'เมษายน', 'พฤษภาคม', 'มิถุนายน', 'กรกฎาคม', 'สิงหาคม', 'กันยายน', 'ตุลาคม', 'พฤศจิกายน', 'ธันวาคม'];
const ABBR = ['ม.ค.', 'ก.พ.', 'มี.ค.', 'เม.ย.', 'พ.ค.', 'มิ.ย.', 'ก.ค.', 'ส.ค.', 'ก.ย.', 'ต.ค.', 'พ.ย.', 'ธ.ค.'];
const METHODS = ['เงินสด', 'เช็ค', 'โอนเงิน', 'บัตรเครดิต'];
const RENT_TYPES = ['รายเดือน', 'รายวัน'];
const SETTING_KEYS = ['company_name', 'company_address', 'company_phone', 'company_tax_id', 'company_branch', 'seller', 'logo', 'stamp',
  'inv_prefix', 'rc_prefix', 'run_digits', 'water_rate', 'elec_rate', 'water_min', 'elec_min', 'due_day',
  'pay_method', 'pay_bank', 'pay_account_no', 'pay_account_name'];

const pad = n => String(n).padStart(2, '0');
const iso = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
const today = () => iso(new Date());
const isDate = s => typeof s === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(s);
const daysIn = (y, m) => new Date(y, m, 0).getDate();
const round2 = n => Math.round(Number(n) * 100) / 100;
const num = v => (v === '' || v == null ? null : Number(String(v).replace(/,/g, '')));
const numOrNull = v => { const n = num(v); return n == null || Number.isNaN(n) ? null : n; };
const text = v => String(v ?? '').trim();
const short = s => { const [y, m, d] = s.split('-').map(Number); return `${d} ${ABBR[m - 1]} ${String((y + 543) % 100).padStart(2, '0')}`; };
const thai = s => { if (!isDate(s)) return ''; const [y, m, d] = s.split('-').map(Number); return `${d} ${ABBR[m - 1]} ${y + 543}`; };
const fmtNum = n => Number(n).toLocaleString('en-US', { maximumFractionDigits: 2 });

module.exports = function rooms({ db, router, publicRouter, core, tx, dataDir }) {
  const customers = core.customers;
  const line = core.line;
  const wrap = fn => async (req, res) => { try { res.json((await fn(req)) ?? { ok: true }); } catch (e) { res.status(400).json({ error: e.message }); } };
  const ym = req => {
    const y = Number(req.params.year), m = Number(req.params.month);
    if (!(y >= 2000 && y <= 2200) || !(m >= 1 && m <= 12)) throw new Error('ปี/เดือนไม่ถูกต้อง');
    return [y, m];
  };

  // ---------- settings ----------
  const getSettings = () => {
    const r = db.prepare("SELECT value FROM settings WHERE key = 'rooms'").get();
    return { inv_prefix: 'RINV', rc_prefix: 'RREC', run_digits: 3, water_rate: 18, elec_rate: 8, water_min: 0, elec_min: 0, due_day: 5,
      pay_method: 'โอนเงิน', ...(r ? JSON.parse(r.value) : {}) };
  };
  function saveSettings(b) {
    const cur = getSettings();
    for (const k of SETTING_KEYS) if (k in b) cur[k] = b[k];
    for (const k of ['logo', 'stamp']) {
      if (cur[k] && !/^data:image\/(png|jpe?g|gif|webp);base64,/.test(cur[k])) throw new Error('ไฟล์รูปไม่ถูกต้อง');
      if (cur[k] && cur[k].length > 1_500_000) throw new Error('รูปใหญ่เกินไป');
    }
    for (const k of ['inv_prefix', 'rc_prefix']) {
      cur[k] = text(cur[k]);
      if (!/^[A-Za-z0-9\-_/]+$/.test(cur[k])) throw new Error('คำนำหน้าเลขที่ใช้ได้เฉพาะ A-Z 0-9 - _ /');
    }
    if (cur.inv_prefix === cur.rc_prefix) throw new Error('คำนำหน้าใบแจ้งหนี้และใบเสร็จต้องต่างกัน');
    cur.run_digits = Math.min(Math.max(Number(cur.run_digits) || 3, 1), 6);
    for (const k of ['water_rate', 'elec_rate', 'water_min', 'elec_min']) cur[k] = Math.max(numOrNull(cur[k]) || 0, 0);
    cur.due_day = Math.min(Math.max(Math.round(Number(cur.due_day) || 5), 1), 28);
    db.prepare("INSERT INTO settings (key, value) VALUES ('rooms', ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value").run(JSON.stringify(cur));
    return cur;
  }
  router.get('/settings', wrap(() => getSettings()));
  router.put('/settings', wrap(req => saveSettings(req.body || {})));

  // ---------- buildings ----------
  const listBuildings = () => db.prepare(`SELECT b.*, (SELECT COUNT(*) FROM rooms r WHERE r.building_id = b.id AND r.active = 1) AS room_count
    FROM buildings b ORDER BY b.sort, b.id`).all();
  router.get('/buildings', wrap(() => listBuildings()));
  function saveBuilding(id, b) {
    const f = { name: text(b.name), address: text(b.address), water_rate: numOrNull(b.water_rate), elec_rate: numOrNull(b.elec_rate),
      sort: Number(b.sort) || 0, note: text(b.note) };
    if (!f.name) throw new Error('ต้องระบุชื่ออาคาร');
    const keys = Object.keys(f);
    if (id) db.prepare(`UPDATE buildings SET ${keys.map(k => `${k} = ?`).join(', ')} WHERE id = ?`).run(...keys.map(k => f[k]), id);
    else {
      if (b.sort == null || b.sort === '') f.sort = (db.prepare('SELECT MAX(sort) AS m FROM buildings').get().m || 0) + 1;
      id = Number(db.prepare(`INSERT INTO buildings (${keys.join(',')}) VALUES (${keys.map(() => '?').join(',')})`).run(...keys.map(k => f[k])).lastInsertRowid);
    }
    return listBuildings().find(x => x.id === id);
  }
  router.post('/buildings', wrap(req => saveBuilding(null, req.body || {})));
  router.put('/buildings/:id', wrap(req => saveBuilding(Number(req.params.id), req.body || {})));
  router.delete('/buildings/:id', wrap(req => {
    const id = Number(req.params.id);
    if (db.prepare('SELECT COUNT(*) AS n FROM rooms WHERE building_id = ?').get(id).n) throw new Error('อาคารนี้ยังมีห้องอยู่ ลบห้องก่อน');
    db.prepare('DELETE FROM buildings WHERE id = ?').run(id);
  }));

  // ---------- rooms ----------
  // effective rates: room -> building -> settings
  function withRates(r, st = getSettings()) {
    const b = r.building_id ? db.prepare('SELECT * FROM buildings WHERE id = ?').get(r.building_id) : null;
    return {
      ...r, extras: JSON.parse(r.extras || '[]'), building_name: b?.name || '',
      eff_water_rate: r.water_rate ?? b?.water_rate ?? st.water_rate, eff_elec_rate: r.elec_rate ?? b?.elec_rate ?? st.elec_rate,
    };
  }
  function listRooms({ all = false, buildingId } = {}) {
    const st = getSettings();
    const rows = db.prepare(`SELECT r.* FROM rooms r JOIN buildings b ON b.id = r.building_id
      WHERE (? OR r.active = 1) AND (? IS NULL OR r.building_id = ?) ORDER BY b.sort, b.id, r.sort, r.name`).all(all ? 1 : 0, buildingId ?? null, buildingId ?? null);
    const cust = customers.getMany(rows.map(r => r.customer_id));
    return rows.map(r => ({ ...withRates(r, st), customer_name: cust[r.customer_id]?.name || '', customer_phone: cust[r.customer_id]?.phone || '' }));
  }
  const getRoom = id => listRooms({ all: true }).find(r => r.id === id) || null;
  router.get('/rooms', wrap(req => listRooms({ all: req.query.all === '1' })));
  router.get('/rooms/:id', wrap(req => { const r = getRoom(Number(req.params.id)); if (!r) throw new Error('ไม่พบห้อง'); return r; }));

  function saveRoom(id, b) {
    const prev = id ? db.prepare('SELECT * FROM rooms WHERE id = ?').get(id) : null;
    if (id && !prev) throw new Error('ไม่พบห้อง');
    const conv = {
      building_id: () => Number(b.building_id) || null, name: () => text(b.name), floor: () => text(b.floor),
      rent: () => numOrNull(b.rent), daily_rate: () => numOrNull(b.daily_rate), deposit: () => numOrNull(b.deposit),
      water_rate: () => numOrNull(b.water_rate), elec_rate: () => numOrNull(b.elec_rate),
      extras: () => JSON.stringify((Array.isArray(b.extras) ? b.extras : []).map(x => ({ label: text(x.label), amount: numOrNull(x.amount) || 0 })).filter(x => x.label)),
      rent_type: () => (RENT_TYPES.includes(b.rent_type) ? b.rent_type : 'รายเดือน'),
      move_in: () => (isDate(b.move_in) ? b.move_in : ''), move_out: () => (isDate(b.move_out) ? b.move_out : ''),
      active: () => (b.active === false || b.active === 0 || b.active === '0' ? 0 : 1), sort: () => Number(b.sort) || 0, note: () => text(b.note),
    };
    const f = Object.fromEntries(Object.keys(conv).filter(k => !id || k in b).map(k => [k, conv[k]()]));
    if ('name' in f && !f.name) throw new Error('ต้องระบุชื่อห้อง');
    if ('building_id' in f && !db.prepare('SELECT id FROM buildings WHERE id = ?').get(f.building_id)) throw new Error('เลือกอาคาร');

    // tenant: customer_id, or a typed name (find or create a core customer); '' clears (move out)
    if ('customer_id' in b || 'customer_name' in b) {
      let cid = Number(b.customer_id) || null;
      const nm = text(b.customer_name);
      if (!cid && nm) cid = customers.findOrCreateByName(nm).id;
      if (cid && !customers.get(cid)) throw new Error('ไม่พบลูกค้า');
      f.customer_id = cid;
      if (cid) {
        customers.addGroup(cid, 'rooms');
        const c = customers.get(cid);
        if (!c.rent_type) customers.update(cid, { rent_type: f.rent_type || prev?.rent_type || 'รายเดือน' });
        if (b.customer_phone) customers.update(cid, { phone: b.customer_phone });
      }
    }
    const keys = Object.keys(f);
    if (id) {
      if (keys.length) db.prepare(`UPDATE rooms SET ${keys.map(k => `${k} = ?`).join(', ')} WHERE id = ?`).run(...keys.map(k => f[k]), id);
    } else {
      if (b.sort == null || b.sort === '') f.sort = (db.prepare('SELECT MAX(sort) AS m FROM rooms WHERE building_id = ?').get(f.building_id).m || 0) + 1;
      const k2 = Object.keys(f);
      id = Number(db.prepare(`INSERT INTO rooms (${k2.join(',')}) VALUES (${k2.map(() => '?').join(',')})`).run(...k2.map(k => f[k])).lastInsertRowid);
    }
    return getRoom(id);
  }
  router.post('/rooms', wrap(req => saveRoom(null, req.body || {})));
  router.put('/rooms/:id', wrap(req => saveRoom(Number(req.params.id), req.body || {})));
  router.delete('/rooms/:id', wrap(req => {
    const id = Number(req.params.id);
    if (db.prepare('SELECT COUNT(*) AS n FROM bills WHERE room_id = ?').get(id).n) {
      db.prepare('UPDATE rooms SET active = 0 WHERE id = ?').run(id);
      return { deactivated: true };
    }
    db.prepare('DELETE FROM rooms WHERE id = ?').run(id);
    return { deleted: true };
  }));

  // ---------- meters ----------
  const PHOTO_DIR = path.join(dataDir, 'rooms', 'meter-photos');
  const prevYM = (y, m) => (m === 1 ? [y - 1, 12] : [y, m - 1]);
  const usage = (p, c) => (p == null || c == null ? null : round2(c - p));
  function meterSheet(y, m) {
    const [py, pm] = prevYM(y, m);
    const cur = Object.fromEntries(db.prepare('SELECT * FROM meters WHERE year = ? AND month = ?').all(y, m).map(r => [r.room_id, r]));
    const prev = Object.fromEntries(db.prepare('SELECT * FROM meters WHERE year = ? AND month = ?').all(py, pm).map(r => [r.room_id, r]));
    return listRooms().map(r => {
      const c = cur[r.id], p = prev[r.id];
      // previous reading defaults to last month's current reading
      const water_prev = c?.water_prev ?? p?.water_curr ?? null;
      const elec_prev = c?.elec_prev ?? p?.elec_curr ?? null;
      return {
        room_id: r.id, room: r.name, building_id: r.building_id, building: r.building_name, customer_name: r.customer_name, rent_type: r.rent_type,
        water_prev, water_curr: c?.water_curr ?? null, elec_prev, elec_curr: c?.elec_curr ?? null, read_date: c?.read_date || '',
        water_rate: r.eff_water_rate, elec_rate: r.eff_elec_rate, saved: !!c,
        water_photo: c?.water_photo || '', elec_photo: c?.elec_photo || '', water_src: c?.water_src || '', elec_src: c?.elec_src || '',
        // last month's usage, to flag unusual readings
        water_last_units: p ? usage(p.water_prev, p.water_curr) : null, elec_last_units: p ? usage(p.elec_prev, p.elec_curr) : null,
      };
    });
  }
  router.get('/meters/:year/:month', wrap(req => { const [y, m] = ym(req); return { year: y, month: m, rows: meterSheet(y, m), ai: !!core.ai?.isConfigured() }; }));

  function saveMeter(y, m, roomId, b) {
    if (!db.prepare('SELECT id FROM rooms WHERE id = ?').get(roomId)) throw new Error('ไม่พบห้อง');
    const old = db.prepare('SELECT * FROM meters WHERE room_id = ? AND year = ? AND month = ?').get(roomId, y, m);
    const sheet = old ? null : meterSheet(y, m).find(x => x.room_id === roomId);
    const pick = k => (k in b ? numOrNull(b[k]) : old ? old[k] : sheet?.[k] ?? null);
    const keep = k => (k in b ? String(b[k] || '') : old?.[k] || '');
    const row = { water_prev: pick('water_prev'), water_curr: pick('water_curr'), elec_prev: pick('elec_prev'), elec_curr: pick('elec_curr'),
      read_date: isDate(b.read_date) ? b.read_date : old?.read_date || today(),
      water_photo: keep('water_photo'), elec_photo: keep('elec_photo'),
      water_src: 'water_curr' in b ? (b.water_src === 'ai' ? 'ai' : '') : old?.water_src || '',
      elec_src: 'elec_curr' in b ? (b.elec_src === 'ai' ? 'ai' : '') : old?.elec_src || '' };
    const keys = Object.keys(row);
    db.prepare(`INSERT INTO meters (room_id, year, month, ${keys.join(', ')}) VALUES (?, ?, ?, ${keys.map(() => '?').join(', ')})
      ON CONFLICT(room_id, year, month) DO UPDATE SET ${keys.map(k => `${k} = excluded.${k}`).join(', ')}`)
      .run(roomId, y, m, ...keys.map(k => row[k]));
    return meterSheet(y, m).find(x => x.room_id === roomId);
  }
  router.put('/meters/:year/:month/:roomId', wrap(req => {
    const [y, m] = ym(req);
    const b = { ...(req.body || {}) };
    delete b.water_photo; delete b.elec_photo; // photos only via the photo endpoint
    return saveMeter(y, m, Number(req.params.roomId), b);
  }));

  // upload a meter photo: stores it with the month's reading, then asks AI to read it (the value is NOT saved;
  // the page fills it in and the user confirms)
  router.post('/meters/:year/:month/:roomId/photo', wrap(async req => {
    const [y, m] = ym(req);
    const roomId = Number(req.params.roomId);
    const kind = req.body?.kind === 'elec' ? 'elec' : 'water';
    const img = /^data:image\/(jpeg|png|webp);base64,([A-Za-z0-9+/=]+)$/.exec(String(req.body?.image || ''));
    if (!img) throw new Error('ไฟล์รูปไม่ถูกต้อง');
    const buf = Buffer.from(img[2], 'base64');
    if (buf.length > 4_000_000) throw new Error('รูปใหญ่เกินไป');
    fs.mkdirSync(PHOTO_DIR, { recursive: true });
    const file = `${y}${pad(m)}-r${roomId}-${kind}-${Date.now().toString(36)}.${img[1] === 'jpeg' ? 'jpg' : img[1]}`;
    fs.writeFileSync(path.join(PHOTO_DIR, file), buf);
    const row = saveMeter(y, m, roomId, { [`${kind}_photo`]: file });
    let reading = null, ai_error = '';
    if (req.body?.read !== false) {
      try { reading = await core.ai.readMeter(req.body.image, { kind, prev: row[`${kind}_prev`] }); }
      catch (e) { ai_error = e.message; }
    }
    return { row, reading, ai_error };
  }));
  router.get('/meter-photo/:file', (req, res) => {
    const f = String(req.params.file);
    if (!/^\d{6}-r\d+-(water|elec)-[a-z0-9]+\.(jpg|png|webp)$/.test(f)) return res.status(404).end();
    const p = path.join(PHOTO_DIR, f);
    if (!fs.existsSync(p)) return res.status(404).end();
    res.set('Cache-Control', 'private, max-age=86400');
    res.sendFile(p);
  });

  // ---------- bills ----------
  const load = id => {
    const r = db.prepare('SELECT * FROM bills WHERE id = ?').get(id);
    return r ? { ...r, items: JSON.parse(r.items || '[]'), payment: JSON.parse(r.payment || '{}') } : null;
  };
  const total = items => round2(items.reduce((s, it) => s + round2(Number(it.qty) * Number(it.unit_price)), 0));
  function nextNo(prefix, y, m, col) {
    const st = getSettings();
    const base = prefix + y + pad(m);
    let max = 0;
    for (const r of db.prepare(`SELECT ${col} AS no FROM bills WHERE substr(${col}, 1, ?) = ?`).all(base.length, base)) {
      const n = Number(String(r.no).slice(base.length)); if (Number.isFinite(n)) max = Math.max(max, n);
    }
    return base + String(max + 1).padStart(st.run_digits, '0');
  }
  const dueDate = (y, m, st) => { const [ny, nm] = m === 12 ? [y + 1, 1] : [y, m + 1]; return `${ny}-${pad(nm)}-${pad(st.due_day)}`; };

  // the charges for one room in one month, from the room record + meter readings
  function draftItems(room, y, m, st) {
    const items = [];
    const monthLabel = `${MONTHS[m - 1]} ${y + 543}`;
    const last = `${y}-${pad(m)}-${pad(daysIn(y, m))}`, first = `${y}-${pad(m)}-01`;
    if (room.rent_type === 'รายวัน') {
      // nights inside this month: from max(move_in, 1st) up to min(move_out, last day + 1)
      const from = room.move_in && room.move_in > first ? room.move_in : first;
      const endEx = room.move_out && room.move_out <= last ? room.move_out : iso(new Date(y, m, 1));
      const nights = Math.max(0, Math.round((Date.parse(endEx) - Date.parse(from)) / 864e5));
      if (nights) items.push({ description: `ค่าเช่าห้อง ${room.name} รายวัน (${short(from)} - ${short(endEx)}, ${nights} คืน)`, qty: nights, unit_price: room.daily_rate || 0 });
    } else if (room.rent) {
      items.push({ description: `ค่าเช่าห้อง ${room.name} ประจำเดือน ${monthLabel}`, qty: 1, unit_price: room.rent });
    }
    const mt = db.prepare('SELECT * FROM meters WHERE room_id = ? AND year = ? AND month = ?').get(room.id, y, m);
    const util = (label, prev, curr, rate, min) => {
      if (prev == null || curr == null) return;
      const units = round2(curr - prev);
      if (units < 0) throw new Error(`มิเตอร์${label}ห้อง ${room.name} เลขครั้งนี้น้อยกว่าครั้งก่อน`);
      const amount = round2(units * rate);
      if (min && amount < min) items.push({ description: `ค่า${label} (${fmtNum(prev)} - ${fmtNum(curr)} = ${fmtNum(units)} หน่วย) คิดขั้นต่ำ`, qty: 1, unit_price: min });
      else if (units > 0) items.push({ description: `ค่า${label} (${fmtNum(prev)} - ${fmtNum(curr)} = ${fmtNum(units)} หน่วย)`, qty: units, unit_price: rate });
    };
    if (mt) {
      util('น้ำ', mt.water_prev, mt.water_curr, room.eff_water_rate, st.water_min);
      util('ไฟ', mt.elec_prev, mt.elec_curr, room.eff_elec_rate, st.elec_min);
    }
    for (const x of room.extras || []) if (x.amount) items.push({ description: x.label, qty: 1, unit_price: x.amount });
    return items;
  }

  function createBill(room, y, m, opts = {}) {
    if (!room.customer_id) return { skipped: true, reason: 'ห้องว่าง' };
    if (db.prepare("SELECT id FROM bills WHERE room_id = ? AND year = ? AND month = ? AND status <> 'void'").get(room.id, y, m)) return { skipped: true, reason: 'ออกแล้ว' };
    const st = getSettings();
    const items = draftItems(room, y, m, st);
    if (!items.length) return { skipped: true, reason: 'ไม่มีรายการ' };
    const c = customers.get(room.customer_id);
    const issue = isDate(opts.issue_date) ? opts.issue_date : today();
    const rec = {
      doc_no: nextNo(st.inv_prefix, y, m, 'doc_no'), year: y, month: m, room_id: room.id, building_id: room.building_id,
      room_label: `${room.building_name} ห้อง ${room.name}`, customer_id: room.customer_id, customer_name: c?.name || '',
      customer_address: c?.address || '', customer_tax_id: c?.id_card || '', customer_phone: c?.phone || '', rent_type: room.rent_type,
      issue_date: issue, due_date: dueDate(y, m, st), items: JSON.stringify(items), total: total(items), note: '',
      payment: JSON.stringify({ paid: false, method: st.pay_method || 'โอนเงิน', bank: st.pay_bank || '', ref: '', date: '', amount: '' }), status: 'issued',
    };
    const keys = Object.keys(rec);
    return { id: Number(db.prepare(`INSERT INTO bills (${keys.join(',')}) VALUES (${keys.map(() => '?').join(',')})`).run(...keys.map(k => rec[k])).lastInsertRowid) };
  }

  const summary = r => {
    const p = typeof r.payment === 'string' ? JSON.parse(r.payment || '{}') : r.payment || {};
    const od = !p.paid && r.status === 'issued' && r.due_date && r.due_date < today() ? Math.round((Date.parse(today()) - Date.parse(r.due_date)) / 864e5) : 0;
    return { id: r.id, doc_no: r.doc_no, receipt_no: r.receipt_no, year: r.year, month: r.month, room_id: r.room_id, room_label: r.room_label,
      customer_id: r.customer_id, customer_name: r.customer_name, issue_date: r.issue_date, due_date: r.due_date, total: r.total, status: r.status,
      paid: !!p.paid, paid_date: p.date || '', overdue_days: od, line_sent_at: r.line_sent_at, reminded_at: r.reminded_at, remind_count: r.remind_count };
  };
  const lineInfo = () => ({ configured: line.isConfigured(), public_url: line.publicUrl() || '' });

  router.get('/bills/month/:year/:month', wrap(req => {
    const [y, m] = ym(req);
    const st = getSettings();
    const bills = db.prepare('SELECT * FROM bills WHERE year = ? AND month = ? ORDER BY doc_no').all(y, m).map(summary);
    const meters = Object.fromEntries(db.prepare('SELECT * FROM meters WHERE year = ? AND month = ?').all(y, m).map(r => [r.room_id, r]));
    const rooms = listRooms().map(r => {
      let preview = null, error = '';
      try { preview = r.customer_id ? total(draftItems(r, y, m, st)) : null; } catch (e) { error = e.message; }
      const mt = meters[r.id];
      return { id: r.id, name: r.name, building_id: r.building_id, building_name: r.building_name, customer_id: r.customer_id, customer_name: r.customer_name,
        rent_type: r.rent_type, rent: r.rent, daily_rate: r.daily_rate, preview, error,
        meter_done: !!(mt && mt.water_curr != null && mt.elec_curr != null), bills: bills.filter(b => b.room_id === r.id) };
    });
    return { year: y, month: m, rooms, bills, next_no: nextNo(st.inv_prefix, y, m, 'doc_no'), links: line.linksOf(rooms.map(r => r.customer_id)), line: lineInfo() };
  }));
  router.post('/bills/month/:year/:month/generate', wrap(req => {
    const [y, m] = ym(req);
    const b = req.body || {};
    const want = Array.isArray(b.room_ids) && b.room_ids.length ? new Set(b.room_ids.map(Number)) : null;
    return tx(() => {
      const created = [], skipped = [];
      for (const room of listRooms()) {
        if (want && !want.has(room.id)) continue;
        const r = createBill(room, y, m, b);
        if (r.skipped) skipped.push({ room: room.name, reason: r.reason }); else created.push(r.id);
      }
      return { created, skipped };
    });
  }));
  router.get('/bills/overdue', wrap(() => {
    const list = db.prepare("SELECT * FROM bills WHERE status = 'issued' AND due_date < ? ORDER BY due_date, doc_no").all(today()).map(summary).filter(x => !x.paid);
    return { bills: list, links: line.linksOf(list.map(x => x.customer_id)), line: lineInfo() };
  }));
  router.get('/bills', wrap(req => {
    const ids = String(req.query.ids || '').split(',').map(Number).filter(Boolean);
    return ids.map(load).filter(Boolean);
  }));

  const detail = x => ({ ...x, line_link: x.customer_id ? line.linkOf(x.customer_id) : null,
    share_url: x.share_token ? line.publicUrl(`/m/rooms/bill-print.html?t=${x.share_token}`) : null });
  router.get('/bills/:id', wrap(req => { const x = load(Number(req.params.id)); if (!x) throw new Error('ไม่พบเอกสาร'); return detail(x); }));

  function updateBill(id, b) {
    const prev = load(id);
    if (!prev) throw new Error('ไม่พบเอกสาร');
    const items = Array.isArray(b.items)
      ? b.items.map(it => ({ description: String(it.description ?? '').slice(0, 500), qty: numOrNull(it.qty) || 0, unit_price: numOrNull(it.unit_price) || 0 }))
        .filter(it => it.description.trim() || it.qty || it.unit_price)
      : prev.items;
    const p = { ...prev.payment, ...(b.payment || {}) };
    const payment = { paid: !!p.paid, method: METHODS.includes(p.method) ? p.method : '', bank: text(p.bank), ref: text(p.ref),
      date: isDate(p.date) ? p.date : '', amount: p.amount === '' || p.amount == null ? '' : numOrNull(p.amount) || 0 };
    const str = k => (b[k] != null ? text(b[k]) : prev[k]);
    const docNo = str('doc_no');
    if (!docNo) throw new Error('กรุณากรอกเลขที่');
    if (db.prepare('SELECT id FROM bills WHERE doc_no = ? AND id <> ?').get(docNo, id)) throw new Error(`เลขที่ ${docNo} ถูกใช้แล้ว`);
    let receiptNo = b.receipt_no != null ? text(b.receipt_no) || null : prev.receipt_no;
    // first time it is marked paid: give it a receipt number
    if (payment.paid && !receiptNo) receiptNo = nextNo(getSettings().rc_prefix, prev.year, prev.month, 'receipt_no');
    if (receiptNo && db.prepare('SELECT id FROM bills WHERE receipt_no = ? AND id <> ?').get(receiptNo, id)) throw new Error(`เลขที่ใบเสร็จ ${receiptNo} ถูกใช้แล้ว`);
    const row = {
      doc_no: docNo, receipt_no: receiptNo, customer_name: str('customer_name'), customer_address: str('customer_address'),
      customer_tax_id: str('customer_tax_id'), customer_phone: str('customer_phone'), room_label: str('room_label'),
      issue_date: isDate(b.issue_date) ? b.issue_date : prev.issue_date, due_date: isDate(b.due_date) ? b.due_date : prev.due_date,
      items: JSON.stringify(items), total: total(items), note: str('note'), payment: JSON.stringify(payment),
      status: ['issued', 'void'].includes(b.status) ? b.status : prev.status,
    };
    const keys = Object.keys(row);
    db.prepare(`UPDATE bills SET ${keys.map(k => `${k} = ?`).join(', ')}, updated_at = datetime('now') WHERE id = ?`).run(...keys.map(k => row[k]), id);
    return load(id);
  }
  router.put('/bills/:id', wrap(req => detail(updateBill(Number(req.params.id), req.body || {}))));
  // quick "money received" = issue the receipt
  router.post('/bills/:id/pay', wrap(req => {
    const x = load(Number(req.params.id));
    if (!x) throw new Error('ไม่พบเอกสาร');
    if (x.status === 'void') throw new Error('เอกสารถูกยกเลิก');
    const b = req.body || {};
    return detail(updateBill(x.id, { payment: { ...x.payment, paid: true, date: isDate(b.date) ? b.date : today(), amount: x.total,
      ...(b.method ? { method: b.method } : {}), ...(b.ref != null ? { ref: b.ref } : {}) } }));
  }));
  router.delete('/bills/:id', wrap(req => { db.prepare('DELETE FROM bills WHERE id = ?').run(Number(req.params.id)); }));

  // ---------- share link + LINE ----------
  const ensureToken = x => {
    if (!x.share_token) {
      x.share_token = crypto.randomBytes(18).toString('base64url');
      db.prepare('UPDATE bills SET share_token = ? WHERE id = ?').run(x.share_token, x.id);
    }
    return x.share_token;
  };
  const shareUrl = x => {
    const url = line.publicUrl(`/m/rooms/bill-print.html?t=${ensureToken(x)}`);
    if (!url || !/^https:\/\//.test(url)) throw new Error('ต้องตั้ง "URL สาธารณะ" แบบ https ในหน้า ตั้งค่าระบบ › LINE ก่อน');
    return url;
  };
  router.post('/bills/:id/share', wrap(req => { const x = load(Number(req.params.id)); if (!x) throw new Error('ไม่พบเอกสาร'); return { url: shareUrl(x) }; }));

  function message(x, kind, url) {
    const st = getSettings();
    const paid = !!x.payment?.paid;
    const reminder = kind === 'reminder';
    const late = x.due_date && x.due_date < today() ? Math.round((Date.parse(today()) - Date.parse(x.due_date)) / 864e5) : 0;
    const title = reminder ? 'แจ้งเตือนค้างชำระ' : paid ? 'ใบเสร็จรับเงิน' : 'ใบแจ้งหนี้';
    const color = reminder ? '#D93025' : paid ? '#1E8E3E' : '#1A73E8';
    const rows = [
      ['เลขที่', paid && !reminder && x.receipt_no ? x.receipt_no : x.doc_no],
      ['ห้อง', x.room_label], ['ผู้เช่า', x.customer_name], ['ประจำเดือน', `${MONTHS[x.month - 1]} ${x.year + 543}`],
      ...x.items.slice(0, 6).map(it => [it.description.replace(/\s*\(.*$/, ''), `${fmtNum(round2(it.qty * it.unit_price))}`]),
      paid && !reminder ? ['ชำระเมื่อ', thai(x.payment.date)] : ['ครบกำหนด', thai(x.due_date), late ? '#D93025' : undefined],
      reminder && late ? ['เกินกำหนด', `${late} วัน`, '#D93025'] : null,
    ];
    return line.docMessage({
      company: st.company_name, title, color, rows,
      amountLabel: paid && !reminder ? 'ยอดชำระ' : 'ยอดที่ต้องชำระ', amount: x.total,
      account: paid && !reminder ? null : { bank: st.pay_bank, no: st.pay_account_no, name: st.pay_account_name },
      footnote: reminder ? 'หากชำระแล้ว ขออภัยและขอบคุณค่ะ' : '',
      button: { label: `เปิดดู${title === 'แจ้งเตือนค้างชำระ' ? 'ใบแจ้งหนี้' : title} (PDF)`, url },
      alt: `${title} ${x.room_label} ${MONTHS[x.month - 1]} ยอด ${Number(x.total).toLocaleString('en-US', { minimumFractionDigits: 2 })} บาท`,
    });
  }
  router.post('/bills/line', async (req, res) => {
    const kind = req.body?.kind === 'reminder' ? 'reminder' : 'doc';
    const ids = (Array.isArray(req.body?.ids) ? req.body.ids : []).map(Number).filter(Boolean).slice(0, 200);
    const results = [];
    for (const id of ids) {
      const x = load(id);
      try {
        if (!x) throw new Error('ไม่พบเอกสาร');
        if (x.status === 'void') throw new Error('เอกสารถูกยกเลิก');
        if (kind === 'reminder' && x.payment?.paid) throw new Error('ชำระแล้ว');
        if (kind === 'reminder' && !(x.due_date && x.due_date < today())) throw new Error('ยังไม่ถึงกำหนดชำระ');
        if (!x.customer_id) throw new Error('ไม่มีผู้เช่า');
        await line.push(x.customer_id, [message(x, kind, shareUrl(x))],
          { module: 'rooms', ref: x.receipt_no || x.doc_no, kind: kind === 'reminder' ? 'reminder' : 'receipt', summary: `${x.room_label} ${x.doc_no} ${x.total}`, user: req.user?.username });
        db.prepare(kind === 'reminder'
          ? "UPDATE bills SET reminded_at = datetime('now', 'localtime'), remind_count = remind_count + 1 WHERE id = ?"
          : "UPDATE bills SET line_sent_at = datetime('now', 'localtime') WHERE id = ?").run(id);
        results.push({ id, doc_no: x.doc_no, ok: true });
      } catch (e) { results.push({ id, doc_no: x?.doc_no, ok: false, error: e.message }); }
    }
    res.json({ sent: results.filter(r => r.ok).length, failed: results.filter(r => !r.ok).length, results });
  });

  // public share link (no login): the token is the only key
  publicRouter.get('/bills/:token', (req, res) => {
    const t = String(req.params.token || '');
    const row = /^[A-Za-z0-9_-]{20,}$/.test(t) && db.prepare('SELECT id FROM bills WHERE share_token = ?').get(t);
    if (!row) return res.status(404).json({ error: 'ไม่พบเอกสาร' });
    const x = load(row.id);
    const st = getSettings();
    res.set('Cache-Control', 'no-store');
    res.json({ bill: { ...x, share_token: undefined, customer_id: undefined, room_id: undefined, building_id: undefined },
      settings: Object.fromEntries(['company_name', 'company_address', 'company_phone', 'company_tax_id', 'company_branch', 'seller', 'logo', 'stamp',
        'pay_bank', 'pay_account_no', 'pay_account_name'].map(k => [k, st[k]])) });
  });

  // customers: usage + make sure current tenants carry the 'rooms' group
  customers.registerUsage(id => [
    { module: 'rooms', label: 'ห้องเช่า (ผู้เช่าปัจจุบัน)', count: db.prepare('SELECT COUNT(*) AS n FROM rooms WHERE customer_id = ?').get(id).n },
    { module: 'rooms', label: 'บิลห้องเช่า', count: db.prepare('SELECT COUNT(*) AS n FROM bills WHERE customer_id = ?').get(id).n },
  ]);
  for (const { id } of db.prepare('SELECT customer_id AS id FROM rooms WHERE customer_id IS NOT NULL UNION SELECT customer_id FROM bills WHERE customer_id IS NOT NULL').all()) customers.addGroup(id, 'rooms');
};
