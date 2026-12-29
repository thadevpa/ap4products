const path = require('path');
const express = require('express');
const { openDb, migrate } = require('./core/db');
const coreSchema = require('./core/schema');
const { createAuth } = require('./core/auth');
const { createCustomers } = require('./core/customers');
const { createLine } = require('./core/line');
const { createAi } = require('./core/ai');
const { loadModules } = require('./core/modules');

const PORT = Number(process.env.PORT) || 3000;
const DATA_DIR = process.env.DATA_DIR || path.join(__dirname, 'data');

const coreDb = openDb(path.join(DATA_DIR, 'core.db'));
migrate(coreDb, coreSchema);

const app = express();
app.disable('x-powered-by');
const auth = createAuth(coreDb);
const customers = createCustomers(coreDb);
const line = createLine(coreDb, { requireAdmin: auth.requireAdmin });
const ai = createAi(coreDb, { requireAdmin: auth.requireAdmin });

// LINE webhook: public (LINE's servers call it), verified by signature over the raw body — so it sits before express.json
app.post('/line/webhook', express.raw({ type: '*/*', limit: '1mb' }), line.webhook);
app.use(express.json({ limit: '5mb' }));

app.use('/api', auth.csrfGuard);
app.use('/api/auth', auth.router);
app.use('/api/users', auth.users);
app.use('/api/customers', auth.requireAuth, customers.router);
app.use('/api/line', auth.requireAuth, line.router);
app.use('/api/ai', auth.requireAuth, ai.router);

const modules = loadModules({
  app, coreDb, auth,
  coreApi: { customers: customers.api, line: line.api, ai: ai.api },
  modulesDir: path.join(__dirname, 'modules'),
  dataDir: DATA_DIR,
});
app.use('/api/modules', auth.requireAuth, modules.router);

app.use(express.static(path.join(__dirname, 'core', 'public')));
app.use('/api', (req, res) => res.status(404).json({ error: 'ไม่พบ API' }));
app.use((err, req, res, next) => {
  console.error(err);
  res.status(500).json({ error: err.message || 'เกิดข้อผิดพลาด' });
});

app.listen(PORT, () => console.log(`AP4 running at http://localhost:${PORT}`));
