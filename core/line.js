// LINE Messaging API (an Official Account bot) shared by all modules.
//
// How a customer gets linked: staff create a 6-digit code for the customer (valid 7 days); the
// customer adds the bot as a friend and sends the code; the webhook (POST /line/webhook) matches it
// and stores the customer's LINE userId. Modules then call core.line.push(customerId, messages).
//
// Needs a public https URL for the webhook (and for links inside messages), see docs/LINE.md.
const crypto = require('crypto');
const express = require('express');
const { docMessage } = require('./line-doc');

const API_BASE = process.env.LINE_API_BASE || 'https://api.line.me';
const CODE_DAYS = 7;
const KEYS = ['channel_secret', 'channel_access_token', 'public_url', 'bot_basic_id', 'bot_name'];

function createLine(db, { requireAdmin }) {
  const get = () => {
    const r = db.prepare("SELECT value FROM settings WHERE key = 'line'").get();
    return r ? JSON.parse(r.value) : {};
  };
  const put = v => db.prepare("INSERT INTO settings (key, value) VALUES ('line', ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value").run(JSON.stringify(v));
  const isConfigured = () => { const s = get(); return !!(s.channel_secret && s.channel_access_token); };

  async function call(path, { method = 'GET', body, token } = {}) {
    const s = get();
    const res = await fetch(API_BASE + path, {
      method,
      headers: { Authorization: `Bearer ${token || s.channel_access_token}`, ...(body ? { 'Content-Type': 'application/json' } : {}) },
      body: body ? JSON.stringify(body) : undefined,
    });
    const text = await res.text();
    let data = {};
    try { data = text ? JSON.parse(text) : {}; } catch { data = { message: text }; }
    if (!res.ok) {
      const detail = (data.details || []).map(d => `${d.property || ''} ${d.message || ''}`.trim()).join('; ');
      throw new Error(`LINE ${res.status}: ${data.message || res.statusText}${detail ? ` (${detail})` : ''}`);
    }
    return data;
  }

  const log = (row) => db.prepare(`INSERT INTO line_messages (customer_id, line_user_id, module, ref, kind, summary, status, error, created_by)
      VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)`).run(row.customer_id ?? null, row.line_user_id ?? null, row.module || '', row.ref || '',
    row.kind || '', String(row.summary || '').slice(0, 500), row.status || 'ok', String(row.error || '').slice(0, 1000), row.created_by || '');

  const linkOf = customerId => db.prepare('SELECT * FROM customer_line WHERE customer_id = ? AND active = 1').get(customerId) || null;
  function linksOf(ids) {
    const uniq = [...new Set(ids.filter(Boolean).map(Number))];
    if (!uniq.length) return {};
    const rows = db.prepare(`SELECT * FROM customer_line WHERE active = 1 AND customer_id IN (${uniq.map(() => '?').join(',')})`).all(...uniq);
    return Object.fromEntries(rows.map(r => [r.customer_id, r]));
  }

  // https base URL used for links inside messages; null when not set
  const publicUrl = (path = '') => { const b = String(get().public_url || '').replace(/\/+$/, ''); return b ? b + path : null; };

  const api = {
    isConfigured, linkOf, linksOf, publicUrl,
    docMessage, // build a Flex invoice/receipt card (see core/line-doc.js)
    // Push messages to a linked customer. meta: { module, ref, kind, summary, user } (for the log)
    async push(customerId, messages, meta = {}) {
      if (!isConfigured()) throw new Error('ยังไม่ได้ตั้งค่า LINE (เมนู ตั้งค่าระบบ › LINE)');
      const link = linkOf(customerId);
      if (!link) throw new Error('ลูกค้ายังไม่ได้ผูกบัญชีไลน์');
      const row = { customer_id: customerId, line_user_id: link.line_user_id, module: meta.module, ref: meta.ref, kind: meta.kind, summary: meta.summary, created_by: meta.user || '' };
      try {
        await call('/v2/bot/message/push', { method: 'POST', body: { to: link.line_user_id, messages } });
        log(row);
      } catch (e) {
        log({ ...row, status: 'error', error: e.message });
        throw e;
      }
    },
  };

  // ---------- webhook ----------
  const reply = (token, text) => call('/v2/bot/message/reply', { method: 'POST', body: { replyToken: token, messages: [{ type: 'text', text }] } })
    .catch(e => console.error('[line] reply failed:', e.message));

  async function handleEvent(ev) {
    const userId = ev.source?.userId;
    if (!userId) return;
    if (ev.type === 'unfollow') {
      db.prepare('UPDATE customer_line SET active = 0 WHERE line_user_id = ?').run(userId);
      return;
    }
    if (ev.type === 'follow') {
      db.prepare('UPDATE customer_line SET active = 1 WHERE line_user_id = ?').run(userId);
      const linked = db.prepare('SELECT COUNT(*) AS n FROM customer_line WHERE line_user_id = ?').get(userId).n;
      return reply(ev.replyToken, linked
        ? 'ยินดีต้อนรับกลับค่ะ ระบบจะส่งใบแจ้งหนี้/ใบเสร็จมาที่แชทนี้'
        : 'สวัสดีค่ะ กรุณาพิมพ์ "รหัสผูกบัญชี 6 หลัก" ที่ได้รับจากเจ้าหน้าที่ เพื่อรับใบแจ้งหนี้และใบเสร็จทางไลน์');
    }
    if (ev.type === 'message' && ev.message?.type === 'text') {
      const m = String(ev.message.text).replace(/\s+/g, '').match(/(?<!\d)(\d{6})(?!\d)/);
      if (!m) return;
      const code = db.prepare('SELECT * FROM line_link_codes WHERE code = ?').get(m[1]);
      if (!code || code.expires_at < Date.now()) return reply(ev.replyToken, 'รหัสไม่ถูกต้องหรือหมดอายุแล้ว กรุณาขอรหัสใหม่จากเจ้าหน้าที่ค่ะ');
      const cust = db.prepare('SELECT name FROM customers WHERE id = ?').get(code.customer_id);
      let name = '';
      try { name = (await call(`/v2/bot/profile/${encodeURIComponent(userId)}`)).displayName || ''; } catch { /* profile is optional */ }
      db.prepare(`INSERT INTO customer_line (customer_id, line_user_id, display_name, active, linked_at) VALUES (?, ?, ?, 1, datetime('now'))
        ON CONFLICT(customer_id) DO UPDATE SET line_user_id = excluded.line_user_id, display_name = excluded.display_name, active = 1, linked_at = excluded.linked_at`)
        .run(code.customer_id, userId, name);
      db.prepare('DELETE FROM line_link_codes WHERE code = ?').run(code.code);
      log({ customer_id: code.customer_id, line_user_id: userId, kind: 'link', summary: `ผูกบัญชี ${name}` });
      return reply(ev.replyToken, `ผูกบัญชีกับคุณ${cust?.name || ''} เรียบร้อยแล้วค่ะ ต่อไปจะได้รับใบแจ้งหนี้และใบเสร็จทางแชทนี้`);
    }
  }

  // mounted with express.raw() — the signature is computed over the exact request bytes
  async function webhook(req, res) {
    const s = get();
    const body = Buffer.isBuffer(req.body) ? req.body : Buffer.from('');
    const sig = req.get('x-line-signature') || '';
    const expected = s.channel_secret ? crypto.createHmac('sha256', s.channel_secret).update(body).digest('base64') : '';
    const a = Buffer.from(sig), b = Buffer.from(expected);
    const ok = expected && a.length === b.length && crypto.timingSafeEqual(a, b);
    if (!ok) return res.status(401).json({ error: 'invalid signature' });
    res.json({ ok: true }); // answer LINE right away, then process
    let payload = {};
    try { payload = JSON.parse(body.toString('utf8')); } catch { return; }
    for (const ev of payload.events || []) {
      try { await handleEvent(ev); } catch (e) { console.error('[line] event failed:', e); }
    }
  }

  // ---------- admin / staff API (mounted at /api/line behind requireAuth) ----------
  const r = express.Router();
  const wrap = fn => async (req, res) => { try { res.json((await fn(req)) ?? { ok: true }); } catch (e) { res.status(400).json({ error: e.message }); } };
  const status = req => {
    const s = get();
    const base = s.public_url ? String(s.public_url).replace(/\/+$/, '') : `${req.protocol}://${req.get('host')}`;
    return {
      configured: isConfigured(), public_url: s.public_url || '', https: /^https:\/\//.test(s.public_url || ''),
      webhook_url: `${base}/line/webhook`, bot_name: s.bot_name || '', bot_basic_id: s.bot_basic_id || '',
      add_friend_url: s.bot_basic_id ? `https://line.me/R/ti/p/${encodeURIComponent(s.bot_basic_id)}` : '',
      linked: db.prepare('SELECT COUNT(*) AS n FROM customer_line WHERE active = 1').get().n,
    };
  };
  r.get('/status', wrap(req => status(req)));
  r.get('/settings', requireAdmin, wrap(() => {
    const s = get();
    return { public_url: s.public_url || '', has_secret: !!s.channel_secret, has_token: !!s.channel_access_token };
  }));
  r.put('/settings', requireAdmin, wrap(async req => {
    const b = req.body || {};
    const s = get();
    // blank secret/token fields mean "keep the saved one"
    for (const k of ['channel_secret', 'channel_access_token']) if (typeof b[k] === 'string' && b[k].trim()) s[k] = b[k].trim();
    if ('public_url' in b) {
      const u = String(b.public_url || '').trim().replace(/\/+$/, '');
      if (u && !/^https?:\/\/[^\s/]+/.test(u)) throw new Error('URL สาธารณะไม่ถูกต้อง');
      s.public_url = u;
    }
    let info = null;
    if (s.channel_access_token) {
      info = await call('/v2/bot/info', { token: s.channel_access_token }); // also validates the token
      s.bot_basic_id = info.basicId || ''; s.bot_name = info.displayName || '';
    }
    put(Object.fromEntries(KEYS.filter(k => s[k] != null).map(k => [k, s[k]])));
    return status(req);
  }));
  r.get('/links', wrap(req => linksOf(String(req.query.ids || '').split(',').map(Number))));
  r.post('/customers/:id/link-code', wrap(req => {
    const id = Number(req.params.id);
    const cust = db.prepare('SELECT id, name FROM customers WHERE id = ?').get(id);
    if (!cust) throw new Error('ไม่พบลูกค้า');
    db.prepare('DELETE FROM line_link_codes WHERE customer_id = ? OR expires_at < ?').run(id, Date.now());
    let code;
    do { code = String(crypto.randomInt(0, 1_000_000)).padStart(6, '0'); }
    while (db.prepare('SELECT 1 FROM line_link_codes WHERE code = ?').get(code));
    const expires = Date.now() + CODE_DAYS * 864e5;
    db.prepare('INSERT INTO line_link_codes (code, customer_id, expires_at) VALUES (?, ?, ?)').run(code, id, expires);
    const st = status(req);
    return { code, expires_at: expires, customer: cust.name, add_friend_url: st.add_friend_url, bot_basic_id: st.bot_basic_id, bot_name: st.bot_name };
  }));
  r.delete('/customers/:id/link', wrap(req => { db.prepare('DELETE FROM customer_line WHERE customer_id = ?').run(Number(req.params.id)); }));
  r.post('/customers/:id/test', wrap(async req => {
    await api.push(Number(req.params.id), [{ type: 'text', text: 'ทดสอบข้อความจากระบบ ✅ บัญชีไลน์นี้ผูกไว้สำหรับรับใบแจ้งหนี้และใบเสร็จ' }],
      { kind: 'test', summary: 'ข้อความทดสอบ', user: req.user?.username });
  }));
  r.get('/messages', wrap(req => db.prepare(`SELECT m.*, c.name AS customer_name FROM line_messages m LEFT JOIN customers c ON c.id = m.customer_id
      ORDER BY m.id DESC LIMIT ?`).all(Math.min(Number(req.query.limit) || 200, 1000))));

  return { api, router: r, webhook };
}

module.exports = { createLine };
