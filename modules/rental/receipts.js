// Monthly invoices/receipts (ใบแจ้งหนี้/ใบเสร็จรับเงิน) generated from a month's income rows.
// One receipt per income row; items are an editable JSON list. Numbering: prefix + YYYY + MM + running number.
const crypto = require('crypto');
const express = require('express');
const { lineMessage } = require('./receipt-line');

const SETTINGS_KEY = 'receipt_settings';
const SETTING_KEYS = ['company_name', 'company_address', 'company_phone', 'company_tax_id', 'company_branch', 'seller',
  'prefix', 'run_digits', 'pay_method', 'pay_bank', 'customer_branch', 'logo', 'stamp',
  'default_paid', 'due_days', 'pay_account_name', 'pay_account_no'];
const METHODS = ['เงินสด', 'เช็ค', 'โอนเงิน', 'บัตรเครดิต'];
const ABBR = ['ม.ค.', 'ก.พ.', 'มี.ค.', 'เม.ย.', 'พ.ค.', 'มิ.ย.', 'ก.ค.', 'ส.ค.', 'ก.ย.', 'ต.ค.', 'พ.ย.', 'ธ.ค.'];
const daysIn = (y, m) => new Date(y, m, 0).getDate();
const round2 = n => Math.round(Number(n) * 100) / 100;
const today = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };
const isDate = s => typeof s === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(s);
const addDays = (s, n) => { const [y, m, d] = s.split('-').map(Number); const t = new Date(y, m - 1, d + (Number(n) || 0)); return `${t.getFullYear()}-${String(t.getMonth() + 1).padStart(2, '0')}-${String(t.getDate()).padStart(2, '0')}`; };

