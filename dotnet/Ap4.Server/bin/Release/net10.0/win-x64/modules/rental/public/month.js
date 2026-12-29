import { mountShell, api, esc, toast } from '/shell.js';
import { Grid } from './grid.js';
import { MONTHS_FULL, WEEKDAYS, be, money, params, monthTabs, yearSelect } from './common.js';

const API = '/api/m/rental';
const { year, month } = params();
await mountShell({ title: `${MONTHS_FULL[month - 1]} ${be(year)}` });

document.getElementById('title').textContent = `${MONTHS_FULL[month - 1]} ${be(year)}`;
document.getElementById('tabs').innerHTML = monthTabs(year, month);
document.getElementById('yearBox').append(yearSelect(year, y => { location.href = `month.html?y=${y}&m=${month}`; }));

const statusEl = document.getElementById('status');
const setStatus = (text, cls = '') => { statusEl.textContent = text; statusEl.className = 'status ' + cls; };

let data = { cars: [], income: [], expense: [], days: 31 };
const carById = id => data.cars.find(c => c.id === id);
const isWeekend = d => [0, 6].includes(new Date(year, month - 1, d).getDay());
const rowTotal = row => Object.values(row.cells).reduce((s, c) => s + (c.amount || 0), 0);
const dayTotal = (rows, d) => rows.reduce((s, r) => s + (r.cells[d]?.amount || 0), 0);
const sumAll = rows => rows.reduce((s, r) => s + rowTotal(r), 0);

// Map pasted/typed text to a car id: accepts id, code (ตั๊ก#1), plate, or part of the name.
function resolveCar(value) {
  const v = String(value ?? '').trim();
  if (!v) return null;
  if (data.cars.some(c => String(c.id) === v)) return Number(v);
  const n = v.replace(/\s+/g, '').toLowerCase();
  const hit = data.cars.find(c => [c.code, c.plate, c.name].some(x => x && x.replace(/\s+/g, '').toLowerCase() === n))
    || data.cars.find(c => c.name.replace(/\s+/g, '').toLowerCase().includes(n) || n.includes((c.plate || '~~').replace(/\s+/g, '').toLowerCase()));
  return hit ? hit.id : undefined;
}

const carOptions = (row, allowNone) => [
  ...(allowNone ? [{ value: '', label: '— ทั่วไป / อื่นๆ —' }] : [{ value: '', label: '— เลือกรถ —' }]),
  ...data.cars.filter(c => c.active || c.id === row.car_id).map(c => ({ value: String(c.id), label: `${c.name}${c.code ? ` (${c.code})` : ''}` })),
];
const carDisplay = (row, none) => {
  const c = carById(row.car_id);
  return c ? `${esc(c.name)}<span class="sub">${esc(c.code)}</span>` : `<span class="muted">${none}</span>`;
};

function dayColumns() {
  return Array.from({ length: data.days }, (_, i) => {
    const d = i + 1;
    return {
      key: 'd' + d, day: d, type: 'day', width: 56,
      headHtml: `${d}<small>${WEEKDAYS[new Date(year, month - 1, d).getDay()]}</small>`,
      headCls: isWeekend(d) ? 'weekend' : '',
      raw: row => { const c = row.cells[d]; return c ? (c.mark ?? c.amount) : ''; },
      display: row => { const c = row.cells[d]; return c ? esc(c.mark ?? money(c.amount)) : ''; },
      cls: row => (row.cells[d]?.mark ? 'mark ' : '') + (isWeekend(d) ? 'weekend' : ''),
    };
  });
}

const totalFooter = (rowsFn, label) => ({
  cell: (c, ci) => {
    if (c.type === 'day') return money(dayTotal(rowsFn(), c.day), true);
    if (c.key === 'total') return money(sumAll(rowsFn()));
    if (ci === 1) return label;
    return '';
  },
});

