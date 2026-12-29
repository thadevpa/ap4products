import { mountShell, api, esc, toast } from '/shell.js';
import { thaiDate, money } from '/thai.js';
import { balanceHtml, termHtml } from './contract-common.js';

const API = '/api/m/rooms';
await mountShell({ title: 'ห้องและอาคาร' });

let buildings = [], rooms = [], customers = [];
const $ = id => document.getElementById(id);
const showAll = $('showAll');

async function load() {
  let contracts;
  [buildings, rooms, contracts] = await Promise.all([api(`${API}/buildings`), api(`${API}/rooms${showAll.checked ? '?all=1' : ''}`), api(`${API}/contracts`).catch(() => [])]);
  const activeOf = Object.fromEntries(contracts.filter(c => c.status === 'active').map(c => [c.room_id, c]));
  const contractCell = r => { const c = activeOf[r.id]; return c
    ? `<a href="contract.html?id=${c.id}">${esc(c.contract_no || 'สัญญา #' + c.id)}</a><div style="font-size:12px">${termHtml(c.balance)}</div>${c.balance?.overdue > 0 ? `<div>${balanceHtml(c.balance)}</div>` : ''}`
    : `<a href="contract.html?room_id=${r.id}"><button class="small">+ ทำสัญญา</button></a>`; };
  const html = buildings.map(b => {
    const list = rooms.filter(r => r.building_id === b.id);
    return `<tr class="bld-head"><td colspan="11">🏢 ${esc(b.name)} <span class="muted" style="font-weight:400">· ${list.length} ห้อง · ว่าง ${list.filter(r => !r.customer_id).length}${b.address ? ' · ' + esc(b.address) : ''}</span></td>
      <td><button class="small" data-bld="${b.id}">แก้ไขอาคาร</button></td></tr>` +
      list.map(r => `<tr style="${r.active ? '' : 'opacity:.5'}">
        <td><b>${esc(r.name)}</b></td><td>${esc(r.floor)}</td>
        <td><span class="badge ${r.rent_type === 'รายวัน' ? 'day' : ''}">${esc(r.rent_type)}</span></td>
        <td class="num">${money(r.rent)}</td><td class="num">${money(r.daily_rate)}</td>
        <td class="num">${money(r.eff_water_rate)}${r.water_rate == null ? '' : ' *'}</td><td class="num">${money(r.eff_elec_rate)}${r.elec_rate == null ? '' : ' *'}</td>
        <td style="font-size:12px">${r.extras.map(x => `${esc(x.label)} ${money(x.amount)}`).join('<br>')}</td>
        <td>${r.customer_id ? `${esc(r.customer_name)}${r.customer_phone ? `<div class="muted" style="font-size:12px">${esc(r.customer_phone)}</div>` : ''}` : '<span class="vacant">ว่าง</span>'}</td>
        <td style="font-size:12px">${r.move_in ? thaiDate(r.move_in) : ''}${r.move_out ? ` – ${thaiDate(r.move_out)}` : ''}</td>
        <td>${contractCell(r)}</td>
        <td><button class="small" data-room="${r.id}">แก้ไข</button></td></tr>`).join('');
  }).join('') || '<tr><td colspan="12" class="muted">ยังไม่มีอาคาร — กด "+ เพิ่มอาคาร" ก่อน แล้วจึงเพิ่มห้อง</td></tr>';
  $('rows').innerHTML = html;
}

// ----- building dialog -----
let editingB = null;
function openBuilding(b) {
  editingB = b;
  $('btitle').textContent = b ? `แก้ไขอาคาร ${b.name}` : 'เพิ่มอาคาร';
  const f = $('bform'); f.reset();
  for (const el of f.elements) if (el.name && b) el.value = b[el.name] ?? '';
  $('bdel').hidden = !b;
  $('bdlg').showModal();
}
$('addBld').onclick = () => openBuilding(null);
$('bdlg').addEventListener('close', async () => {
  if ($('bdlg').returnValue !== 'ok') return;
  const body = Object.fromEntries(new FormData($('bform')));
  try {
    await api(editingB ? `${API}/buildings/${editingB.id}` : `${API}/buildings`, { method: editingB ? 'PUT' : 'POST', body });
    toast('บันทึกอาคารแล้ว'); load();
  } catch (e) { toast(e.message, true); $('bdlg').showModal(); }
});
$('bdel').onclick = async () => {
  if (!confirm(`ลบอาคาร ${editingB.name}?`)) return;
  try { await api(`${API}/buildings/${editingB.id}`, { method: 'DELETE' }); $('bdlg').close(); toast('ลบแล้ว'); load(); } catch (e) { toast(e.message, true); }
};

