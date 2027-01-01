import { mountShell, api, esc, toast } from '/shell.js';
import { lineBadge, showLinkCode } from '/line-link.js';
import { splitVat } from './vat.js';
import { Grid } from './grid.js';
import { MONTHS_FULL, WEEKDAYS, be, money, params, monthTabs, yearSelect, balanceHtml, progressHtml, balanceDetail, CONTRACT_KINDS } from './common.js';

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
      display: row => { const c = row.cells[d]; return c ? esc(c.mark ?? money(c.amount)) + slipTag(row, d) : ''; },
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
const incomeGrid = new Grid(document.getElementById('incomeGrid'), { // rows alternate yellow/orange (rental.css)
  emptyText: 'ยังไม่มีแถว — กด "+ เพิ่มรายได้" หรือ "คัดลอกจากเดือนก่อน"',
  columns: [
    { key: 'no', title: '#', type: 'readonly', width: 34, sticky: true, display: (row, r) => r + 1 },
    { key: 'car_id', title: 'รถ', type: 'select', width: 200, sticky: true, raw: row => row.car_id ?? '', copy: row => carById(row.car_id)?.name ?? '', options: row => carOptions(row, false), display: row => carDisplay(row, 'เลือกรถ') },
    { key: 'renter_name', title: 'ผู้เช่า', type: 'text', width: 150, sticky: true, list: 'customerList', raw: row => row.customer_name || '', display: row => esc(row.customer_name || '') },
    { key: 'rate', title: 'ค่าเช่า/วัน', type: 'number', width: 70, align: 'right', raw: row => row.rate ?? '', display: row => money(row.rate) },
    { key: 'deposit', title: 'ประกัน/ดาวน์', type: 'text', width: 110, raw: row => row.deposit, display: row => esc(row.deposit) },
    ...dayColumns(),
    { key: 'total', title: 'รวม', type: 'total', width: 90, display: row => money(rowTotal(row)) },
    { key: 'note', title: 'หมายเหตุ', type: 'text', width: 190, raw: row => row.note, display: row => arrearsNote(row) + esc(row.note) },
    { key: 'act', title: '', type: 'action', width: 40, display: () => `<button class="icon-btn del" data-action="delete" title="ลบแถว">✕</button>` },
  ],
  footer: [totalFooter(() => data.income, 'รวมรายได้')],
  onChange: ch => saveChanges('income', ch),
  onColor: ch => saveColors('income', ch),
  menuItems: (row, col) => (col.type === 'day' ? [...slipMenu(row, col.day), { label: `💬 แจ้งยอดค้างทาง LINE (วันที่ ${col.day})`, run: () => openNotice(row, col.day) }] : []),
  onAction: (act, row) => rowAction('income', act, row),
});