// ---------- grids ----------
const incomeGrid = new Grid(document.getElementById('incomeGrid'), {
  emptyText: 'ยังไม่มีแถว — กด "+ เพิ่มแถวรายได้" หรือ "คัดลอกจากเดือนก่อน"',
  rowClass: row => (carById(row.car_id)?.cost_type === 'ค่าเช่าช่วง' ? 'sublease' : ''),
  columns: [
    { key: 'no', title: '#', type: 'readonly', width: 34, sticky: true, display: (row, r) => r + 1 },
    { key: 'car_id', title: 'รถ', type: 'select', width: 200, sticky: true, raw: row => row.car_id ?? '', copy: row => carById(row.car_id)?.name ?? '', options: row => carOptions(row, false), display: row => carDisplay(row, 'เลือกรถ') },
    { key: 'renter_name', title: 'ผู้เช่า', type: 'text', width: 150, sticky: true, list: 'customerList', raw: row => row.customer_name || '', display: row => esc(row.customer_name || '') },
    { key: 'rate', title: 'ค่าเช่า/วัน', type: 'number', width: 70, align: 'right', raw: row => row.rate ?? '', display: row => money(row.rate) },
    { key: 'deposit', title: 'ประกัน/ดาวน์', type: 'text', width: 110, raw: row => row.deposit, display: row => esc(row.deposit) },
    ...dayColumns(),
    { key: 'total', title: 'รวม', type: 'total', width: 90, display: row => money(rowTotal(row)) },
    { key: 'note', title: 'หมายเหตุ', type: 'text', width: 140, raw: row => row.note, display: row => esc(row.note) },
    { key: 'act', title: '', type: 'action', width: 74, display: () => `<button class="icon-btn" data-action="fill" title="ใส่ค่าเช่าทุกวันที่ยังว่าง">เติม</button><button class="icon-btn del" data-action="delete" title="ลบแถว">✕</button>` },
  ],
  footer: [totalFooter(() => data.income, 'รวมรายได้')],
  onChange: ch => saveChanges('income', ch),
  onAction: (act, row) => rowAction('income', act, row),
});

const expenseGrid = new Grid(document.getElementById('expenseGrid'), {
  emptyText: 'ยังไม่มีรายจ่าย',
  rowClass: row => (carById(row.car_id)?.cost_type === 'ค่าเช่าช่วง' ? 'sublease' : ''),
  columns: [
    { key: 'no', title: '#', type: 'readonly', width: 34, sticky: true, display: (row, r) => r + 1 },
    { key: 'car_id', title: 'รถ', type: 'select', width: 200, sticky: true, raw: row => row.car_id ?? '', copy: row => carById(row.car_id)?.name ?? '', options: row => carOptions(row, true), display: row => carDisplay(row, 'ทั่วไป/อื่นๆ') },
    { key: 'description', title: 'รายการ', type: 'text', width: 150, sticky: true, list: 'expenseList', raw: row => row.description, display: row => (row.source ? `<span title="มาจากประวัติรถ (ภาษี/ประกัน/บำรุงรักษา) — แก้ยอดที่นี่ ระบบอัปเดตประวัติให้">🔧</span> ` : '') + esc(row.description) },
    { key: 'recurring', title: 'ประจำ', type: 'bool', width: 46, raw: row => !!row.recurring },
    ...dayColumns(),
    { key: 'total', title: 'รวม', type: 'total', width: 90, display: row => money(rowTotal(row)) },
    { key: 'note', title: 'หมายเหตุ', type: 'text', width: 140, raw: row => row.note, display: row => esc(row.note) },
    { key: 'act', title: '', type: 'action', width: 40, display: () => `<button class="icon-btn del" data-action="delete" title="ลบแถว">✕</button>` },
  ],
  footer: [totalFooter(() => data.expense, 'รวมรายจ่าย')],
  onChange: ch => saveChanges('expense', ch),
  onAction: (act, row) => rowAction('expense', act, row),
});
expenseGrid.wrap.querySelector('table')?.classList.add('expense');

function renderAll() {
  incomeGrid.setRows(data.income);
  expenseGrid.setRows(data.expense);
  expenseGrid.wrap.querySelector('table').classList.add('expense');
  const inc = sumAll(data.income), exp = sumAll(data.expense), profit = inc - exp;
  document.getElementById('kIncome').textContent = money(inc);
  document.getElementById('kExpense').textContent = money(exp);
  const kp = document.getElementById('kProfit');
  kp.textContent = money(profit);
  kp.classList.toggle('neg', profit < 0);
}