// ----- room dialog -----
let editingR = null;
const extraRow = (x = {}) => {
  const d = document.createElement('div'); d.className = 'extras-row';
  d.innerHTML = `<input placeholder="รายการ เช่น ค่าส่วนกลาง" value="${esc(x.label || '')}"><input placeholder="บาท/เดือน" inputmode="decimal" value="${x.amount ?? ''}"><button type="button" class="small">✕</button>`;
  d.querySelector('button').onclick = () => d.remove();
  $('extras').append(d);
};
$('addExtra').onclick = () => extraRow();
async function openRoom(r) {
  if (!buildings.length) return toast('เพิ่มอาคารก่อน', true);
  editingR = r;
  if (!customers.length) customers = await api('/api/customers?limit=2000');
  $('custList').innerHTML = customers.map(c => `<option value="${esc(c.name)}">${esc([c.nickname, c.phone].filter(Boolean).join(' '))}</option>`).join('');
  $('rtitle').textContent = r ? `แก้ไขห้อง ${r.name}` : 'เพิ่มห้อง';
  const f = $('rform'); f.reset();
  f.building_id.innerHTML = buildings.map(b => `<option value="${b.id}">${esc(b.name)}</option>`).join('');
  if (r) { for (const el of f.elements) if (el.name && el.name in r) el.value = r[el.name] ?? ''; }
  else f.building_id.value = buildings.at(-1).id;
  f.active.value = r ? String(r.active) : '1';
  $('extras').innerHTML = '';
  (r?.extras || []).forEach(extraRow);
  $('rdel').hidden = $('moveOut').hidden = !r;
  $('rdlg').showModal();
}
$('addRoom').onclick = () => openRoom(null);
$('rform').customer_name.addEventListener('change', e => {
  const c = customers.find(x => x.name === e.target.value);
  if (c) { $('rform').customer_phone.value = c.phone || ''; if (c.rent_type) $('rform').rent_type.value = c.rent_type; }
});
$('rdlg').addEventListener('close', async () => {
  if ($('rdlg').returnValue !== 'ok') return;
  const body = Object.fromEntries(new FormData($('rform')));
  body.extras = [...$('extras').children].map(d => ({ label: d.children[0].value, amount: d.children[1].value }));
  const c = customers.find(x => x.name === body.customer_name.trim());
  body.customer_id = c ? c.id : '';
  try {
    await api(editingR ? `${API}/rooms/${editingR.id}` : `${API}/rooms`, { method: editingR ? 'PUT' : 'POST', body });
    if (body.customer_name && !c) customers = [];
    toast('บันทึกห้องแล้ว'); load();
  } catch (e) { toast(e.message, true); $('rdlg').showModal(); }
});
$('moveOut').onclick = async () => {
  if (!confirm(`ย้ายผู้เช่าออกจากห้อง ${editingR.name}? (ห้องจะว่าง บิลเดิมยังอยู่)`)) return;
  await api(`${API}/rooms/${editingR.id}`, { method: 'PUT', body: { customer_id: '', customer_name: '', move_in: '', move_out: '' } });
  $('rdlg').close(); toast('ห้องว่างแล้ว'); load();
};
$('rdel').onclick = async () => {
  if (!confirm(`ลบห้อง ${editingR.name}?`)) return;
  try {
    const r = await api(`${API}/rooms/${editingR.id}`, { method: 'DELETE' });
    $('rdlg').close(); toast(r.deactivated ? 'ห้องนี้มีบิลแล้ว จึงปิดใช้งานแทนการลบ' : 'ลบแล้ว'); load();
  } catch (e) { toast(e.message, true); }
};

document.addEventListener('click', e => {
  const b = e.target.closest('[data-bld]'); if (b) openBuilding(buildings.find(x => x.id === +b.dataset.bld));
  const r = e.target.closest('[data-room]'); if (r) openRoom(rooms.find(x => x.id === +r.dataset.room));
});
showAll.onchange = load;
load();