const expenseGrid = new Grid(document.getElementById('expenseGrid'), {
  emptyText: 'ยังไม่มีรายจ่าย',
  columns: [
    { key: 'no', title: '#', type: 'readonly', width: 34, sticky: true, display: (row, r) => r + 1 },
    { key: 'car_id', title: 'รถ', type: 'select', width: 200, sticky: true, raw: row => row.car_id ?? '', copy: row => carById(row.car_id)?.name ?? '', options: row => carOptions(row, true), display: row => carDisplay(row, 'ทั่วไป/อื่นๆ') },
    { key: 'description', title: 'รายการ', type: 'text', width: 150, sticky: true, list: 'expenseList', raw: row => row.description, display: row => (row.source ? `<span title="มาจากประวัติรถ (ภาษี/ประกัน/บำรุงรักษา) — แก้ยอดที่นี่ ระบบอัปเดตประวัติให้">🔧</span> ` : '') + esc(row.description) },
    { key: 'recurring', title: 'ประจำ', type: 'bool', width: 46, raw: row => !!row.recurring },
    ...dayColumns().map(c => ({ ...c, display: row => vatTag(row, c.day) + c.display(row) })),
    { key: 'total', title: 'รวม', type: 'total', width: 90, display: row => money(rowTotal(row)) },
    { key: 'note', title: 'หมายเหตุ', type: 'text', width: 140, raw: row => row.note, display: row => esc(row.note) },
    { key: 'act', title: '', type: 'action', width: 40, display: () => `<button class="icon-btn del" data-action="delete" title="ลบแถว">✕</button>` },
  ],
  footer: [totalFooter(() => data.expense, 'รวมรายจ่าย')],
  onChange: ch => saveChanges('expense', ch),
  onColor: ch => saveColors('expense', ch),
  menuItems: (row, col) => (col.type === 'day' && row.cells[col.day]?.amount > 0 ? [...slipMenu(row, col.day), { label: `🧾 กรอก/แก้ไข VAT (วันที่ ${col.day})`, run: () => openVat(row, col.day) }] : []),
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

// VAT entered for expense cells: 'row:day' -> { vat, claim, doc_no, ... }
let vatCells = new Map();
function vatTag(row, day) {
  const v = vatCells.get(`${row.id}:${day}`);
  if (!v?.vat || !row.cells[day]?.amount) return '';
  return `<span class="vat-tag${v.claim && !v.warn ? '' : ' part'}" title="VAT ${money(v.vat)} บาท${v.warn ? ` · ${esc(v.warn)}` : v.claim ? ` · ใบกำกับ ${esc(v.doc_no)}` : ' · ยังไม่ใช้เครดิตภาษีซื้อ'}">V</span>`;
}
// transfer slips matched to (or recorded in) a cell: 'income:row:day' -> slip ids
let slipCells = new Map();
const slipsOf = (row, day) => (row.cells[day]?.amount ? slipCells.get(`${data.income.includes(row) ? 'income' : 'expense'}:${row.id}:${day}`) || [] : []);
const slipUrl = id => `${API}/slips/${id}/image`;
function slipTag(row, day) {
  const ids = slipsOf(row, day);
  return ids.length ? `<a class="slip-tag" href="${slipUrl(ids[0])}" target="_blank" title="เปิดดูสลิป${ids.length > 1 ? ` (มี ${ids.length} ใบ คลิกขวาเพื่อเลือก)` : ''}">สลิป</a>` : '';
}
const slipMenu = (row, day) => slipsOf(row, day).map(id => ({ label: `📎 เปิดดูสลิป #${id}`, run: () => window.open(slipUrl(id), '_blank') }));
const loadSlips = async () => {
  slipCells = new Map();
  for (const s of await api(`${API}/slips/month/${year}/${month}`)) { const k = `${s.kind}:${s.row_id}:${s.day}`; slipCells.set(k, [...(slipCells.get(k) || []), s.id]); }
};
const loadVat = async () => { vatCells = new Map((await api(`${API}/vat/cells/${year}/${month}`)).map(v => [`${v.row_id}:${v.day}`, v])); };

async function load() {
  await Promise.all([loadVat(), loadSlips()].map(p => p.catch(err => toast(err.message, true))));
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
      if (kind === 'income') refreshArrears();
    } catch (e) {
      setStatus('บันทึกไม่สำเร็จ', 'error');
      toast(e.message, true);
      await load();
    }
  });
}

