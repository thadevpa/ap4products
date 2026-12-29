import { balanceHtml, progressHtml, balanceDetail, CONTRACT_KINDS } from './common.js';
import { mountShell, api, esc, toast } from '/shell.js';
import { thaiDate, money, num, MONTH_ABBR } from './contract-fields.js';

const API = '/api/m/rental';
await mountShell({ title: 'ข้อมูลรถ' });
const $ = s => document.getElementById(s);
let id = Number(new URLSearchParams(location.search).get('id')) || null;
const form = $('carForm');
let car = null;
let hist = { taxes: [], insurances: [], maintenance: [] };

const pad = n => String(n).padStart(2, '0');
const iso = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
const today = () => iso(new Date());
const plusYear = s => { if (!/^\d{4}-\d{2}-\d{2}$/.test(s || '')) return ''; const [y, m, d] = s.split('-').map(Number); return iso(new Date(y + 1, m - 1, d)); };
const daysLeft = s => (s ? Math.round((new Date(s + 'T00:00:00') - new Date(today() + 'T00:00:00')) / 864e5) : null);

// badge for the latest expiry: red when expired, yellow within 30 days
function expiryBadge(label, date) {
  if (!date) return '';
  const d = daysLeft(date);
  const cls = d < 0 ? 'bad' : d <= 30 ? 'warn' : 'on';
  const txt = d < 0 ? `หมดอายุแล้ว ${-d} วัน` : `เหลือ ${d} วัน`;
  return `<span class="badge ${cls}" title="${esc(label)} สิ้นสุด ${thaiDate(date)}">${esc(label)}: ${thaiDate(date)} · ${txt}</span>`;
}

// ---------- car form ----------
function fillCar() {
  $('title').textContent = car ? `ข้อมูลรถ · ${car.name}` : 'เพิ่มรถใหม่';
  document.title = `${car ? car.name : 'เพิ่มรถใหม่'} · ข้อมูลรถ`;
  for (const e of form.elements) {
    if (!e.name) continue;
    if (e.type === 'checkbox') e.checked = car ? !!car[e.name] : true;
    else e.value = e.name === 'default_rate' ? money(car?.default_rate ?? '') : (car?.[e.name] ?? (e.name === 'cost_type' ? 'ค่างวด' : ''));
  }
  $('gpsLink').hidden = !car;
  if (car) $('gpsLink').href = `gps-history.html?car=${car.id}`;
  for (const c of ['mntCard', 'taxCard', 'insCard']) $(c).hidden = !car;
}
form.addEventListener('submit', async e => {
  e.preventDefault();
  const body = {};
  for (const el of form.elements) if (el.name) body[el.name] = el.type === 'checkbox' ? el.checked : el.value.trim();
  try {
    car = await api(id ? `${API}/cars/${id}` : `${API}/cars`, { method: id ? 'PUT' : 'POST', body });
    if (!id) { id = car.id; history.replaceState(null, '', `?id=${id}`); }
    fillCar();
    $('saveStatus').textContent = 'บันทึกแล้ว ✓';
    toast('บันทึกแล้ว');
  } catch (err) { toast(err.message, true); }
});

// ---------- history tables ----------
// field: [key, label, type, span, options, datalist]; type 'expense' = "post as expense" checkbox
const KINDS = {
  taxes: {
    title: 'การต่อภาษี', dateKey: 'paid_date', amountKey: 'amount',
    fields: [
      ['paid_date', 'วันที่ต่อภาษี', 'date'], ['expiry_date', 'วันสิ้นอายุภาษี', 'date'],
      ['amount', 'ค่าภาษี (บาท)', 'money'], ['note', 'หมายเหตุ', 'text', 'full'],
      ['to_expense', '', 'expense', 'full'],
    ],
  },
  insurances: {
    title: 'ประกันภัย / พ.ร.บ.', dateKey: 'start_date', amountKey: 'premium',
    fields: [
      ['kind', 'ประเภท', 'select', '', ['ประกันภัย', 'พ.ร.บ.']], ['company', 'บริษัทประกัน', 'text', '', null, 'insCompanies'],
      ['policy_no', 'เลขกรมธรรม์', 'text'], ['coverage', 'ชั้นประกัน', 'select', '', ['', 'ชั้น 1', 'ชั้น 2+', 'ชั้น 2', 'ชั้น 3+', 'ชั้น 3']],
      ['start_date', 'วันเริ่มคุ้มครอง', 'date'], ['end_date', 'วันสิ้นสุด', 'date'],
      ['premium', 'เบี้ยประกัน (บาท)', 'money'], ['sum_insured', 'ทุนประกัน (บาท)', 'money'],
      ['note', 'หมายเหตุ', 'text', 'full'],
      ['to_expense', '', 'expense', 'full'],
    ],
  },
  maintenance: {
    title: 'การบำรุงรักษา', dateKey: 'service_date', amountKey: 'amount',
    fields: [
      ['service_date', 'วันที่เข้ารับบริการ', 'date'], ['kind', 'ประเภท', 'text', '', null, 'mntKinds'],
      ['mileage', 'เลขไมล์ (กม.)', 'int'], ['garage', 'อู่ / ศูนย์บริการ', 'text', '', null, 'garages'],
      ['description', 'รายการที่ทำ', 'text', 'full'],
      ['amount', 'ค่าใช้จ่าย (บาท)', 'money'], ['next_date', 'นัดครั้งถัดไป (วันที่)', 'date'],
      ['next_mileage', 'นัดครั้งถัดไป (เลขไมล์)', 'int'], ['note', 'หมายเหตุ', 'text'],
      ['to_expense', '', 'expense', 'full'],
    ],
  },
};
const ymLabel = (y, m) => `${MONTH_ABBR[m - 1]} ${String(y + 543).slice(-2)}`;
const km = v => (v == null || v === '' ? '' : Number(v).toLocaleString('en-US'));

