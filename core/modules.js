// Module loader. Every folder in /modules with a module.js is a plug-in:
//
//   module.exports = {
//     id: 'rental',                 // unique, used in URLs and as the DB file name
//     name: 'รถเช่า', icon: '🚗', version: '1.0.0',
//     menu: [{ label, path }],      // path is under /m/<id>/
//     customerGroup: 'รถเช่า',      // optional: customers can be tagged with this module's group (key = id)
//     migrations: [sql, ...],       // run against the module's OWN database (data/modules/<id>.db)
//     setup(ctx) {}                 // register routes on ctx.router (mounted at /api/m/<id>, login required)
//   }
//
// ctx = { id, db, router, publicRouter, core: { customers, line }, tx, requireAdmin, dataDir }
// publicRouter is mounted at /p/<id> WITHOUT login — only for things like share links guarded by a secret token.
const fs = require('fs');
const path = require('path');
const express = require('express');
const { openDb, migrate, tx } = require('./db');

function loadModules({ app, coreDb, coreApi, auth, modulesDir, dataDir }) {
  const loaded = [];
  if (!fs.existsSync(modulesDir)) return loaded;

  const isEnabled = id => !!coreDb.prepare('SELECT enabled FROM modules WHERE id = ?').get(id)?.enabled;

  for (const dir of fs.readdirSync(modulesDir)) {
    const entry = path.join(modulesDir, dir, 'module.js');
    if (!fs.existsSync(entry)) continue;
    let mod;
    try {
      mod = require(entry);
      if (!mod.id || !/^[a-z0-9_-]+$/.test(mod.id)) throw new Error('invalid module id');
      coreDb.prepare('INSERT OR IGNORE INTO modules (id) VALUES (?)').run(mod.id);

      const db = openDb(path.join(dataDir, 'modules', `${mod.id}.db`));
      migrate(db, mod.migrations || []);

      const router = express.Router();
      const publicRouter = express.Router();
      mod.setup?.({ id: mod.id, db, router, publicRouter, core: coreApi, tx: fn => tx(db, fn), requireAdmin: auth.requireAdmin, dataDir });

      const gate = (req, res, next) => (isEnabled(mod.id) ? next() : res.status(404).json({ error: 'โมดูลถูกปิดใช้งาน' }));
      app.use(`/api/m/${mod.id}`, auth.requireAuth, gate, router);
      app.use(`/p/${mod.id}`, gate, publicRouter);
      const pub = path.join(modulesDir, dir, 'public');
      if (fs.existsSync(pub)) app.use(`/m/${mod.id}`, express.static(pub));

      loaded.push({ id: mod.id, name: mod.name || mod.id, icon: mod.icon || '📦', version: mod.version || '', description: mod.description || '', menu: mod.menu || [], customer_group: mod.customerGroup || '' });
      console.log(`[module] loaded ${mod.id}`);
    } catch (e) {
      console.error(`[module] failed to load ${dir}:`, e);
    }
  }

  const router = express.Router();
  router.get('/', (req, res) => res.json(loaded.map(m => ({ ...m, enabled: isEnabled(m.id) }))));
  router.put('/:id', auth.requireAdmin, (req, res) => {
    if (!loaded.some(m => m.id === req.params.id)) return res.status(404).json({ error: 'ไม่พบโมดูล' });
    coreDb.prepare('UPDATE modules SET enabled = ? WHERE id = ?').run(req.body?.enabled ? 1 : 0, req.params.id);
    res.json({ ok: true });
  });
  return { loaded, router };
}

module.exports = { loadModules };
