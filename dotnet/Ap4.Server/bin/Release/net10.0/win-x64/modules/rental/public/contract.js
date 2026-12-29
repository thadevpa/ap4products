import { mountShell, api, esc, toast } from '/shell.js';
import { SECTIONS, ATTACHMENTS, LESSOR_KEYS, addYears, daysBetween, bahtText, money, num } from './contract-fields.js';

const API = '/api/m/rental';
await mountShell({ title: 'สัญญาเช่า' });
let id = Number(new URLSearchParams(location.search).get('id')) || null;
const form = document.getElementById('form');
const saveStatus = document.getElementById('saveStatus');

// ---------- build form ----------
document.getElementById('sections').innerHTML = SECTIONS.map(s => `
  <div class="card">
    <h2>${esc(s.title)}<span class="spacer"></span>${s.lessor ? '<button type="button" class="small" id="saveDefaults" title="ใช้ข้อมูลผู้ให้เช่า บัญชีรับเงิน และเงื่อนไขในข้อ 3–15 เป็นค่าเริ่มต้นของสัญญาใหม่">บันทึกเป็นค่าเริ่มต้น</button>' : ''}</h2>
    <div class="fgrid">${s.fields.map(([key, label, span, type = 'text', ex = {}]) => `
      <div class="s${span}"><label for="f_${key}">${esc(label)}</label>
        ${type === 'select'
          ? `<select id="f_${key}" name="${key}"><option value=""></option>${ex.options.map(([v, l]) => `<option value="${v}">${esc(l)}</option>`).join('')}</select>`
          : `<input id="f_${key}" name="${key}" type="${type === 'date' ? 'date' : type === 'number' ? 'number' : 'text'}" ${ex.list ? `list="${ex.list}"` : ''} ${type === 'money' ? 'inputmode="decimal"' : ''}>`}
        ${type === 'money' || ['years', 'start_date', 'end_date'].includes(key) ? `<div class="calc" id="c_${key}"></div>` : ''}
      </div>`).join('')}
    </div>
  </div>`).join('');
document.getElementById('attach').innerHTML = ATTACHMENTS.map((t, i) => `<label><input type="checkbox" name="doc_${i + 1}"> ${i + 1}. ${esc(t)}</label>`).join('');

const el = k => form.elements[k];
const val = k => el(k)?.type === 'checkbox' ? el(k).checked : (el(k)?.value ?? '');
const setVal = (k, v) => { const e = el(k); if (!e) return; if (e.type === 'checkbox') e.checked = !!v; else e.value = v ?? ''; };
const collect = () => {
  const d = {};
  for (const e of form.elements) if (e.name) d[e.name] = e.type === 'checkbox' ? e.checked : e.value.trim();
  return d;
};

// ---------- lookups ----------
const [cars, customers] = await Promise.all([api(`${API}/cars`), api(`${API}/customers`)]);
const carSel = document.getElementById('car_id');
carSel.innerHTML = '<option value="">— ไม่ระบุ —</option>' + cars.map(c => `<option value="${c.id}">${esc(c.name)}${c.code ? ` (${esc(c.code)})` : ''}</option>`).join('');
document.getElementById('customerList').innerHTML = customers.map(c => `<option value="${esc(c.name)}">`).join('');