// "รายจ่าย" column: link to the month sheet holding the expense row
const expCell = x => (x.expense_id
  ? `<td><a class="exp" href="month.html?y=${x.expense_year}&m=${x.expense_month}" title="เปิดหน้าบันทึกรายจ่ายเดือนนี้">📒 ${ymLabel(x.expense_year, x.expense_month)}</a></td>`
  : '<td class="muted">—</td>');
const actCell = (kind, x) => `<td class="act"><button class="small" data-edit="${kind}:${x.id}">แก้ไข</button> <button class="small danger" data-del="${kind}:${x.id}">ลบ</button></td>`;

function renderHistory() {
  const m = hist.maintenance;
  $('mntRows').innerHTML = m.map(x => `<tr>
      <td>${thaiDate(x.service_date)}</td><td>${esc(x.kind)}</td><td class="num">${km(x.mileage)}</td><td>${esc(x.garage)}</td>
      <td class="wrap2">${esc(x.description)}${x.note ? `<div class="muted">${esc(x.note)}</div>` : ''}</td>
      <td class="num">${money(x.amount ?? '')}</td>
      <td>${[thaiDate(x.next_date), x.next_mileage ? `${km(x.next_mileage)} กม.` : ''].filter(Boolean).join(' / ')}</td>
      ${expCell(x)}${actCell('maintenance', x)}</tr>`).join('')
    || '<tr><td colspan="9" class="muted">ยังไม่มีประวัติ</td></tr>';
  const total = m.reduce((a, x) => a + (Number(x.amount) || 0), 0);
  const thisYear = new Date().getFullYear();
  const yearTotal = m.filter(x => x.service_date?.startsWith(String(thisYear))).reduce((a, x) => a + (Number(x.amount) || 0), 0);
  $('mntSum').textContent = m.length ? `รวม ${money(total)} บาท · ปี ${thisYear + 543}: ${money(yearTotal)} บาท` : '';
  const nextDate = m.map(x => x.next_date).filter(Boolean).sort().at(-1);
  $('mntBadge').innerHTML = expiryBadge('นัดครั้งถัดไป', nextDate);

  const t = hist.taxes;
  $('taxRows').innerHTML = t.map(x => `<tr>
      <td>${thaiDate(x.paid_date)}</td><td>${thaiDate(x.expiry_date)}</td><td class="num">${money(x.amount ?? '')}</td><td>${esc(x.note)}</td>
      ${expCell(x)}${actCell('taxes', x)}</tr>`).join('')
    || '<tr><td colspan="6" class="muted">ยังไม่มีประวัติ</td></tr>';
  const ins = hist.insurances;
  $('insRows').innerHTML = ins.map(x => `<tr>
      <td>${esc(x.kind)}</td><td>${esc(x.company)}</td><td>${esc(x.policy_no)}</td><td>${esc(x.coverage)}</td>
      <td>${thaiDate(x.start_date)}</td><td>${thaiDate(x.end_date)}</td><td class="num">${money(x.premium ?? '')}</td><td class="num">${money(x.sum_insured ?? '')}</td><td>${esc(x.note)}</td>
      ${expCell(x)}${actCell('insurances', x)}</tr>`).join('')
    || '<tr><td colspan="11" class="muted">ยังไม่มีประวัติ</td></tr>';
  const latest = (rows, key) => rows.map(r => r[key]).filter(Boolean).sort().at(-1);
  $('taxBadge').innerHTML = expiryBadge('ภาษี', latest(t, 'expiry_date'));
  $('insBadge').innerHTML = expiryBadge('ประกัน', latest(ins.filter(x => x.kind === 'ประกันภัย'), 'end_date'));
  $('actBadge').innerHTML = expiryBadge('พ.ร.บ.', latest(ins.filter(x => x.kind === 'พ.ร.บ.'), 'end_date'));
  const opts = list => [...new Set(list.filter(Boolean))].map(c => `<option value="${esc(c)}">`).join('');
  $('insCompanies').innerHTML = opts(ins.map(x => x.company));
  $('garages').innerHTML = opts(m.map(x => x.garage));
  $('mntKinds').innerHTML = opts([...(hist.maint_kinds || []), ...m.map(x => x.kind)]);
}
async function loadHistory() { hist = await api(`${API}/cars/${id}/history`); renderHistory(); }

