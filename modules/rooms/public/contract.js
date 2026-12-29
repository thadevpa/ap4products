import { mountShell, api, esc, toast } from '/shell.js';
import { thaiDate, money, num } from '/thai.js';
import { periodEnd, addDays, unitOf, balanceHtml, termHtml } from './contract-common.js';

const API = '/api/m/rooms';
await mountShell({ title: 'สัญญาเช่าห้อง' });
const qs = new URLSearchParams(location.search);
let id = Number(qs.get('id')) || null;
const $ = x => document.getElementById(x);
const form = $('form');
const el = k => form.elements[k];
const val = k => (el(k)?.value ?? '').trim();
const setVal = (k, v) => { if (el(k)) el(k).value = v ?? ''; };
const MONEY = ['rent', 'deposit', 'advance', 'late_fee'];
const collect = () => Object.fromEntries([...form.elements].filter(e => e.name).map(e => [e.name, e.value.trim()]));

// ---------- lookups ----------
const [rooms, customers] = await Promise.all([api(`${API}/rooms?all=1`), api('/api/customers?limit=2000')]);
const roomSel = $('room_id');
const byBuilding = {};
for (const r of rooms) (byBuilding[r.building_name || ''] ||= []).push(r);
roomSel.innerHTML = '<option value="">— เลือกห้อง —</option>' + Object.entries(byBuilding).map(([b, list]) =>
  `<optgroup label="${esc(b)}">${list.map(r => `<option value="${r.id}">${esc(r.name)}${r.customer_name ? ` · ${esc(r.customer_name)}` : ' · ว่าง'}</option>`).join('')}</optgroup>`).join('');
$('custList').innerHTML = customers.map(c => `<option value="${esc(c.name)}">`).join('');

// picking a room fills in its rent, deposit and current tenant
roomSel.onchange = () => {
  const r = rooms.find(x => x.id === Number(roomSel.value));
  if (!r) return;
  const fill = (k, v) => { if (v != null && v !== '' && !val(k)) setVal(k, v); };
  if (!id) setVal('rent_type', r.rent_type);
  fill('rent', r.rent_type === 'รายวัน' ? r.daily_rate : r.rent);
  fill('deposit', r.deposit);
  if (r.customer_name) { fill('tenant_name', r.customer_name); fill('tenant_phone', r.customer_phone); }
  if (r.move_in && !id) fill('start_date', r.move_in);
  recalc();
};
form.addEventListener('change', e => {
  if (e.target.name === 'tenant_name') {
    const c = customers.find(x => x.name === val('tenant_name'));
    if (c) { if (!val('tenant_phone')) setVal('tenant_phone', c.phone); if (!val('tenant_id_card')) setVal('tenant_id_card', c.id_card); if (!val('tenant_address')) setVal('tenant_address', c.address); }
  }
  if (MONEY.includes(e.target.name) && val(e.target.name) && !isNaN(num(val(e.target.name)))) setVal(e.target.name, money(val(e.target.name)));
  recalc();
});

// ---------- term, end date and renewals ----------
let renewals = [];
function periods() {
  const rt = val('rent_type');
  const out = [];
  let end = periodEnd(val('start_date'), num(val('term')), rt), rent = num(val('rent'));
  for (const r of renewals) {
    const start = r.start_date || (end ? addDays(end, 1) : '');
    end = periodEnd(start, num(r.term), rt);
    if (num(r.rent) > 0) rent = num(r.rent);
    out.push({ start, end, rent });
  }
  return out;
}
function recalc() {
  const unit = unitOf(val('rent_type'));
  $('l_term').textContent = `ระยะเวลา (${unit}) *`;
  $('h_term').textContent = `จำนวน${unit}`;
  $('l_rent').textContent = `ค่าเช่า${val('rent_type') === 'รายวัน' ? 'วัน' : 'เดือน'}ละ (บาท)`;
  const end = periodEnd(val('start_date'), num(val('term')), val('rent_type'));
  $('c_end').textContent = end ? `ถึง ${thaiDate(end)}` : '';
  renderRenewals();
}
function renderRenewals() {
  const p = periods();
  $('renewRows').innerHTML = renewals.map((r, i) => `<tr data-i="${i}"><td>${i + 1}</td>
    <td><input type="date" data-k="start_date" value="${esc(r.start_date || '')}" title="ว่าง = ${thaiDate(p[i].start)}"></td>
    <td><input data-k="term" inputmode="numeric" value="${esc(r.term ?? '')}" style="width:70px"></td>
    <td>${thaiDate(p[i].end)}</td>
    <td><input data-k="rent" inputmode="decimal" value="${esc(r.rent ?? '')}" placeholder="${money(p[i].rent)}" style="width:90px"></td>
    <td><input data-k="note" value="${esc(r.note || '')}"></td>
    <td><button type="button" class="small danger" data-del="${i}">ลบ</button></td></tr>`).join('')
    || '<tr><td colspan="7" class="muted">ยังไม่มีการต่อสัญญา</td></tr>';
  const last = p[p.length - 1];
  $('renewSum').textContent = last?.end ? `ต่อแล้ว ${renewals.length} ครั้ง · สิ้นสุด ${thaiDate(last.end)}` : '';
}
$('renewRows').addEventListener('change', e => {
  const tr = e.target.closest('tr'), k = e.target.dataset.k;
  if (!tr || !k) return;
  e.stopPropagation();
  renewals[tr.dataset.i][k] = e.target.value.trim();
  renderRenewals();
});
$('renewRows').addEventListener('click', e => {
  const i = e.target.dataset.del;
  if (i != null && confirm('ลบการต่อสัญญาครั้งนี้?')) { renewals.splice(Number(i), 1); renderRenewals(); }
});
$('addRenewal').onclick = () => {
  if (!val('start_date') || !(num(val('term')) > 0)) { toast('กรอกวันเริ่มเช่าและระยะเวลาของสัญญาก่อน', true); return; }
  renewals.push({ start_date: '', term: renewals[renewals.length - 1]?.term || val('term'), rent: '', note: '' });
  renderRenewals();
};