module.exports = function receipts({ db, router, publicRouter, core, tx }) {
  const customers = core.customers;
  const line = core.line;
  const getSettings = () => {
    const r = db.prepare('SELECT value FROM settings WHERE key = ?').get(SETTINGS_KEY);
    return { prefix: 'INV', run_digits: 3, pay_method: 'โอนเงิน', customer_branch: 'สำนักงานใหญ่', default_paid: false, due_days: 0, ...(r ? JSON.parse(r.value) : {}) };
  };
  const saveSettings = body => {
    const cur = getSettings();
    for (const k of SETTING_KEYS) if (k in body) cur[k] = body[k];
    for (const k of ['logo', 'stamp']) {
      if (cur[k] && !/^data:image\/(png|jpe?g|gif|webp);base64,/.test(cur[k])) throw new Error('ไฟล์รูปไม่ถูกต้อง');
      if (cur[k] && cur[k].length > 1_500_000) throw new Error('รูปใหญ่เกินไป (ไม่เกิน ~1MB)');
    }
    cur.prefix = String(cur.prefix ?? '').trim();
    if (!/^[A-Za-z0-9\-_/]*$/.test(cur.prefix)) throw new Error('คำนำหน้าเลขที่ใช้ได้เฉพาะ A-Z 0-9 - _ /');
    cur.run_digits = Math.min(Math.max(Number(cur.run_digits) || 3, 1), 6);
    cur.default_paid = cur.default_paid === true || cur.default_paid === 'true' || cur.default_paid === 1;
    cur.due_days = Math.min(Math.max(Math.round(Number(cur.due_days) || 0), 0), 90);
    db.prepare('INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value').run(SETTINGS_KEY, JSON.stringify(cur));
    return cur;
  };

  const load = id => {
    const r = db.prepare('SELECT * FROM receipts WHERE id = ?').get(id);
    if (!r) return null;
    return { ...r, items: JSON.parse(r.items || '[]'), payment: JSON.parse(r.payment || '{}') };
  };

  const ensureToken = rec => {
    if (rec.share_token) return rec.share_token;
    const t = crypto.randomBytes(18).toString('base64url');
    db.prepare('UPDATE receipts SET share_token = ? WHERE id = ?').run(t, rec.id);
    rec.share_token = t;
    return t;
  };
  const shareUrl = rec => {
    const url = line.publicUrl(`/m/rental/receipt-print.html?t=${ensureToken(rec)}`);
    if (!url || !/^https:\/\//.test(url)) throw new Error('ต้องตั้ง "URL สาธารณะ" แบบ https ในหน้า ตั้งค่าระบบ › LINE ก่อน');
    return url;
  };
  const lineInfo = () => ({ configured: line.isConfigured(), public_url: line.publicUrl() || '' });
  // list view of a receipt: paid flag, overdue days
  const summary = r => {
    const p = JSON.parse(r.payment || '{}');
    const od = !p.paid && r.status === 'issued' && r.due_date && r.due_date < today()
      ? Math.round((new Date(today()) - new Date(r.due_date)) / 864e5) : 0;
    return { id: r.id, doc_no: r.doc_no, year: r.year, month: r.month, income_row_id: r.income_row_id, customer_id: r.customer_id,
      customer_name: r.customer_name, issue_date: r.issue_date, due_date: r.due_date, total: r.total, status: r.status,
      paid: !!p.paid, paid_date: p.date || '', overdue_days: od, line_sent_at: r.line_sent_at, reminded_at: r.reminded_at, remind_count: r.remind_count };
  };

  // Document number: <prefix><YYYY><MM><running>, e.g. INV202611001. YYYY/MM = the rental month billed;
  // the running number restarts every month.
  function nextNumber(year, month) {
    const st = getSettings();
    const base = st.prefix + String(year) + String(month).padStart(2, '0');
    const re = new RegExp('^' + base.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '(\\d+)$');
    let max = 0;
    for (const { doc_no } of db.prepare('SELECT doc_no FROM receipts WHERE substr(doc_no, 1, ?) = ?').all(base.length, base)) {
      const m = re.exec(doc_no); if (m) max = Math.max(max, Number(m[1]));
    }
    return base + String(max + 1).padStart(st.run_digits, '0');
  }

  // Build draft line items from an income row: days charged at the row's rate, plus other amounts grouped by value.
  function draftItems(row, carName) {
    const cells = db.prepare('SELECT day, amount FROM income_cells WHERE row_id = ? AND amount IS NOT NULL AND amount <> 0 ORDER BY day').all(row.id);
    const yy = String((row.year + 543) % 100).padStart(2, '0');
    const period = `1 ${ABBR[row.month - 1]} ${yy} - ${daysIn(row.year, row.month)} ${ABBR[row.month - 1]} ${yy}`;
    const groups = new Map();
    for (const c of cells) { if (!groups.has(c.amount)) groups.set(c.amount, []); groups.get(c.amount).push(c.day); }
    const rate = row.rate != null ? Number(row.rate) : null;
    const amounts = [...groups.keys()].sort((a, b) => (a === rate ? -1 : b === rate ? 1 : groups.get(b).length - groups.get(a).length));
    return amounts.map((amt, i) => {
      const days = groups.get(amt);
      const main = i === 0;
      return {
        description: main ? `${carName}\n${period}` : `${carName} (วันที่ ${days.join(', ')})`,
        qty: days.length, unit_price: amt,
      };
    });
  }

  const total = items => round2(items.reduce((s, it) => s + round2(Number(it.qty) * Number(it.unit_price)), 0));

  function cleanItems(items) {
    if (!Array.isArray(items)) throw new Error('รายการไม่ถูกต้อง');
    return items.map(it => ({
      description: String(it.description ?? '').slice(0, 500),
      qty: Number(it.qty) || 0,
      unit_price: Number(String(it.unit_price ?? '').replace(/,/g, '')) || 0,
    })).filter(it => it.description.trim() || it.qty || it.unit_price);
  }

  function createFromRow(rowId, opts = {}) {
    const row = db.prepare('SELECT r.*, c.name AS car_name FROM income_rows r LEFT JOIN cars c ON c.id = r.car_id WHERE r.id = ?').get(rowId);
    if (!row) throw new Error('ไม่พบแถวรายได้');
    const exists = db.prepare("SELECT id FROM receipts WHERE income_row_id = ? AND status <> 'void'").get(rowId);
    if (exists) return { skipped: true, id: exists.id };
    const items = draftItems(row, row.car_name || 'ค่าเช่ารถ');
    if (!items.length) return { skipped: true, empty: true };
    const st = getSettings();
    const cust = row.customer_id ? customers.get(row.customer_id) : null;
    const issue = isDate(opts.issue_date) ? opts.issue_date : today();
    const sum = total(items);
    const rec = {
      doc_no: nextNumber(row.year, row.month), year: row.year, month: row.month, income_row_id: row.id, car_id: row.car_id,
      customer_id: row.customer_id, customer_name: cust?.name || row.renter_name || '',
      customer_address: cust?.address || '', customer_tax_id: cust?.id_card || '', customer_phone: cust?.phone || '',
      customer_branch: st.customer_branch || '',
      issue_date: issue, due_date: addDays(issue, st.due_days), items: JSON.stringify(items), total: sum, note: '',
      // unpaid by default = an invoice; staff tick "รับเงินแล้ว" when the money arrives (setting default_paid flips this)
      payment: JSON.stringify(st.default_paid
        ? { paid: true, method: st.pay_method || 'โอนเงิน', bank: st.pay_bank || '', ref: '', date: issue, amount: sum }
        : { paid: false, method: st.pay_method || 'โอนเงิน', bank: st.pay_bank || '', ref: '', date: '', amount: '' }),
      status: 'issued',
    };
    const keys = Object.keys(rec);
    const r = db.prepare(`INSERT INTO receipts (${keys.join(',')}) VALUES (${keys.map(() => '?').join(',')})`).run(...keys.map(k => rec[k]));
    return { id: Number(r.lastInsertRowid) };
  }

  function update(id, body) {
    const prev = load(id);
    if (!prev) throw new Error('ไม่พบใบเสร็จ');
    const items = body.items ? cleanItems(body.items) : prev.items;
    const p = { ...prev.payment, ...(body.payment || {}) };
    const payment = {
      paid: !!p.paid, method: METHODS.includes(p.method) ? p.method : '', bank: String(p.bank || ''), ref: String(p.ref || ''),
      date: isDate(p.date) ? p.date : '', amount: p.amount === '' || p.amount == null ? '' : Number(String(p.amount).replace(/,/g, '')) || 0,
    };
    const docNo = body.doc_no != null ? String(body.doc_no).trim() : prev.doc_no;
    if (!docNo) throw new Error('กรุณากรอกเลขที่');
    if (db.prepare('SELECT id FROM receipts WHERE doc_no = ? AND id <> ?').get(docNo, id)) throw new Error(`เลขที่ ${docNo} ถูกใช้แล้ว`);
    const str = k => (body[k] != null ? String(body[k]).trim() : prev[k]);
    const row = {
      doc_no: docNo, customer_name: str('customer_name'), customer_address: str('customer_address'), customer_tax_id: str('customer_tax_id'),
      customer_phone: str('customer_phone'), customer_branch: str('customer_branch'),
      issue_date: isDate(body.issue_date) ? body.issue_date : prev.issue_date,
      due_date: isDate(body.due_date) ? body.due_date : prev.due_date,
      items: JSON.stringify(items), total: total(items), note: str('note'), payment: JSON.stringify(payment),
      status: ['issued', 'void'].includes(body.status) ? body.status : prev.status,
    };
    const keys = Object.keys(row);
    db.prepare(`UPDATE receipts SET ${keys.map(k => `${k} = ?`).join(', ')}, updated_at = datetime('now') WHERE id = ?`).run(...keys.map(k => row[k]), id);
    return load(id);
  }

  const r = express.Router();
  const wrap = fn => (req, res) => { try { res.json(fn(req) ?? { ok: true }); } catch (e) { res.status(400).json({ error: e.message }); } };
  const ym = req => {
    const y = Number(req.params.year), m = Number(req.params.month);
    if (!(y >= 2000 && y <= 2200) || !(m >= 1 && m <= 12)) throw new Error('ปี/เดือนไม่ถูกต้อง');
    return [y, m];
  };

  r.get('/settings', wrap(() => getSettings()));
  r.put('/settings', wrap(req => saveSettings(req.body || {})));
  
  // Month overview: every income row with its income total and its receipt (if any)
  r.get('/month/:year/:month', wrap(req => {
    const [y, m] = ym(req);
    const rows = db.prepare(`SELECT r.id, r.renter_name, r.customer_id, r.rate, r.car_id, c.name AS car_name,
        (SELECT COALESCE(SUM(amount), 0) FROM income_cells WHERE row_id = r.id) AS income,
        (SELECT COUNT(*) FROM income_cells WHERE row_id = r.id AND amount IS NOT NULL AND amount <> 0) AS days
      FROM income_rows r LEFT JOIN cars c ON c.id = r.car_id WHERE r.year = ? AND r.month = ? ORDER BY r.sort, r.id`).all(y, m);
    const cust = customers.getMany(rows.map(x => x.customer_id));
    const recs = db.prepare('SELECT * FROM receipts WHERE year = ? AND month = ? ORDER BY doc_no').all(y, m).map(summary);
    for (const x of rows) {
      x.customer_name = cust[x.customer_id]?.name || x.renter_name;
      x.receipts = recs.filter(rc => rc.income_row_id === x.id);
    }
    return { year: y, month: m, rows, receipts: recs, next_no: nextNumber(y, m), line: lineInfo(), links: line.linksOf(rows.map(x => x.customer_id)) };
  }));

  // Generate receipts. body: { row_ids?: [..], issue_date? } — without row_ids, every row with income and no receipt.
  r.post('/month/:year/:month/generate', wrap(req => {
    const [y, m] = ym(req);
    const body = req.body || {};
    const ids = Array.isArray(body.row_ids) && body.row_ids.length
      ? body.row_ids.map(Number)
      : db.prepare('SELECT id FROM income_rows WHERE year = ? AND month = ? ORDER BY sort, id').all(y, m).map(x => x.id);
    return tx(() => {
      const created = [];
      let skipped = 0;
      for (const id of ids) {
        const res = createFromRow(id, body);
        if (res.skipped) skipped++; else created.push(res.id);
      }
      return { created, skipped };
    });
  }));

  // overdue = issued, not paid, past its due date (across all months)
  r.get('/overdue', wrap(() => {
    const list = db.prepare("SELECT * FROM receipts WHERE status = 'issued' AND due_date < ? ORDER BY due_date, doc_no").all(today())
      .map(summary).filter(x => !x.paid);
    return { receipts: list, links: line.linksOf(list.map(x => x.customer_id)), line: lineInfo() };
  }));

  // quick "money received" from the list: paid today (or body.date) for the full amount
  r.post('/:id/paid', wrap(req => {
    const rec = load(Number(req.params.id));
    if (!rec) throw new Error('ไม่พบใบเสร็จ');
    const date = isDate(req.body?.date) ? req.body.date : today();
    return update(rec.id, { payment: { ...rec.payment, paid: true, date, amount: rec.total } });
  }));

  // send by LINE. body: { ids: [...], kind: 'receipt' | 'reminder' }
  r.post('/line', async (req, res) => {
    const kind = req.body?.kind === 'reminder' ? 'reminder' : 'receipt';
    const ids = (Array.isArray(req.body?.ids) ? req.body.ids : []).map(Number).filter(Boolean).slice(0, 200);
    const results = [];
    for (const id of ids) {
      const rec = load(id);
      try {
        if (!rec) throw new Error('ไม่พบใบเสร็จ');
        if (rec.status === 'void') throw new Error('ใบนี้ถูกยกเลิก');
        if (kind === 'reminder' && rec.payment?.paid) throw new Error('ชำระแล้ว');
        if (!rec.customer_id) throw new Error('ใบนี้ไม่ได้ผูกกับลูกค้า');
        const url = shareUrl(rec);
        await line.push(rec.customer_id, [lineMessage(rec, getSettings(), kind, url)],
          { module: 'rental', ref: rec.doc_no, kind, summary: `${kind === 'reminder' ? 'แจ้งค้างชำระ' : 'ส่งเอกสาร'} ${rec.doc_no} ${rec.total}`, user: req.user?.username });
        if (kind === 'reminder') db.prepare("UPDATE receipts SET reminded_at = datetime('now', 'localtime'), remind_count = remind_count + 1 WHERE id = ?").run(id);
        else db.prepare("UPDATE receipts SET line_sent_at = datetime('now', 'localtime') WHERE id = ?").run(id);
        results.push({ id, doc_no: rec.doc_no, ok: true });
      } catch (e) {
        results.push({ id, doc_no: rec?.doc_no, ok: false, error: e.message });
      }
    }
    res.json({ sent: results.filter(x => x.ok).length, failed: results.filter(x => !x.ok).length, results });
  });

  r.get('/', wrap(req => {
    const ids = String(req.query.ids || '').split(',').map(Number).filter(Boolean);
    if (ids.length) return ids.map(load).filter(Boolean);
    return db.prepare('SELECT id, doc_no, year, month, customer_name, issue_date, total, status FROM receipts ORDER BY id DESC LIMIT 500').all();
  }));
  // full receipt + its share link and the customer's LINE link (for the edit page)
  const detail = x => ({ ...x, share_url: x.share_token ? line.publicUrl(`/m/rental/receipt-print.html?t=${x.share_token}`) : null, line_link: x.customer_id ? line.linkOf(x.customer_id) : null });
  r.get('/:id', wrap(req => { const x = load(Number(req.params.id)); if (!x) throw new Error('ไม่พบใบเสร็จ'); return detail(x); }));
  // create (or keep) the secret share link without sending anything
  r.post('/:id/share', wrap(req => { const x = load(Number(req.params.id)); if (!x) throw new Error('ไม่พบใบเสร็จ'); return { url: shareUrl(x) }; }));
  r.put('/:id', wrap(req => detail(update(Number(req.params.id), req.body || {}))));
  r.delete('/:id', wrap(req => { db.prepare('DELETE FROM receipts WHERE id = ?').run(Number(req.params.id)); }));
  router.use('/receipts', r);

  // public: the customer opens the receipt from the LINE link without logging in; the token is the only key
  publicRouter.get('/receipts/:token', (req, res) => {
    const t = String(req.params.token || '');
    const rec = /^[A-Za-z0-9_-]{20,}$/.test(t) && db.prepare('SELECT id FROM receipts WHERE share_token = ?').get(t);
    if (!rec) return res.status(404).json({ error: 'ไม่พบเอกสาร' });
    const x = load(rec.id);
    const st = getSettings();
    const pub = Object.fromEntries(['company_name', 'company_address', 'company_phone', 'company_tax_id', 'company_branch', 'seller', 'logo', 'stamp'].map(k => [k, st[k]]));
    res.set('Cache-Control', 'no-store');
    res.json({ receipt: { ...x, share_token: undefined, income_row_id: undefined, car_id: undefined, customer_id: undefined }, settings: pub });
  });

  customers.registerUsage(id => [{
    module: 'rental', label: 'ใบเสร็จ',
    count: db.prepare('SELECT COUNT(*) AS n FROM receipts WHERE customer_id = ?').get(id).n,
  }]);
};