// ---------- add/edit dialog ----------
const dlg = $('dlg');
const dform = $('dform');
let editing = null; // { kind, row, isNew }

// text under the "post as expense" checkbox: which month sheet it goes to
function expenseHint() {
  if (!editing) return;
  const k = KINDS[editing.kind];
  const box = dform.elements.to_expense;
  const d = dform.elements[k.dateKey].value;
  const amt = dform.elements[k.amountKey].value.trim();
  const hint = $('expHint');
  if (!box.checked) hint.textContent = 'ไม่บันทึกลงรายจ่าย';
  else if (!/^\d{4}-\d{2}-\d{2}$/.test(d) || !amt) hint.textContent = 'ใส่วันที่และจำนวนเงินก่อน';
  else { const [y, m] = d.split('-').map(Number); hint.textContent = `จะลงในหน้าบันทึกรายจ่ายเดือน ${MONTH_ABBR[m - 1]} ${y + 543} ของรถคันนี้ (แก้ยอดในหน้านั้นได้ ระบบจะอัปเดตกลับมาที่นี่)`; }
}

function openDialog(kind, row, isNew) {
  const k = KINDS[kind];
  editing = { kind, row, isNew };
  $('dTitle').textContent = `${isNew ? 'เพิ่ม' : 'แก้ไข'}${k.title}`;
  $('dFields').innerHTML = k.fields.map(([key, label, type, span, options, list]) => {
    if (type === 'expense') {
      return `<div class="${span} chk"><input type="checkbox" name="${key}" id="f_${key}"><label for="f_${key}">บันทึกเป็นรายจ่ายของรถคันนี้<small id="expHint"></small></label></div>`;
    }
    const input = type === 'select'
      ? `<select name="${key}">${options.map(o => `<option value="${esc(o)}">${esc(o)}</option>`).join('')}</select>`
      : `<input name="${key}" type="${type === 'date' ? 'date' : 'text'}" ${type === 'money' ? 'inputmode="decimal"' : type === 'int' ? 'inputmode="numeric"' : ''} ${list ? `list="${list}"` : ''}>`;
    return `<div class="${span || ''}"><label>${esc(label)}</label>${input}</div>`;
  }).join('');
  for (const [key, , type] of k.fields) {
    const el = dform.elements[key];
    if (type === 'expense') el.checked = isNew || !!row.expense_id || !row[k.dateKey] || !row[k.amountKey]; // not posted yet only because it had no date/amount: post it once filled in
    else el.value = type === 'money' ? money(row[key] ?? '') : type === 'int' ? km(row[key]) : (row[key] ?? '');
  }
  expenseHint();
  dlg.showModal();
}
// changing the start date suggests an end date one year later
dform.addEventListener('change', e => {
  const n = e.target.name;
  const pairs = { start_date: 'end_date' };
  if (pairs[n] && e.target.value && !dform.elements[pairs[n]].value) dform.elements[pairs[n]].value = plusYear(e.target.value);
  expenseHint();
});
dform.addEventListener('input', expenseHint);
dlg.addEventListener('close', async () => {
  if (dlg.returnValue !== 'ok' || !editing) return;
  const { kind, row, isNew } = editing;
  const body = {};
  for (const [key, , type] of KINDS[kind].fields) {
    const el = dform.elements[key];
    if (type === 'expense') { body[key] = el.checked; continue; }
    const v = el.value.trim();
    body[key] = type === 'money' || type === 'int' ? (v === '' ? '' : num(v)) : v;
  }
  // can't post an expense without a date and amount: save the record anyway, just not as an expense
  const k = KINDS[kind];
  const incomplete = body.to_expense && (!body[k.dateKey] || !body[k.amountKey]);
  if (incomplete) body.to_expense = false;
  try {
    const saved = isNew ? await api(`${API}/cars/${id}/${kind}`, { method: 'POST', body })
      : await api(`${API}/car-history/${kind}/${row.id}`, { method: 'PUT', body });
    toast(saved.expense_id ? `บันทึกแล้ว · ลงรายจ่าย ${ymLabel(saved.expense_year, saved.expense_month)}` : incomplete ? 'บันทึกแล้ว แต่ยังไม่ลงรายจ่าย เพราะยังไม่มีวันที่หรือยอดเงิน' : 'บันทึกแล้ว', incomplete);
    await loadHistory();
  } catch (err) { toast(err.message, true); }
});