async function load() {
  data = await api(`${API}/month/${year}/${month}`);
  const custs = await api(`${API}/customers`);
  document.getElementById('customerList').innerHTML = custs.map(c => `<option value="${esc(c.name)}">`).join('');
  const descs = [...new Set(['ค่างวด', 'ค่าเช่าช่วง', 'ค่าเนต', 'เช็คระยะ', 'ประกัน', 'พ.ร.บ.', 'ภาษี', 'ยาง', 'ซ่อม', 'GPS', ...data.expense.map(r => r.description)])].filter(Boolean);
  let dl = document.getElementById('expenseList');
  if (!dl) { dl = document.createElement('datalist'); dl.id = 'expenseList'; document.body.append(dl); }
  dl.innerHTML = descs.map(d => `<option value="${esc(d)}">`).join('');
  renderAll();
}

// ---------- saving ----------
let queue = Promise.resolve();
function saveChanges(kind, changes) {
  const rows = data[kind];
  const cellChanges = [];
  const rowChanges = new Map();
  for (const { row, col, value } of changes) {
    if (col.type === 'day') {
      cellChanges.push({ row_id: row.id, day: col.day, value });
      const v = String(value).trim(), n = v.replace(/,/g, '');
      if (!v) delete row.cells[col.day];
      else row.cells[col.day] = /^-?\d+(\.\d+)?$/.test(n) ? { amount: Number(n), mark: null } : { amount: null, mark: v };
    } else {
      let v = value;
      if (col.key === 'car_id') {
        v = resolveCar(value);
        if (v === undefined) { toast(`ไม่พบรถ "${value}"`, true); continue; }
      }
      if (col.key === 'recurring') v = !!String(value).trim() && !['0', 'false', 'no'].includes(String(value).trim().toLowerCase());
      const ch = rowChanges.get(row.id) || {};
      ch[col.key] = v;
      rowChanges.set(row.id, ch);
    }
  }
  renderAll(); // optimistic
  queue = queue.then(async () => {
    setStatus('กำลังบันทึก…', 'saving');
    try {
      if (cellChanges.length) await api(`${API}/cells/${kind}`, { method: 'POST', body: { changes: cellChanges } });
      for (const [id, body] of rowChanges) {
        const updated = await api(`${API}/rows/${kind}/${id}`, { method: 'PUT', body });
        const i = rows.findIndex(r => r.id === id);
        if (i >= 0) rows[i] = updated;
      }
      if (rowChanges.size) renderAll();
      setStatus('บันทึกแล้ว ✓');
    } catch (e) {
      setStatus('บันทึกไม่สำเร็จ', 'error');
      toast(e.message, true);
      await load();
    }
  });
}

async function rowAction(kind, act, row) {
  if (act === 'delete') {
    const label = kind === 'income' ? (carById(row.car_id)?.name || 'แถวนี้') : (row.description || 'แถวนี้');
    const extra = row.source ? '\n(รายการนี้มาจากประวัติรถ ประวัติยังอยู่ แต่จะไม่นับเป็นรายจ่ายแล้ว)' : '';
    if (!confirm(`ลบ "${label}" และตัวเลขทั้งเดือนของแถวนี้?${extra}`)) return;
    await api(`${API}/rows/${kind}/${row.id}`, { method: 'DELETE' });
    data[kind] = data[kind].filter(r => r.id !== row.id);
    renderAll();
    setStatus('ลบแล้ว ✓');
  }
  if (act === 'fill') {
    const rate = row.rate ?? carById(row.car_id)?.default_rate;
    if (!rate) return toast('ใส่ค่าเช่า/วันก่อน', true);
    const changes = [];
    for (let d = 1; d <= data.days; d++) if (!row.cells[d]) changes.push({ row, col: { type: 'day', day: d }, value: String(rate) });
    if (!changes.length) return toast('ทุกวันมีค่าแล้ว');
    saveChanges('income', changes);
  }
}

async function addRow(kind) {
  const row = await api(`${API}/month/${year}/${month}/${kind}`, { method: 'POST', body: {} });
  data[kind].push(row);
  renderAll();
  const grid = kind === 'income' ? incomeGrid : expenseGrid;
  grid.wrap.focus();
  grid.select(data[kind].length - 1, 1);
  grid.startEdit();
}
document.getElementById('addIncome').onclick = () => addRow('income');
document.getElementById('addExpense').onclick = () => addRow('expense');
document.getElementById('copyBtn').onclick = async () => {
  try {
    const r = await api(`${API}/month/${year}/${month}/copy-previous`, { method: 'POST', body: {} });
    toast(`คัดลอกรายได้ ${r.income} แถว รายจ่ายประจำ ${r.expense} แถว`);
    load();
  } catch (e) { toast(e.message, true); }
};

load();
