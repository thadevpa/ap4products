import { mountShell, api, esc, toast } from '/shell.js';
import { MONTHS_FULL, be } from './common.js';
import { createMap, mapsLink, minutes, km } from './gps-map.js';

const API = '/api/m/rental/gps', $ = id => document.getElementById(id);
await mountShell({ title: 'ประวัติการวิ่ง (GPS)' });
const p = new URLSearchParams(location.search);
const iso = d => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
const isDate = s => /^\d{4}-\d{2}-\d{2}$/.test(s || '');
let devices = [], day = null, month = null, L = null, map = null, layer = null, sel = null, seq = 0;
const label = d => d.car_name || d.name;

$('date').value = isDate(p.get('date')) ? p.get('date') : iso(new Date());

function draw() {
  if (!map || !day) return;
  layer?.remove();
  layer = L.layerGroup().addTo(map);
  const at = i => [day.points[i][1], day.points[i][2]];
  if (!day.points.length) return;
  const all = day.points.map((_, i) => at(i));
  L.polyline(all, { color: '#2563eb', weight: 3, opacity: sel == null ? 0.75 : 0.25 }).addTo(layer);
  const trip = sel == null ? null : day.trips[sel];
  const part = trip ? all.slice(trip.from, trip.to + 1) : all;
  if (trip) L.polyline(part, { color: '#dc2626', weight: 5, opacity: 0.85 }).addTo(layer);
  day.points.forEach((x, i) => {
    if (trip && (i < trip.from || i > trip.to)) return;
    L.circleMarker(at(i), { radius: 3, weight: 1, color: '#1e3a8a', fillColor: '#fff', fillOpacity: 1 }).bindTooltip(`${x[0]} · ${Math.round(x[3])} กม./ชม.`).addTo(layer);
  });
  const end = (pos, text, color) => L.circleMarker(pos, { radius: 8, weight: 3, color: '#fff', fillColor: color, fillOpacity: 1 }).bindTooltip(text).addTo(layer);
  end(part[0], `เริ่ม ${trip ? trip.start : day.points[0][0]}`, '#16a34a');
  end(part.at(-1), `สิ้นสุด ${trip ? trip.end : day.points.at(-1)[0]}`, '#dc2626');
  map.fitBounds(L.latLngBounds(part), { padding: [30, 30], maxZoom: 16 });
}

function renderDay() {
  const d = day.day;
  $('sum').innerHTML = d ? `<span>ระยะทาง <b>${km(d.km)}</b> กม.</span><span>เวลาวิ่ง <b>${minutes(d.move_min) || '0 นาที'}</b></span><span>จำนวนเที่ยว <b>${d.trips}</b></span><span>ความเร็วสูงสุด <b>${Math.round(d.max_speed)}</b> กม./ชม.</span>` : '';
  $('trips').innerHTML = day.trips.map((t, i) => {
    const a = day.points[t.from], b = day.points[t.to];
    return `<div class="gps-trip ${i === sel ? 'sel' : ''}" data-i="${i}"><b>${t.start} – ${t.end}</b> · ${km(t.km)} กม. · ${minutes(t.minutes) || '0 นาที'}<div class="bal-note">สูงสุด ${Math.round(t.max_speed)} กม./ชม. ·
      <a href="${mapsLink(a[1], a[2])}" target="_blank" rel="noopener">จุดเริ่ม</a> · <a href="${mapsLink(b[1], b[2])}" target="_blank" rel="noopener">จุดสิ้นสุด</a></div></div>
      ${t.stop_after != null ? `<div class="gps-stop">จอด ${minutes(t.stop_after)}</div>` : ''}`;
  }).join('') || `<div class="gps-trip">${day.points.length ? 'วันนี้รถไม่ได้วิ่ง' : 'ไม่มีข้อมูลของวันนี้'}</div>`;
  draw();
}

