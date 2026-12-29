import { mountShell, api, esc, toast } from '/shell.js';
import { money } from './common.js';
import { createMap, mapsLink, minutes, km } from './gps-map.js';

const API = '/api/m/rental', $ = id => document.getElementById(id);
const { user } = await mountShell({ title: 'แผนที่รถ (GPS)' });
const admin = user.role === 'admin';
$('setBtn').hidden = !admin;

let data = { devices: [] }, contracts = new Map(), selected = null, map = null, L = null, fitted = false;
const markers = new Map();

const LOST = 60; // minutes without a position while the engine runs or the car moves; parked trackers report rarely
const stateOf = d => (d.at == null || d.age_min > (d.ign === 0 ? 24 * 60 : LOST) ? 'lost' : d.speed >= 3 ? 'move' : d.ign === 1 ? 'idle' : 'stop');
const STATE = { move: 'กำลังวิ่ง', idle: 'จอด ติดเครื่อง', stop: 'จอด', lost: 'ขาดสัญญาณ' };
const renters = d => (d.car_id && contracts.get(d.car_id)) || [];
const owes = d => renters(d).reduce((s, c) => s + Math.max(0, c.balance?.outstanding || 0), 0);
const when = at => { const [d, t] = at.split(' '); return `${d.split('-').reverse().slice(0, 2).join('/')} ${t.slice(0, 5)}`; };
const stateText = d => {
  const s = stateOf(d);
  return s === 'move' ? `${Math.round(d.speed)} กม./ชม.` : s === 'lost' ? `ขาดสัญญาณ${d.age_min != null ? ' ' + minutes(d.age_min) : ''}` : `${STATE[s]}${d.stop_min ? ' ' + minutes(d.stop_min) : ''}`;
};

function popup(d) {
  const r = renters(d), owe = owes(d);
  return `<b>${esc(d.car_name || d.name)}</b><br>${esc(stateText(d))} · ข้อมูลเวลา ${d.at ? when(d.at) : '-'}<br>
    วันนี้วิ่ง ${km(d.today_km)} กม. · ระยะสะสม GPS ${km(d.odo)} กม.${d.volt ? `<br>แรงดันไฟ ${d.volt} V` : ''}
    ${r.length ? `<br>ผู้เช่า: ${r.map(c => `<a href="contract.html?id=${c.id}">${esc(c.tenant_name)}</a>`).join(', ')}` : ''}${owe ? `<br><span class="gps-late">ค้างค่าเช่า ${money(owe)} บาท</span>` : ''}
    <br><a href="gps-history.html?id=${d.id}">ประวัติการวิ่ง</a> · <a href="${mapsLink(d.lat, d.lng)}" target="_blank" rel="noopener">เปิดใน Google Maps</a>`;
}

function shown() {
  const q = $('q').value.trim().toLowerCase(), f = $('show').value;
  return data.devices.filter(d => {
    const s = stateOf(d);
    if (f === 'owe' ? !owes(d) : f === 'stop' ? s !== 'stop' && s !== 'idle' : f && s !== f) return false;
    return !q || [d.name, d.car_name, ...renters(d).map(c => c.tenant_name)].join(' ').toLowerCase().includes(q);
  });
}