// ---------- auto calculations ----------
function recalc(changed) {
  if ((changed === 'start_date' || changed === 'years') && val('start_date') && val('years')) setVal('end_date', addYears(val('start_date'), val('years')));
  if (['start_date', 'years', 'end_date'].includes(changed) && val('start_date') && val('end_date')) setVal('days', String(daysBetween(val('start_date'), val('end_date'))));
  for (const k of ['rate', 'down_payment', 'guarantor_limit', 'late_penalty_per_day', 'mileage', 'days']) {
    const c = document.getElementById('c_' + k);
    if (c) c.textContent = val(k) && !isNaN(num(val(k))) ? (['mileage', 'days'].includes(k) ? '' : bahtText(val(k))) : '';
  }
  el('sign_tenant').placeholder = val('tenant_name').replace(/^(นาย|นางสาว|นาง|น\.ส\.)\s*/, '');
  el('sign_lessor').placeholder = val('lessor_rep_name').replace(/^(นาย|นางสาว|นาง|น\.ส\.)\s*/, '');
  el('sign_guarantor').placeholder = val('guarantor_name').replace(/^(นาย|นางสาว|นาง|น\.ส\.)\s*/, '');
}
form.addEventListener('input', e => recalc(e.target.name));
form.addEventListener('change', e => {
  const k = e.target.name;
  // picking a known customer fills in what the customer record has
  for (const p of ['tenant_', 'guarantor_']) {
    if (k === p + 'name') {
      const c = customers.find(x => x.name === val(k));
      if (c) { if (!val(p + 'id_card')) setVal(p + 'id_card', c.id_card); if (!val(p + 'phone')) setVal(p + 'phone', c.phone); }
    }
  }
  for (const k2 of ['rate', 'down_payment', 'guarantor_limit', 'late_penalty_per_day', 'mileage', 'days']) if (k === k2 && val(k)) setVal(k, money(val(k)));
  recalc(k);
});
carSel.onchange = () => {
  const c = cars.find(x => x.id === Number(carSel.value));
  if (!c) return;
  const fillIn = (k, v) => { if (v && !val(k)) setVal(k, v); };
  fillIn('plate', c.plate_province ? `${c.plate} ${c.plate_province}` : c.plate);
  // prefer the car's registration details; fall back to guessing from the display name
  const color = c.color || (c.name.match(/(ขาว|ดำ|เทา|แดง|น้ำเงิน|ฟ้า|เงิน|เขียว|เหลือง|ส้ม|น้ำตาล|ม่วง|ชมพู)\s*$/) || [])[1];
  fillIn('color', color);
  fillIn('brand', c.brand || c.name.split(/\s+/)[0].replace(/^mg.*/i, 'MG').toUpperCase());
  fillIn('model', c.model);
  fillIn('vin', c.vin);
  if (!val('rate') && c.default_rate) setVal('rate', money(c.default_rate));
  recalc('rate');
};

// ---------- load ----------
let current = null;
if (id) {
  current = await api(`${API}/contracts/${id}`);
  for (const [k, v] of Object.entries(current.data)) setVal(k, v);
  carSel.value = current.car_id ?? '';
  document.getElementById('status').value = current.status;
  document.getElementById('delBtn').hidden = false;
  document.getElementById('title').textContent = `สัญญาเลขที่ ${current.data.contract_no || id}`;
} else {
  const defaults = await api(`${API}/contracts/defaults`);
  for (const [k, v] of Object.entries(defaults)) setVal(k, v);
  const today = new Date(Date.now() - new Date().getTimezoneOffset() * 6e4).toISOString().slice(0, 10);
  setVal('contract_date', today);
  setVal('start_date', today);
  if (!val('energy')) setVal('energy', 'bev');
  if (!val('keys')) setVal('keys', '1');
  if (!val('battery_pct')) setVal('battery_pct', '100%');
  document.getElementById('title').textContent = 'สร้างสัญญาใหม่';
}
recalc('');

// ---------- save ----------
async function save() {
  const body = { car_id: carSel.value || null, status: document.getElementById('status').value, data: collect() };
  if (!body.data.tenant_name) { toast('กรอกชื่อผู้เช่าก่อน', true); el('tenant_name').focus(); return null; }
  saveStatus.textContent = 'กำลังบันทึก…';
  try {
    current = await api(id ? `${API}/contracts/${id}` : `${API}/contracts`, { method: id ? 'PUT' : 'POST', body });
    if (!id) { id = current.id; history.replaceState(null, '', `contract.html?id=${id}`); document.getElementById('delBtn').hidden = false; }
    saveStatus.textContent = 'บันทึกแล้ว ✓';
    return current;
  } catch (e) { saveStatus.textContent = ''; toast(e.message, true); return null; }
}
form.onsubmit = async e => { e.preventDefault(); await save(); };
document.getElementById('pdfBtn').onclick = async () => {
  const w = window.open('about:blank', '_blank'); // open now so the popup isn't blocked
  const c = await save();
  if (c && w) w.location = `contract-print.html?id=${c.id}&print=1`; else w?.close();
};
document.getElementById('delBtn').onclick = async () => {
  if (!id || !confirm('ลบสัญญานี้?')) return;
  await api(`${API}/contracts/${id}`, { method: 'DELETE' });
  location.href = 'contracts.html';
};
document.getElementById('saveDefaults').onclick = async () => {
  const d = collect();
  await api(`${API}/contracts/defaults`, { method: 'PUT', body: Object.fromEntries(LESSOR_KEYS.map(k => [k, d[k]])) });
  toast('บันทึกค่าเริ่มต้นแล้ว สัญญาใหม่จะกรอกข้อมูลนี้ให้อัตโนมัติ');
};