function renderMonth() {
  $('monthTitle').textContent = `ระยะทางต่อวัน (กม.) · ${MONTHS_FULL[month.month - 1]} ${be(month.year)}`;
  const nums = Array.from({ length: month.days }, (_, i) => i + 1), cur = Number($('dev').value), today = Number($('date').value.slice(8));
  $('month').innerHTML = month.devices.length ? `<table><thead><tr><th>รถ</th><th>รวม</th>${nums.map(n => `<th>${n}</th>`).join('')}</tr></thead><tbody>${month.devices.map(d => {
    const by = new Map(d.days.map(x => [x.day, x]));
    return `<tr><td>${esc(label(d))}</td><td><b>${km(d.days.reduce((s, x) => s + x.km, 0))}</b></td>${nums.map(n => { const x = by.get(n); return `<td data-d="${n}" data-id="${d.id}" class="${d.id === cur && n === today ? 'sel' : ''}"${x ? ` title="${x.trips} เที่ยว · สูงสุด ${Math.round(x.max_speed)} กม./ชม."` : ''}>${x ? km(Math.round(x.km)) : ''}</td>`; }).join('')}</tr>`;
  }).join('')}</tbody></table>` : '<div class="gps-trip">ยังไม่มีประวัติของเดือนนี้</div>';
}

async function load() {
  const id = Number($('dev').value), date = $('date').value, mine = ++seq;
  if (!id || !isDate(date)) return;
  history.replaceState(null, '', `?id=${id}&date=${date}`);
  const [y, m] = date.split('-').map(Number);
  try {
    const [a, b] = await Promise.all([api(`${API}/devices/${id}/day/${date}`), month?.year === y && month?.month === m ? month : api(`${API}/month/${y}/${m}`)]);
    if (mine !== seq) return; // changed again meanwhile
    day = a; month = b; sel = null;
    renderDay(); renderMonth();
  } catch (e) { toast(e.message, true); }
}
const shift = n => { const [y, m, d] = $('date').value.split('-').map(Number); if (y) { $('date').value = iso(new Date(y, m - 1, d + n)); load(); } };
$('dev').onchange = load; $('date').onchange = load; $('prev').onclick = () => shift(-1); $('next').onclick = () => shift(1);
$('trips').onclick = e => {
  if (e.target.closest('a')) return;
  const t = e.target.closest('[data-i]');
  if (t) { sel = sel === Number(t.dataset.i) ? null : Number(t.dataset.i); renderDay(); }
};
$('month').onclick = e => {
  const c = e.target.closest('td[data-d]');
  if (!c) return;
  if (![...$('dev').options].some(o => o.value === c.dataset.id)) return;
  $('dev').value = c.dataset.id; $('date').value = $('date').value.slice(0, 8) + c.dataset.d.padStart(2, '0');
  load(); scrollTo({ top: 0, behavior: 'smooth' });
};
$('csvBtn').onclick = () => {
  if (!month?.devices.length) { toast('ยังไม่มีข้อมูลของเดือนนี้', true); return; }
  // a leading = + - @ would run as a formula in Excel
  const q = v => `"${String(v).replace(/^[=+\-@]/, "'$&").replace(/"/g, '""')}"`;
  const rows = [['รถ', 'วันที่', 'ระยะทาง (กม.)', 'เวลาวิ่ง (นาที)', 'จำนวนเที่ยว', 'ความเร็วสูงสุด'], ...month.devices.flatMap(d => d.days.map(x => [label(d), `${month.year}-${String(month.month).padStart(2, '0')}-${String(x.day).padStart(2, '0')}`, x.km, x.move_min, x.trips, x.max_speed]))];
  const a = document.createElement('a');
  a.href = URL.createObjectURL(new Blob(['\ufeff' + rows.map(r => r.map(q).join(',')).join('\r\n')], { type: 'text/csv' }));
  a.download = `gps-${month.year}-${String(month.month).padStart(2, '0')}.csv`; a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
};

try {
  devices = (await api(API)).devices;
  $('dev').innerHTML = devices.map(d => `<option value="${d.id}">${esc(label(d))}</option>`).join('') || '<option value="">ยังไม่มีข้อมูล GPS</option>';
  const want = p.get('car') ? devices.find(d => d.car_id === Number(p.get('car'))) : devices.find(d => d.id === Number(p.get('id')));
  if (want) $('dev').value = want.id;
  else if (p.get('car')) toast('รถคันนี้ยังไม่ได้จับคู่กับ GPS', true);
  if (!devices.length) $('trips').innerHTML = '<div class="gps-trip">ยังไม่มีข้อมูล ตั้งค่าที่หน้า แผนที่รถ (GPS) ก่อน</div>';
  await load();
} catch (e) { toast(e.message, true); }
try { ({ L, map } = await createMap($('map'))); draw(); }
catch (e) { $('map').innerHTML = `<div class="msg">${esc(e.message)}</div>`; }