function render() {
  const list = shown();
  $('list').innerHTML = list.map(d => {
    const r = renters(d), owe = owes(d);
    return `<div class="gps-car ${d.id === selected ? 'sel' : ''}" data-id="${d.id}">
      <div class="top"><span class="gps-dot ${stateOf(d)}"></span><span class="nm">${esc(d.car_name || d.name)}</span><span>${esc(stateText(d))}</span></div>
      <div class="sub">${r.length ? esc(r.map(c => c.tenant_name).join(', ')) + ' · ' : ''}วันนี้ ${km(d.today_km)} กม.${owe ? ` · <span class="gps-late">ค้าง ${money(owe)}</span>` : ''}</div>
      <div class="sub">${d.car_id ? '' : '<span class="gps-late">ยังไม่จับคู่กับรถในระบบ</span> · '}<a href="gps-history.html?id=${d.id}">ประวัติ</a> · <a href="#" data-pair="${d.id}">จับคู่รถ</a></div></div>`;
  }).join('') || `<div class="gps-car">${data.devices.length ? 'ไม่พบรถตามที่ค้นหา' : 'ยังไม่มีข้อมูล GPS'}</div>`;

  if (!map) return;
  const ids = new Set(list.filter(d => d.lat != null).map(d => d.id));
  for (const [id, m] of markers) if (!ids.has(id)) { m.remove(); markers.delete(id); }
  for (const d of list) {
    if (!ids.has(d.id)) continue;
    const s = stateOf(d);
    const icon = L.divIcon({ className: '', iconSize: [22, 22], html: `<div class="gps-pin ${s}"${s === 'move' ? ` style="transform:rotate(${Number(d.course) || 0}deg)"` : ''}>${s === 'move' ? '▲' : s === 'lost' ? '?' : '■'}</div>` });
    let m = markers.get(d.id);
    if (!m) { m = L.marker([d.lat, d.lng], { icon }).addTo(map).bindPopup('').bindTooltip(''); m.on('click', () => { selected = d.id; render(); }); markers.set(d.id, m); }
    m.setLatLng([d.lat, d.lng]).setIcon(icon).setPopupContent(popup(d)).setTooltipContent(esc(d.car_name || d.name));
  }
  if (!fitted && ids.size) { fitted = true; map.fitBounds(list.filter(d => ids.has(d.id)).map(d => [d.lat, d.lng]), { padding: [30, 30], maxZoom: 14 }); }
}

async function load() {
  data = await api(`${API}/gps`);
  const n = { move: 0, idle: 0, stop: 0, lost: 0 };
  data.devices.forEach(d => n[stateOf(d)]++);
  $('state').textContent = data.devices.length ? `${data.devices.length} คัน · วิ่ง ${n.move} · จอด ${n.idle + n.stop} · ขาดสัญญาณ ${n.lost}${data.ok_at ? ` · อัปเดต ${data.ok_at.slice(11, 16)}` : ''}` : '';
  const note = $('note');
  note.classList.toggle('err', !!data.error);
  note.textContent = !data.configured ? (admin ? 'ยังไม่ได้เชื่อมต่อ GPS กรอกชื่อผู้ใช้และรหัสผ่านเว็บ GPS ของกิจการคุณเพื่อเริ่มใช้งาน' : 'ยังไม่ได้เชื่อมต่อ GPS ให้ผู้ดูแลระบบตั้งค่าก่อน')
    : data.error ? data.error : !data.enabled ? 'ปิดการดึงข้อมูลอัตโนมัติอยู่ ข้อมูลด้านล่างเป็นข้อมูลล่าสุดที่เคยดึง'
    : data.history_days_left ? `กำลังดึงประวัติการวิ่งย้อนหลัง เหลือประมาณ ${data.history_days_left.toLocaleString()} วัน (นับรวมทุกคัน)` : '';
  if (admin && (!data.configured || data.error)) {
    const b = Object.assign(document.createElement('button'), { className: 'primary', textContent: 'ตั้งค่า GPS', onclick: () => $('setBtn').click() });
    b.style.marginLeft = '10px'; note.append(b);
  }
  note.hidden = !note.textContent;
  render();
}

$('q').oninput = render; $('show').onchange = render;
$('list').onclick = e => {
  const pair = e.target.closest('[data-pair]');
  if (pair) { e.preventDefault(); openPair(Number(pair.dataset.pair)).catch(err => toast(err.message, true)); return; }
  if (e.target.closest('a')) return;
  const row = e.target.closest('[data-id]');
  if (!row) return;
  selected = Number(row.dataset.id);
  render();
  const m = markers.get(selected);
  if (m) { map.setView(m.getLatLng(), Math.max(map.getZoom(), 15)); m.openPopup(); }
};