function saveColors(kind, changes) {
  queue = queue.then(async () => {
    setStatus('กำลังบันทึก…', 'saving');
    try { await api(`${API}/colors/${kind}`, { method: 'POST', body: { changes } }); setStatus('บันทึกแล้ว ✓'); }
    catch (e) { setStatus('บันทึกไม่สำเร็จ', 'error'); toast(e.message, true); await load(); }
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

// ---------- popup: tell the renter on LINE what is outstanding up to the clicked day ----------
const nDlg = document.getElementById('noticeDlg'), nf = document.getElementById('noticeForm'), nEl = id => document.getElementById(id);
let notice = null;
async function openNotice(row, day) {
  let i;
  try { await queue; i = await api(`${API}/arrears-notice?row_id=${row.id}&day=${day}`); } // after pending saves, so the amount is current
  catch (err) { toast(err.message, true); return; }
  notice = { row_id: row.id, day };
  nf.reset();
  nEl('nWho').innerHTML = `<div>ผู้เช่า: <b>${esc(i.customer_name || 'ไม่ระบุ')}</b> ${i.customer_id ? lineBadge(i.linked ? { display_name: i.line_name } : null) : ''}</div>
    <div>รถ: ${esc(i.car_name || '-')}</div><div>${i.basis === 'contract' ? 'ค้างถึงวันที่' : 'ค่าเช่าวันที่'}: ${day} ${MONTHS_FULL[month - 1]} ${be(year)}</div>`;
  nf.elements.amount.value = i.amount > 0 ? money(i.amount) : '';
  const hint = [i.basis === 'contract'
    ? (i.amount > 0 ? `คิดจากสัญญา ${i.contract_no || ''} ≈ ${i.days} วัน หักยอดที่จ่ายแล้วทั้งหมด` : 'ตามสัญญาไม่มียอดค้างถึงวันนี้')
    : 'ไม่พบสัญญาที่คำนวณยอดได้ของผู้เช่าคนนี้ จึงใส่เฉพาะค่าเช่าที่ขาดของวันนี้ แก้ยอดได้'];
  if (i.last_sent) hint.push(`แจ้งครั้งล่าสุด ${new Date(i.last_sent.replace(' ', 'T') + 'Z').toLocaleString('th-TH', { dateStyle: 'short', timeStyle: 'short' })}`);
  const stop = !i.customer_id ? 'แถวนี้ยังไม่ได้ระบุผู้เช่า' : !i.configured ? 'ยังไม่ได้ตั้งค่า LINE (ตั้งค่าระบบ › LINE)' : !i.linked ? 'ผู้เช่ายังไม่ได้ผูก LINE จึงส่งไม่ได้' : '';
  if (stop) hint.push(stop);
  nEl('nHint').innerHTML = hint.map(esc).join('<br>');
  nEl('nSend').disabled = !!stop;
  nEl('nLink').hidden = !(i.configured && i.customer_id && !i.linked);
  nEl('nLink').onclick = () => { nDlg.close(); showLinkCode(i.customer_id).catch(err => toast(err.message, true)); };
  nDlg.showModal();
}
nEl('nCancel').onclick = () => nDlg.close();
nf.onsubmit = async e => {
  e.preventDefault();
  if (nEl('nSend').disabled) return;
  nEl('nSend').disabled = true;
  try {
    await api(`${API}/arrears-notice`, { method: 'POST', body: { ...notice, amount: nf.elements.amount.value, note: nf.elements.note.value } });
    nDlg.close(); toast('ส่งแจ้งยอดค้างทาง LINE แล้ว');
  } catch (err) { toast(err.message, true); nEl('nSend').disabled = false; }
};

// ---------- popup: VAT of one expense cell ----------
const vDlg = document.getElementById('vatDlg'), vf = document.getElementById('vatForm');
document.getElementById('vatLink').href = `vat.html?y=${year}&m=${month}`;
let vatCell = null;
async function openVat(row, day) {
  try { await queue; await loadVat(); } catch (err) { toast(err.message, true); return; } // after pending saves
  const v = vatCells.get(`${row.id}:${day}`) || {}, amount = row.cells[day]?.amount;
  if (!(amount > 0)) return;
  vatCell = { row_id: row.id, day, amount };
  vf.reset();
  document.getElementById('vWho').innerHTML = `<div>รายการ: <b>${esc(row.description || '-')}</b> ${esc(carById(row.car_id)?.name || '')}</div><div>วันที่ ${day} ${MONTHS_FULL[month - 1]} ${be(year)} · ยอดเงิน <b>${money(amount)}</b> บาท</div>${v.warn ? `<div style="color:#b45309">⚠ ${esc(v.warn)}</div>` : ''}`;
  for (const k of ['doc_no', 'party_name', 'party_tax_id', 'party_branch']) vf.elements[k].value = v[k] || '';
  vf.elements.doc_date.value = v.doc_date || `${year}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`;
  vf.elements.vat.value = v.vat ? money(v.vat) : '';
  document.getElementById('vClear').hidden = !v.row_id;
  document.getElementById('vSave').disabled = false;
  vDlg.showModal();
}
async function saveVat(body) {
  const btn = document.getElementById('vSave');
  if (btn.disabled) return;
  btn.disabled = true;
  try { await api(`${API}/vat/expense`, { method: 'POST', body: { row_id: vatCell.row_id, day: vatCell.day, ...body } }); await loadVat(); vDlg.close(); renderAll(); toast('บันทึก VAT แล้ว'); }
  catch (err) { toast(err.message, true); } finally { btn.disabled = false; }
}
vf.onsubmit = e => { e.preventDefault(); saveVat(Object.fromEntries(new FormData(vf))); };
document.getElementById('vClear').onclick = () => saveVat({});
document.getElementById('vCancel').onclick = () => vDlg.close();
document.getElementById('vVat7').onclick = () => { vf.elements.vat.value = money(splitVat(vatCell.amount, 'incl').vat); };

// ---------- popup: add one income / expense ----------
const dlg = document.getElementById('entryDlg'), ef = document.getElementById('entryForm'), eHint = document.getElementById('entryHint');
let entryKind = 'income', entryRows = []; // income rows of the month of the chosen date
const isoToday = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };
const entryYmd = () => ef.elements.date.value.split('-').map(Number);

function openEntry(kind) {
  entryKind = kind;
  const inc = kind === 'income';
  ef.reset();
  document.getElementById('entryTitle').textContent = inc ? 'เพิ่มรายได้' : 'เพิ่มรายจ่าย';
  ef.elements.car_id.innerHTML = carOptions({}, !inc).map(o => `<option value="${o.value}">${esc(o.label)}</option>`).join('');
  ef.elements.car_id.required = inc;
  ef.elements.description.required = !inc;
  ef.querySelectorAll('[data-exp]').forEach(el => { el.hidden = inc; });
  ef.elements.date.value = isoToday();
  document.getElementById('eAmountL').textContent = inc ? 'ยอดเงิน (บาท)' : 'ยอดเงินรวม VAT (บาท)';
  document.getElementById('eInv').open = false;
  document.getElementById('entrySave').disabled = false;
  entryDate();
  dlg.showModal();
}
async function entryDate() {
  const date = ef.elements.date.value, [y, m] = entryYmd();
  entryRows = [];
  if (date && entryKind === 'income') {
    try {
      const rows = y === year && m === month ? data.income : (await api(`${API}/month/${y}/${m}`)).income;
      if (ef.elements.date.value !== date) return; // changed again meanwhile
      entryRows = rows;
    } catch { /* invalid year while typing: the server checks again */ }
  }
  entryCar();
}
function entryCar() {
  const car = Number(ef.elements.car_id.value), mine = car ? entryRows.filter(r => r.car_id === car) : [];
  const pick = entryKind === 'income' && mine.length > 1, sel = ef.elements.row_id;
  document.getElementById('eRowBox').hidden = !pick;
  document.getElementById('eHistBox').hidden = entryKind === 'income' || !car;
  sel.required = pick;
  sel.innerHTML = pick ? '<option value="">— เลือกผู้เช่า —</option>' + mine.map(r => `<option value="${r.id}">${esc(r.customer_name || 'ไม่ระบุผู้เช่า')}${r.rate ? ` (${money(r.rate)})` : ''}</option>`).join('') : '';
  entryHint();
}
function entryHint() {
  const [y, m, d] = entryYmd(), out = [];
  if (d && (y !== year || m !== month)) out.push(`จะบันทึกลงเดือน ${MONTHS_FULL[m - 1]} ${be(y)} (ไม่ใช่เดือนที่เปิดอยู่)`);
  if (d && entryKind === 'income' && ef.elements.car_id.value) {
    const mine = entryRows.filter(r => r.car_id === Number(ef.elements.car_id.value));
    const row = mine.length > 1 ? mine.find(r => r.id === Number(ef.elements.row_id.value)) : mine[0], c = row?.cells[d];
    if (!mine.length) out.push('รถคันนี้ยังไม่มีแถวในเดือนนี้ ระบบจะเพิ่มแถวให้');
    else if (c?.amount != null) out.push(`วันที่ ${d} มียอด ${money(c.amount)} อยู่แล้ว จะบวกเพิ่ม`);
    else if (c?.mark) out.push(`วันที่ ${d} ใส่ "${c.mark}" ไว้ จะถูกแทนด้วยยอดเงิน`);
  }
  eHint.textContent = out.join(' · ');
}
ef.elements.date.onchange = entryDate;
ef.elements.car_id.onchange = entryCar;
ef.elements.row_id.onchange = entryHint;
document.getElementById('entryCancel').onclick = () => dlg.close();
document.getElementById('eVat7').onclick = () => { const a = Number(ef.elements.amount.value.replace(/,/g, '')); if (a > 0) ef.elements.vat.value = money(splitVat(a, 'incl').vat); else toast('กรอกยอดเงินก่อน', true); };
document.getElementById('entryIncome').onclick = () => openEntry('income');
document.getElementById('entryExpense').onclick = () => openEntry('expense');
ef.onsubmit = async e => {
  e.preventDefault();
  const v = Object.fromEntries([...new FormData(ef)].map(([k, x]) => [k, String(x).trim()])), kind = entryKind, [y, m] = entryYmd();
  const amount = Number(v.amount.replace(/,/g, ''));
  if (!(amount > 0)) { toast('ยอดเงินต้องเป็นตัวเลขมากกว่า 0', true); ef.elements.amount.focus(); return; }
  if (kind === 'expense' && !v.description) { toast('กรอกรายการค่าใช้จ่ายก่อน', true); ef.elements.description.focus(); return; }
  const tax = { vat: v.vat, doc_no: v.doc_no, party_name: v.party_name, party_tax_id: v.party_tax_id };
  if (kind === 'income') for (const k in tax) delete v[k];
  const btn = document.getElementById('entrySave');
  btn.disabled = true;
  try {
    await queue; // finish pending saves first
    // the maintenance record posts its own expense row, so it is not entered twice
    if (kind === 'expense' && v.car_id && v.history) await api(`${API}/cars/${v.car_id}/maintenance`, { method: 'POST', body: { service_date: v.date, kind: v.description, description: v.note, amount, to_expense: true, expense_vat: tax } });
    else await api(`${API}/entries/${kind}`, { method: 'POST', body: { ...v, amount } });
  } catch (err) { toast(err.message, true); btn.disabled = false; return; }
  dlg.close();
  toast(`เพิ่ม${kind === 'income' ? 'รายได้' : 'รายจ่าย'} ${money(amount)} บาท${y === year && m === month ? '' : ` ในเดือน ${MONTHS_FULL[m - 1]} ${be(y)}`} แล้ว`);
  try { await load(); } catch (err) { toast(err.message, true); }
  if (kind === 'income') refreshArrears();
};

// template: car rows only (no renters, no amounts) from the latest earlier month; cars already in this month are skipped
document.getElementById('templateBtn').onclick = async e => {
  if ((data.income.length || data.expense.length) && !confirm('เดือนนี้มีข้อมูลแล้ว\nจะเพิ่มเฉพาะรถที่ยังไม่มีในตาราง ข้อมูลเดิมไม่เปลี่ยน ทำต่อไหม?')) return;
  const btn = e.currentTarget;
  btn.disabled = true;
  try {
    await queue; // finish pending saves first
    const r = await api(`${API}/month/${year}/${month}/template`, { method: 'POST', body: {} });
    const src = r.from ? `จาก ${MONTHS_FULL[r.from.month - 1]} ${be(r.from.year)}` : 'จากทะเบียนรถ';
    toast(r.income || r.expense ? `เพิ่มรายการรถ${src}: รายรับ ${r.income} แถว รายจ่าย ${r.expense} แถว` : 'มีรายการรถครบแล้ว ไม่มีแถวที่ต้องเพิ่ม');
    await load();
  } catch (err) { toast(err.message, true); }
  finally { btn.disabled = false; }
};
// every car in use, in all 12 months of the year on screen
document.getElementById('yearCarsBtn').onclick = async e => {
  const btn = e.currentTarget, cars = data.cars.filter(c => c.active);
  if (!confirm(`เพิ่มรถที่ใช้งาน ${cars.length} คัน ในตารางรายได้และรายจ่าย ทุกเดือนของปี ${be(year)}?\n\n${cars.map((c, i) => `${i + 1}. ${c.name}`).join('\n')}\n\nรถที่มีในเดือนนั้นแล้วจะข้ามไป ข้อมูลเดิมไม่เปลี่ยน`)) return;
  btn.disabled = true;
  try {
    await queue; // finish pending saves first
    const r = await api(`${API}/year/${year}/cars`, { method: 'POST', body: {} });
    toast(r.income || r.expense ? `เติมรถ ${r.cars} คัน ปี ${be(year)} แล้ว: รายได้ ${r.income} แถว รายจ่าย ${r.expense} แถว` : `ปี ${be(year)} มีรถครบทุกเดือนแล้ว`);
    await load();
  } catch (err) { toast(err.message, true); }
  finally { btn.disabled = false; }
};
document.getElementById('copyBtn').onclick = async () => {
  try {
    const r = await api(`${API}/month/${year}/${month}/copy-previous`, { method: 'POST', body: {} });
    toast(`คัดลอกรายได้ ${r.income} แถว รายจ่ายประจำ ${r.expense} แถว`);
    load();
  } catch (e) { toast(e.message, true); }
};

load();

// ---------- outstanding rent per car (contract terms, as of today) ----------
let arrearsByCar = new Map(); // car_id -> [{customer_id, tenant_name, balance, id}]
function arrearsNote(row) {
  let list = arrearsByCar.get(row.car_id);
  if (!list?.length) return '';
  // the contract of this row's renter, when the car has several
  const mine = list.filter(c => c.customer_id && c.customer_id === row.customer_id);
  if (mine.length) list = mine;
  return list.map(c => {
    const b = c.balance, tip = esc((list.length > 1 ? c.tenant_name + ': ' : '') + balanceDetail(b));
    const who = list.length > 1 ? esc(c.tenant_name) + ' ' : '';
    if (b.outstanding > 0) return `<a class="arr-note late" href="contract.html?id=${c.id}" title="${tip}">${who}ค้าง ${money(b.outstanding)} (≈${b.outstanding_days} วัน)</a>`;
    if (b.outstanding < 0) return `<a class="arr-note ahead" href="contract.html?id=${c.id}" title="${tip}">${who}ล่วงหน้า ${money(-b.outstanding)}</a>`;
    return b.elapsed_days ? `<a class="arr-note ok" href="contract.html?id=${c.id}" title="${tip}">${who}ไม่มีค้าง</a>` : '';
  }).join('');
}
let arrTimer;
function refreshArrears() { clearTimeout(arrTimer); arrTimer = setTimeout(loadArrears, 600); }

// outstanding rent of active contracts (as of today, from each contract's terms)
async function loadArrears() {
  let list;
  try { list = await api(`${API}/contracts/balances`); } catch { return; }
  arrearsByCar = new Map();
  for (const c of list) {
    if (!c.car_id || !c.balance || c.balance.missing) continue;
    if (c.status !== 'active' && !(c.balance.outstanding > 0)) continue; // cancelled: only while still owing
    if (!arrearsByCar.has(c.car_id)) arrearsByCar.set(c.car_id, []);
    arrearsByCar.get(c.car_id).push(c);
  }
  if (data) incomeGrid.setRows(data.income);
  const owing = list.filter(c => c.balance.outstanding > 0).sort((a, b) => b.balance.outstanding - a.balance.outstanding);
  const box = document.getElementById('kArrearsBox');
  box.hidden = !list.length;
  document.getElementById('kArrears').textContent = money(owing.reduce((s, c) => s + c.balance.outstanding, 0)) + (owing.length ? ` (${owing.length})` : '');
  document.getElementById('arrearsRows').innerHTML = owing.map(c => `<tr title="${esc(balanceDetail(c.balance))}">
    <td>${c.car_id ? `<a href="car.html?id=${c.car_id}">${esc(c.car_name || '')}</a>` : ''}</td><td>${esc(c.tenant_name)}</td><td>${CONTRACT_KINDS[c.balance.kind]}</td>
    <td>${balanceHtml(c.balance)}</td><td>${progressHtml(c.balance)}</td>
    <td>${c.balance.last_paid_date ? c.balance.last_paid_date.split('-').reverse().join('/') : '-'}</td>
    <td><a href="contract.html?id=${c.id}"><button class="small">สัญญา</button></a></td></tr>`).join('')
    || '<tr><td colspan="7" class="muted">ไม่มีสัญญาที่ค้างค่าเช่า</td></tr>';
  box.onclick = () => { const card = document.getElementById('arrearsCard'); card.hidden = !card.hidden; };
}
loadArrears();
