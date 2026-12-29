const { createService } = require('./service');

module.exports = function setup({ db, router, core, tx }) {
  const svc = createService(db, core.customers, tx);
  core.customers.registerUsage(id => svc.customerUsage(id));
  // tag every customer this module already uses with the 'rental' group (idempotent)
  const used = db.prepare(`SELECT customer_id AS id FROM income_rows WHERE customer_id IS NOT NULL
    UNION SELECT customer_id FROM contracts WHERE customer_id IS NOT NULL UNION SELECT guarantor_id FROM contracts WHERE guarantor_id IS NOT NULL
    UNION SELECT customer_id FROM receipts WHERE customer_id IS NOT NULL`).all();
  for (const { id } of used) core.customers.addGroup(id, 'rental');

  const wrap = fn => (req, res) => {
    try { res.json(fn(req) ?? { ok: true }); } catch (e) { res.status(400).json({ error: e.message }); }
  };
  const ym = req => {
    const y = Number(req.params.year), m = Number(req.params.month);
    if (!(y >= 2000 && y <= 2200) || !(m >= 1 && m <= 12)) throw new Error('ปี/เดือนไม่ถูกต้อง');
    return [y, m];
  };
  const kind = req => {
    if (!['income', 'expense'].includes(req.params.kind)) throw new Error('ประเภทไม่ถูกต้อง');
    return req.params.kind;
  };

  router.get('/cars', wrap(() => svc.listCars()));
  router.get('/cars/:id', wrap(req => { const c = svc.getCar(Number(req.params.id)); if (!c) throw new Error('ไม่พบรถ'); return c; }));
  router.post('/cars', wrap(req => svc.saveCar(req.body || {})));
  router.put('/cars/:id', wrap(req => svc.saveCar(req.body || {}, Number(req.params.id))));
  router.delete('/cars/:id', wrap(req => svc.deleteCar(Number(req.params.id))));

  router.get('/month/:year/:month', wrap(req => svc.getMonth(...ym(req))));
  router.post('/month/:year/:month/copy-previous', wrap(req => svc.copyFromPrevious(...ym(req))));
  router.post('/month/:year/:month/:kind', wrap(req => {
    const [y, m] = ym(req);
    return kind(req) === 'income' ? svc.addIncomeRow(y, m, req.body || {}) : svc.addExpenseRow(y, m, req.body || {});
  }));
  router.put('/rows/:kind/:id', wrap(req => (kind(req) === 'income'
    ? svc.updateIncomeRow(Number(req.params.id), req.body || {})
    : svc.updateExpenseRow(Number(req.params.id), req.body || {}))));
  router.delete('/rows/:kind/:id', wrap(req => { svc.deleteRow(kind(req), Number(req.params.id)); }));
  router.post('/cells/:kind', wrap(req => ({ updated: svc.setCells(kind(req), (req.body?.changes || []).slice(0, 5000)) })));

  router.get('/summary/:year', wrap(req => svc.getSummary(Number(req.params.year))));
  router.get('/customers', wrap(req => core.customers.search(req.query.q || '', 1000)));
};