// ---------- pair a tracker with a car ----------
let pairId = null;
async function openPair(id) {
  const d = data.devices.find(x => x.id === id), cars = await api(`${API}/cars`);
  pairId = id;
  $('carWho').textContent = `ชื่อในเว็บ GPS: ${d.name}`;
  $('carSel').innerHTML = '<option value="">— ไม่จับคู่ —</option>' + cars.filter(c => c.active || c.id === d.car_id).map(c => `<option value="${c.id}">${esc(c.name)}</option>`).join('');
  $('carSel').value = d.car_id ?? '';
  $('carDlg').showModal();
}
$('carCancel').onclick = () => $('carDlg').close();
$('carForm2').onsubmit = async e => {
  e.preventDefault();
  try { await api(`${API}/gps/devices/${pairId}`, { method: 'PUT', body: { car_id: Number($('carSel').value) || null } }); $('carDlg').close(); await load(); } catch (err) { toast(err.message, true); }
};

// ---------- settings (admin) ----------
const f = $('setForm').elements;
$('setBtn').onclick = async () => {
  try {
    const s = await api(`${API}/gps/settings`);
    f.user.value = s.user; f.pass.value = ''; f.pass.placeholder = s.has_pass ? 'บันทึกไว้แล้ว (เว้นว่างถ้าไม่เปลี่ยน)' : '';
    f.enabled.checked = s.enabled || !s.has_pass;
    $('setDel').hidden = !s.has_pass; $('backBox').hidden = !data.devices.length;
    $('setDlg').showModal();
  } catch (e) { toast(e.message, true); }
};
$('setCancel').onclick = () => $('setDlg').close();
$('setForm').onsubmit = async e => {
  e.preventDefault();
  const b = $('setSave');
  b.disabled = true; b.textContent = 'กำลังทดสอบ…';
  try {
    const r = await api(`${API}/gps/settings`, { method: 'PUT', body: { user: f.user.value, pass: f.pass.value, enabled: f.enabled.checked } });
    f.pass.value = '';
    $('setDlg').close(); toast(r.cars ? `เชื่อมต่อสำเร็จ พบรถ ${r.cars} คัน` : 'บันทึกแล้ว');
    fitted = false; await load();
  } catch (err) { toast(err.message, true); }
  finally { b.disabled = false; b.textContent = 'บันทึกและทดสอบ'; }
};
$('setDel').onclick = async () => {
  if (!confirm('ลบชื่อผู้ใช้และรหัสผ่าน GPS ออกจากระบบ? (ประวัติที่ดึงมาแล้วยังอยู่)')) return;
  try { await api(`${API}/gps/settings`, { method: 'DELETE' }); $('setDlg').close(); await load(); } catch (err) { toast(err.message, true); }
};
$('backBtn').onclick = async () => {
  if (!$('backFrom').value) { toast('เลือกวันที่ก่อน', true); return; }
  try {
    const r = await api(`${API}/gps/backfill`, { method: 'POST', body: { from: $('backFrom').value } });
    toast(r.cars ? `เริ่มดึงย้อนหลัง ${r.cars} คันแล้ว ระบบทำต่อเองเบื้องหลัง` : 'มีประวัติถึงวันนั้นแล้ว');
    $('setDlg').close(); await load();
  } catch (err) { toast(err.message, true); }
};

// ---------- start ----------
async function loadContracts() {
  const m = new Map();
  for (const c of await api(`${API}/contracts/balances`)) if (c.car_id && c.status === 'active') m.set(c.car_id, [...(m.get(c.car_id) || []), c]);
  contracts = m;
}
await loadContracts().catch(e => toast(e.message, true));
await load().catch(e => toast(e.message, true));
if (admin && new URLSearchParams(location.search).has('setup')) $('setBtn').click(); // from ตั้งค่าระบบ › GPS
try { ({ L, map } = await createMap($('map'))); render(); }
catch (e) { $('map').innerHTML = `<div class="msg">${esc(e.message)}</div>`; }
setInterval(() => { if (!document.hidden) load().catch(() => { $('state').textContent = 'ติดต่อเซิร์ฟเวอร์ไม่ได้'; }); }, 60000);