function showBalance(b) {
  $('balCard').hidden = !b;
  if (!b) return;
  $('balTerm').innerHTML = termHtml(b) || '';
  $('balMoney').innerHTML = balanceHtml(b);
  $('balBills').innerHTML = (b.unpaid_bills || []).map(x => `<a href="bill.html?id=${x.id}">${esc(x.doc_no)}</a> ${x.month}/${x.year + 543} ${money(x.total)} บาท${x.overdue_days ? ` (เลยกำหนด ${x.overdue_days} วัน)` : ''}`).join(' · ')
    + (b.unbilled_months?.length ? `<div>เดือนที่ยังไม่ออกใบแจ้งหนี้: ${b.unbilled_months.map(m => { const [y, mm] = m.split('-'); return `<a href="bills.html?y=${+y}&m=${+mm}">${+mm}/${+y + 543}</a>`; }).join(', ')}</div>` : '');
}

// ---------- load ----------
if (id) {
  const c = await api(`${API}/contracts/${id}`);
  for (const [k, v] of Object.entries(c.data)) if (k !== 'renewals') setVal(k, v);
  renewals = (c.data.renewals || []).map(r => ({ ...r }));
  roomSel.value = c.room_id ?? '';
  $('status').value = c.status;
  $('delBtn').hidden = false;
  $('title').textContent = `สัญญาเช่าห้อง ${c.data.contract_no || '#' + id}`;
  showBalance(c.balance);
} else {
  const defaults = await api(`${API}/contracts/defaults`);
  for (const [k, v] of Object.entries(defaults)) setVal(k, v);
  if (!val('lessor_name')) {
    const st = await api(`${API}/settings`);
    setVal('lessor_name', st.company_name); setVal('lessor_address', st.company_address); setVal('lessor_phone', st.company_phone); setVal('lessor_id_card', st.company_tax_id);
  }
  const today = new Date(Date.now() - new Date().getTimezoneOffset() * 6e4).toISOString().slice(0, 10);
  setVal('contract_date', today);
  setVal('start_date', today);
  if (!val('term')) setVal('term', '12');
  if (qs.get('room_id')) { roomSel.value = qs.get('room_id'); roomSel.onchange(); }
  $('title').textContent = 'ทำสัญญาเช่าห้องใหม่';
}
recalc();

// ---------- save ----------
const saveStatus = $('saveStatus');
async function save() {
  const data = collect();
  data.renewals = renewals.filter(r => num(r.term) > 0);
  if (!roomSel.value) { toast('เลือกห้องก่อน', true); roomSel.focus(); return null; }
  if (!data.tenant_name) { toast('กรอกชื่อผู้เช่าก่อน', true); el('tenant_name').focus(); return null; }
  saveStatus.textContent = 'กำลังบันทึก…';
  try {
    const c = await api(id ? `${API}/contracts/${id}` : `${API}/contracts`, { method: id ? 'PUT' : 'POST', body: { room_id: Number(roomSel.value), status: $('status').value, data } });
    if (!id) { id = c.id; history.replaceState(null, '', `contract.html?id=${id}`); $('delBtn').hidden = false; }
    $('title').textContent = `สัญญาเช่าห้อง ${c.data.contract_no || '#' + id}`;
    saveStatus.textContent = 'บันทึกแล้ว ✓';
    api(`${API}/contracts/${id}`).then(x => showBalance(x.balance)).catch(() => {});
    return c;
  } catch (e) { saveStatus.textContent = ''; toast(e.message, true); return null; }
}
form.onsubmit = async e => { e.preventDefault(); await save(); };
$('printBtn').onclick = async () => {
  const w = window.open('about:blank', '_blank');
  const c = await save();
  if (c && w) w.location = `contract-print.html?id=${c.id}&print=1`; else w?.close();
};
$('delBtn').onclick = async () => {
  if (!id || !confirm('ลบสัญญานี้? (ข้อมูลห้องและใบแจ้งหนี้ไม่ถูกลบ)')) return;
  await api(`${API}/contracts/${id}`, { method: 'DELETE' });
  location.href = 'contracts.html';
};
$('saveDefaults').onclick = async () => {
  const d = collect();
  await api(`${API}/contracts/defaults`, { method: 'PUT', body: Object.fromEntries([...form.querySelectorAll('[data-lessor]')].map(e => [e.name, d[e.name]])) });
  toast('บันทึกค่าเริ่มต้นแล้ว สัญญาใหม่จะกรอกข้อมูลนี้ให้อัตโนมัติ');
};
