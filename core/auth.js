const crypto = require('crypto');
const express = require('express');

const SESSION_DAYS = 30;

function hashPassword(pw) {
  const salt = crypto.randomBytes(16).toString('hex');
  const hash = crypto.scryptSync(pw, salt, 64).toString('hex');
  return `${salt}:${hash}`;
}
function verifyPassword(pw, stored) {
  const [salt, hash] = String(stored).split(':');
  if (!salt || !hash) return false;
  const a = Buffer.from(hash, 'hex');
  const b = crypto.scryptSync(pw, salt, 64);
  return a.length === b.length && crypto.timingSafeEqual(a, b);
}

function parseCookies(req) {
  const out = {};
  (req.headers.cookie || '').split(';').forEach(p => {
    const i = p.indexOf('=');
    if (i > 0) out[p.slice(0, i).trim()] = decodeURIComponent(p.slice(i + 1).trim());
  });
  return out;
}

const publicUser = u => u && { id: u.id, username: u.username, display_name: u.display_name, role: u.role, active: !!u.active };

function createAuth(db) {
  const failures = new Map(); // ip -> {count, until}

  function sessionUser(req) {
    const token = parseCookies(req).sid;
    if (!token) return null;
    const row = db.prepare(
      `SELECT u.* FROM sessions s JOIN users u ON u.id = s.user_id
       WHERE s.token = ? AND s.expires_at > ? AND u.active = 1`
    ).get(token, Date.now());
    return row || null;
  }

  // Every request that needs a login goes through this.
  function requireAuth(req, res, next) {
    const u = sessionUser(req);
    if (!u) return res.status(401).json({ error: 'ต้องเข้าสู่ระบบ' });
    req.user = u;
    next();
  }
  function requireAdmin(req, res, next) {
    if (req.user?.role !== 'admin') return res.status(403).json({ error: 'เฉพาะผู้ดูแลระบบ' });
    next();
  }
  // Mutating requests must come from our own fetch helper (simple CSRF guard on top of SameSite cookies).
  function csrfGuard(req, res, next) {
    if (['GET', 'HEAD', 'OPTIONS'].includes(req.method)) return next();
    if (req.get('x-app') !== '1') return res.status(403).json({ error: 'คำขอไม่ถูกต้อง' });
    next();
  }

  function startSession(res, userId) {
    const token = crypto.randomBytes(32).toString('hex');
    db.prepare('DELETE FROM sessions WHERE expires_at < ?').run(Date.now());
    db.prepare('INSERT INTO sessions (token, user_id, expires_at) VALUES (?, ?, ?)')
      .run(token, userId, Date.now() + SESSION_DAYS * 864e5);
    res.setHeader('Set-Cookie', `sid=${token}; HttpOnly; SameSite=Lax; Path=/; Max-Age=${SESSION_DAYS * 86400}`);
  }

  const router = express.Router();
  const userCount = () => db.prepare('SELECT COUNT(*) AS n FROM users').get().n;

  router.get('/status', (req, res) => {
    res.json({ needsSetup: userCount() === 0, user: publicUser(sessionUser(req)) });
  });

  // First run only: create the first admin account.
  router.post('/setup', (req, res) => {
    if (userCount() > 0) return res.status(400).json({ error: 'ระบบถูกตั้งค่าแล้ว' });
    const { username, password, display_name } = req.body || {};
    if (!username || !password || password.length < 6) return res.status(400).json({ error: 'กรอกชื่อผู้ใช้และรหัสผ่านอย่างน้อย 6 ตัว' });
    const r = db.prepare("INSERT INTO users (username, password_hash, display_name, role) VALUES (?, ?, ?, 'admin')")
      .run(username.trim(), hashPassword(password), display_name || username);
    startSession(res, r.lastInsertRowid);
    res.json({ ok: true });
  });

  router.post('/login', (req, res) => {
    const ip = req.ip;
    const f = failures.get(ip);
    if (f && f.until > Date.now()) return res.status(429).json({ error: 'ลองผิดหลายครั้ง กรุณารอสักครู่' });
    const { username, password } = req.body || {};
    const u = db.prepare('SELECT * FROM users WHERE username = ? AND active = 1').get(String(username || '').trim());
    if (!u || !verifyPassword(String(password || ''), u.password_hash)) {
      const count = (f?.count || 0) + 1;
      failures.set(ip, { count, until: count >= 5 ? Date.now() + 60_000 : 0 });
      return res.status(401).json({ error: 'ชื่อผู้ใช้หรือรหัสผ่านไม่ถูกต้อง' });
    }
    failures.delete(ip);
    startSession(res, u.id);
    res.json({ user: publicUser(u) });
  });

  router.post('/logout', (req, res) => {
    const token = parseCookies(req).sid;
    if (token) db.prepare('DELETE FROM sessions WHERE token = ?').run(token);
    res.setHeader('Set-Cookie', 'sid=; HttpOnly; SameSite=Lax; Path=/; Max-Age=0');
    res.json({ ok: true });
  });

  router.post('/password', requireAuth, (req, res) => {
    const { current, next: pw } = req.body || {};
    if (!verifyPassword(String(current || ''), req.user.password_hash)) return res.status(400).json({ error: 'รหัสผ่านเดิมไม่ถูกต้อง' });
    if (!pw || pw.length < 6) return res.status(400).json({ error: 'รหัสผ่านใหม่อย่างน้อย 6 ตัว' });
    db.prepare('UPDATE users SET password_hash = ? WHERE id = ?').run(hashPassword(pw), req.user.id);
    res.json({ ok: true });
  });

  // ---- user admin ----
  const users = express.Router();
  users.use(requireAuth, requireAdmin);
  users.get('/', (req, res) => res.json(db.prepare('SELECT * FROM users ORDER BY id').all().map(publicUser)));
  users.post('/', (req, res) => {
    const { username, password, display_name, role } = req.body || {};
    if (!username || !password || password.length < 6) return res.status(400).json({ error: 'กรอกชื่อผู้ใช้และรหัสผ่านอย่างน้อย 6 ตัว' });
    try {
      const r = db.prepare('INSERT INTO users (username, password_hash, display_name, role) VALUES (?, ?, ?, ?)')
        .run(username.trim(), hashPassword(password), display_name || username, role === 'admin' ? 'admin' : 'user');
      res.json(publicUser(db.prepare('SELECT * FROM users WHERE id = ?').get(r.lastInsertRowid)));
    } catch (e) {
      res.status(400).json({ error: 'ชื่อผู้ใช้นี้มีอยู่แล้ว' });
    }
  });
  users.put('/:id', (req, res) => {
    const id = Number(req.params.id);
    const u = db.prepare('SELECT * FROM users WHERE id = ?').get(id);
    if (!u) return res.status(404).json({ error: 'ไม่พบผู้ใช้' });
    const { display_name, role, active, password } = req.body || {};
    if (id === req.user.id && (role === 'user' || active === false)) return res.status(400).json({ error: 'ลดสิทธิ์หรือปิดบัญชีตัวเองไม่ได้' });
    db.prepare('UPDATE users SET display_name = ?, role = ?, active = ? WHERE id = ?').run(
      display_name ?? u.display_name, role === 'admin' || role === 'user' ? role : u.role,
      active === undefined ? u.active : active ? 1 : 0, id);
    if (password) {
      if (password.length < 6) return res.status(400).json({ error: 'รหัสผ่านอย่างน้อย 6 ตัว' });
      db.prepare('UPDATE users SET password_hash = ? WHERE id = ?').run(hashPassword(password), id);
      db.prepare('DELETE FROM sessions WHERE user_id = ?').run(id);
    }
    if (active === false) db.prepare('DELETE FROM sessions WHERE user_id = ?').run(id);
    res.json(publicUser(db.prepare('SELECT * FROM users WHERE id = ?').get(id)));
  });

  return { router, users, requireAuth, requireAdmin, csrfGuard, hashPassword };
}

module.exports = { createAuth };