// new entries are pre-filled from the latest one of the same kind
$('addTax').onclick = () => {
  const last = hist.taxes[0];
  const expiry = last?.expiry_date ? plusYear(last.expiry_date) : '';
  openDialog('taxes', { paid_date: today(), expiry_date: expiry, amount: last?.amount ?? '' }, true);
};
const addInsurance = kind => {
  const last = hist.insurances.find(x => x.kind === kind);
  const start = last?.end_date || today();
  openDialog('insurances', { kind, company: last?.company || '', coverage: kind === 'ประกันภัย' ? last?.coverage || '' : '',
    start_date: start, end_date: plusYear(start), premium: last?.premium ?? '', sum_insured: last?.sum_insured ?? '' }, true);
};
$('addIns').onclick = () => addInsurance('ประกันภัย');
$('addAct').onclick = () => addInsurance('พ.ร.บ.');
$('addMnt').onclick = () => {
  const last = hist.maintenance[0];
  openDialog('maintenance', { service_date: today(), kind: 'เช็คระยะ', garage: last?.garage || '' }, true);
};

document.querySelector('.wrap').addEventListener('click', async e => {
  const ed = e.target.closest('[data-edit]');
  const del = e.target.closest('[data-del]');
  if (ed) {
    const [kind, rid] = ed.dataset.edit.split(':');
    openDialog(kind, hist[kind].find(x => x.id === Number(rid)), false);
  } else if (del) {
    const [kind, rid] = del.dataset.del.split(':');
    const rec = hist[kind].find(x => x.id === Number(rid));
    if (!confirm(rec?.expense_id ? `ลบรายการนี้? รายจ่ายที่ลงไว้เดือน ${ymLabel(rec.expense_year, rec.expense_month)} จะถูกลบด้วย` : 'ลบรายการนี้?')) return;
    try { await api(`${API}/car-history/${kind}/${rid}`, { method: 'DELETE' }); await loadHistory(); }
    catch (err) { toast(err.message, true); }
  }
});

// ---------- contracts of this car ----------
const CT_STATUS = { draft: 'ร่าง', active: 'มีผล', closed: 'สิ้นสุด', cancelled: 'ยกเลิก' };
const thd = s => s ? s.split('-').reverse().join('/') : '';
async function loadContracts() {
  $('ctCard').hidden = false;
  $('newRent').href = `contract.html?car_id=${id}&kind=rent`;
  $('newOwn').href = `contract.html?car_id=${id}&kind=own`;
  let list = [];
  try { list = await api(`${API}/contracts/balances?car_id=${id}`); } catch { /* older server */ }
  $('ctRows').innerHTML = list.map(c => `<tr>
    <td>${esc(c.contract_no || '#' + c.id)}</td><td>${CONTRACT_KINDS[c.balance.kind]}${c.balance.periods > 1 ? ` <span class="bal-note">(ต่อ ${c.balance.periods - 1} ครั้ง)</span>` : ''}</td>
    <td>${esc(c.tenant_name)}</td><td>${thd(c.balance.start_date)}</td><td>${thd(c.balance.last_date || c.end_date)}</td>
    <td><span class="badge ${c.status === 'active' ? 'on' : ''}">${CT_STATUS[c.status] || c.status}</span></td>
    <td class="wrap2" title="${esc(balanceDetail(c.balance))}">${c.status === 'draft' ? '' : balanceHtml(c.balance)}</td>
    <td class="wrap2">${c.status === 'draft' ? '' : progressHtml(c.balance)}</td>
    <td class="act"><a href="contract.html?id=${c.id}"><button class="small" type="button">เปิด</button></a></td></tr>`).join('')
    || '<tr><td colspan="9" class="muted">ยังไม่มีสัญญาของรถคันนี้</td></tr>';
}

if (id) { car = await api(`${API}/cars/${id}`); fillCar(); await Promise.all([loadHistory(), loadContracts()]); }
else fillCar();
