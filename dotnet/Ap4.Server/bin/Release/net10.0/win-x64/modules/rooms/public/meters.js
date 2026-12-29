import { mountShell, api, esc, toast } from '/shell.js';
import { money } from '/thai.js';
import { ymParams, monthNav, MONTHS_FULL } from './common.js';

await mountShell({ title: 'จดมิเตอร์น้ำไฟ' });
const { year, month } = ymParams();
const nav = monthNav(year, month);
const $ = id => document.getElementById(id);
$('yearBox').innerHTML = nav.sel; nav.bind();
$('tabs').innerHTML = nav.tabs;
$('title').textContent = `จดมิเตอร์น้ำไฟ · ${MONTHS_FULL[month - 1]} ${year + 543}`;
$('toBills').href = `bills.html?y=${year}&m=${month}`;
const API = `/api/m/rooms/meters/${year}/${month}`;
const KINDS = [{ k: 'water', icon: '💧', label: 'น้ำ', unit: 'ลบ.ม.' }, { k: 'elec', icon: '⚡', label: 'ไฟ', unit: 'kWh' }];
const photoUrl = f => `/api/m/rooms/meter-photo/${encodeURIComponent(f)}`;
const r2 = n => Math.round(n * 100) / 100;
const units = (p, c) => (p == null || c == null ? null : r2(c - p));
const num = v => { const s = String(v ?? '').replace(/[,\s]/g, ''); return s === '' ? null : Number(s); };

let rows = [], aiOn = false;
const done = r => r.customer_name ? r.water_curr != null && r.elec_curr != null : r.saved;
async function fetchRows() { const d = await api(API); rows = d.rows; aiOn = d.ai; }

// ---------- view switch ----------
let view = localStorage.getItem('meterView') || (matchMedia('(max-width: 900px)').matches ? 'card' : 'table');
function setView(v) {
  view = v; localStorage.setItem('meterView', v);
  document.querySelectorAll('#viewSeg button').forEach(b => b.classList.toggle('on', b.dataset.view === v));
  $('cardView').hidden = v !== 'card'; $('tableView').hidden = v !== 'table';
  if (v === 'card') renderCard(); else renderTable();
}
$('viewSeg').onclick = e => { const b = e.target.closest('button'); if (b) setView(b.dataset.view); };

// ---------- photo: shrink on the phone before upload (digits stay readable at 1600px) ----------
function shrink(file, max = 1600) {
  return new Promise((resolve, reject) => {
    const img = new Image();
    img.onload = () => {
      const s = Math.min(1, max / Math.max(img.width, img.height));
      const c = document.createElement('canvas'); c.width = Math.round(img.width * s); c.height = Math.round(img.height * s);
      c.getContext('2d').drawImage(img, 0, 0, c.width, c.height);
      URL.revokeObjectURL(img.src);
      resolve(c.toDataURL('image/jpeg', 0.85));
    };
    img.onerror = () => reject(new Error('เปิดรูปไม่ได้'));
    img.src = URL.createObjectURL(file);
  });
}
const showPhoto = f => { $('photoBig').src = photoUrl(f); $('photoDlg').showModal(); };

// ================= card view =================
let idx = 0;
const draft = {}; // values typed/AI-filled but not saved yet: { water: {val, src}, elec: {...} }
const list = () => rows.filter(r => !$('onlyTodo').checked || !done(r) || r === rows[idx]);

function warnFor(r, k, v) {
  const prev = r[`${k}_prev`];
  if (v == null || prev == null) return null;
  const u = r2(v - prev);
  if (u < 0) return ['err', `เลขครั้งนี้น้อยกว่าครั้งก่อน (${money(prev)}) — ตรวจตัวเลขอีกครั้ง หรือถ้าเปลี่ยนมิเตอร์ใหม่ให้แก้ "ครั้งก่อน"`];
  const last = r[`${k}_last_units`];
  if (last != null && last > 0 && u > Math.max(last * 3, last + 30)) return ['warn', `ใช้ ${money(u)} หน่วย มากกว่าเดือนก่อน (${money(last)} หน่วย) ผิดปกติ — ตรวจตัวเลขอีกครั้ง`];
  if (last != null && last > 5 && u === 0) return ['warn', 'เดือนนี้ใช้ 0 หน่วย — ห้องไม่มีคนอยู่หรือมิเตอร์เสีย?'];
  return null;
}

function blockHtml(r, { k, icon, label, unit }) {
  const d = draft[k];
  const v = d ? d.val : r[`${k}_curr`];
  const photo = r[`${k}_photo`];
  return `<div class="mblock" data-k="${k}">
    <h3>${icon} มิเตอร์${label}<span class="spacer"></span>
      <span class="prev">ครั้งก่อน <b>${r[`${k}_prev`] == null ? '-' : money(r[`${k}_prev`])}</b> <button type="button" data-editprev="${k}">แก้</button></span></h3>
    <div class="cam-row">
      <label class="primary">📷 ถ่ายรูปมิเตอร์<input type="file" accept="image/*" capture="environment" data-cam="${k}"></label>
      <label>🖼️ เลือกรูป<input type="file" accept="image/*" data-cam="${k}"></label>
    </div>
    <div class="read-row">
      ${photo ? `<img src="${photoUrl(photo)}" data-photo="${esc(photo)}" alt="รูปมิเตอร์${label}">` : ''}
      <input class="val ${d?.src === 'ai' ? 'ai' : ''}" data-val="${k}" inputmode="decimal" enterkeyhint="next" placeholder="เลขมิเตอร์ (${unit})" value="${v ?? ''}">
    </div>
    <div class="calc" data-calc="${k}"></div>
    <div class="msg" data-msg="${k}"></div>
  </div>`;
}

function updateCalc(r, k) {
  const inp = document.querySelector(`[data-val="${k}"]`);
  const v = num(inp.value);
  const u = units(r[`${k}_prev`], v);
  const rate = r[`${k}_rate`];
  document.querySelector(`[data-calc="${k}"]`).innerHTML = u == null ? '' : `<span>ใช้ <b class="${u < 0 ? 'neg' : ''}">${money(u)}</b> หน่วย × ${money(rate)}</span><span>= <b>${u < 0 ? '-' : money(u * rate)}</b> บาท</span>`;
  const w = warnFor(r, k, v);
  const box = document.querySelector(`[data-msg="${k}"]`);
  if (w && !box.dataset.ai) { box.className = `msg show ${w[0]}`; box.textContent = w[1]; }
  else if (!box.dataset.ai) { box.className = 'msg'; box.textContent = ''; }
}
const notes = {}; // AI / upload messages per meter, kept across re-renders until the value is edited
function setMsg(k, cls, html, sticky = false) {
  const box = document.querySelector(`[data-msg="${k}"]`);
  box.className = `msg show ${cls}`; box.innerHTML = html;
  if (sticky) { box.dataset.ai = '1'; notes[k] = [cls, html]; } else { delete box.dataset.ai; delete notes[k]; }
}

function renderChips() {
  const doneN = rows.filter(r => r.customer_name && done(r)).length, occ = rows.filter(r => r.customer_name).length;
  $('progBar').style.width = `${occ ? (doneN / occ) * 100 : 0}%`;
  $('progText').textContent = `จดแล้ว ${doneN}/${occ} ห้องที่มีผู้เช่า`;
  $('chips').innerHTML = list().map(r => {
    const i = rows.indexOf(r);
    return `<button class="${done(r) ? 'done' : ''} ${i === idx ? 'cur' : ''}" data-go="${i}" title="${esc(r.building)}">${esc(r.room)}</button>`;
  }).join('');
  $('chips').querySelector('.cur')?.scrollIntoView({ block: 'nearest', inline: 'center' });
}

function renderCard() {
  if (!rows.length) { $('mcard').innerHTML = '<p class="muted">ยังไม่มีห้อง — เพิ่มที่เมนู "ห้องและอาคาร"</p>'; return; }
  idx = Math.min(Math.max(idx, 0), rows.length - 1);
  const r = rows[idx];
  $('mcard').innerHTML = `<div class="rhead"><b>ห้อง ${esc(r.room)}</b><span class="muted">${esc(r.building)} · ${r.customer_name ? esc(r.customer_name) : 'ห้องว่าง'}</span></div>
    ${KINDS.map(K => blockHtml(r, K)).join('')}`;
  KINDS.forEach(({ k }) => { updateCalc(r, k); if (notes[k]) setMsg(k, notes[k][0], notes[k][1], true); });
  const pos = list().indexOf(r), L = list();
  $('prevBtn').disabled = pos <= 0;
  $('saveNextBtn').textContent = pos >= L.length - 1 ? 'บันทึก ✓' : 'บันทึก แล้วไปห้องถัดไป ▶';
  renderChips();
}

async function readPhoto(k, file) {
  const r = rows[idx];
  setMsg(k, 'info', `<span class="busy"></span> ${aiOn ? 'กำลังอัปโหลดและให้ AI อ่านเลขมิเตอร์…' : 'กำลังอัปโหลดรูป…'}`, true);
  try {
    const image = await shrink(file);
    const res = await api(`${API}/${r.room_id}/photo`, { method: 'POST', body: { kind: k, image, read: true } });
    Object.assign(r, { [`${k}_photo`]: res.row[`${k}_photo`], saved: res.row.saved });
    const typed = num(document.querySelector(`[data-val="${k}"]`).value);
    const rd = res.reading;
    delete notes[k];
    if (rd && rd.readable && rd.value != null) {
      draft[k] = { val: rd.value, src: 'ai' };
      renderCard();
      const conf = { high: 'มั่นใจสูง', medium: 'มั่นใจปานกลาง', low: 'ไม่ค่อยมั่นใจ' }[rd.confidence];
      const w = warnFor(r, k, rd.value);
      setMsg(k, rd.confidence === 'high' && !w ? 'info' : 'warn',
        `🤖 AI อ่านได้ <b>${money(rd.value)}</b> (${conf}${rd.digits ? ` · หน้าปัด ${esc(rd.digits)}` : ''})${rd.meter_type !== 'unknown' && rd.meter_type !== (k === 'elec' ? 'electric' : 'water') ? ' · <b>รูปนี้อาจเป็นมิเตอร์อีกชนิด</b>' : ''}<br>`
        + `${w ? esc(w[1]) + '<br>' : ''}${rd.note ? esc(rd.note) + '<br>' : ''}ตรวจกับรูปแล้วแก้ตัวเลขได้ จากนั้นกด <b>บันทึก</b>`, true);
      if (typed != null && typed !== rd.value) toast(`แทนที่เลขที่พิมพ์ไว้ (${typed}) ด้วยเลขที่ AI อ่าน`);
    } else {
      renderCard();
      setMsg(k, 'warn', rd ? `🤖 AI อ่านเลขไม่ได้: ${esc(rd.note || 'รูปไม่ชัด')} — ถ่ายใหม่ให้ชัดขึ้น หรือพิมพ์เลขเอง`
        : res.ai_error ? `บันทึกรูปแล้ว แต่ AI อ่านไม่ได้: ${esc(res.ai_error)} — พิมพ์เลขเอง` : 'บันทึกรูปแล้ว — พิมพ์เลขมิเตอร์', true);
    }
    document.querySelector(`[data-val="${k}"]`).focus();
  } catch (e) { setMsg(k, 'err', esc(e.message), true); }
}

async function saveCard() {
  const r = rows[idx];
  const body = {};
  for (const { k } of KINDS) {
    const inp = document.querySelector(`[data-val="${k}"]`);
    const v = num(inp.value);
    if (v != null && Number.isNaN(v)) { toast('ใส่ตัวเลขเท่านั้น', true); inp.focus(); return false; }
    if (v !== r[`${k}_curr`] || draft[k]) { body[`${k}_curr`] = v ?? ''; body[`${k}_src`] = draft[k]?.src === 'ai' && draft[k].val === v ? 'ai' : ''; }
    const w = warnFor(r, k, v);
    if (w?.[0] === 'err' && !confirm(`มิเตอร์${k === 'water' ? 'น้ำ' : 'ไฟ'}: ${w[1]}\n\nบันทึกต่อหรือไม่?`)) return false;
  }
  if (Object.keys(body).length) {
    try { rows[idx] = await api(`${API}/${r.room_id}`, { method: 'PUT', body }); toast(`บันทึกห้อง ${r.room} แล้ว`); }
    catch (e) { toast(e.message, true); return false; }
  }
  delete draft.water; delete draft.elec;
  return true;
}
function go(i) { delete draft.water; delete draft.elec; delete notes.water; delete notes.elec; idx = i; renderCard(); window.scrollTo({ top: 0, behavior: 'smooth' }); }

$('mcard').addEventListener('change', e => {
  const cam = e.target.closest('[data-cam]');
  if (cam && cam.files[0]) { readPhoto(cam.dataset.cam, cam.files[0]); cam.value = ''; }
});
$('mcard').addEventListener('input', e => {
  const inp = e.target.closest('[data-val]'); if (!inp) return;
  const k = inp.dataset.val;
  draft[k] = { val: num(inp.value), src: draft[k]?.src === 'ai' && num(inp.value) === draft[k].val ? 'ai' : '' };
  inp.classList.toggle('ai', draft[k].src === 'ai');
  const box = document.querySelector(`[data-msg="${k}"]`); delete box.dataset.ai; delete notes[k];
  updateCalc(rows[idx], k);
});
$('mcard').addEventListener('keydown', e => {
  if (e.key !== 'Enter' || !e.target.matches('[data-val]')) return;
  e.preventDefault();
  if (e.target.dataset.val === 'water') document.querySelector('[data-val="elec"]').focus();
  else $('saveNextBtn').click();
});
$('mcard').addEventListener('click', async e => {
  const ph = e.target.closest('[data-photo]'); if (ph) showPhoto(ph.dataset.photo);
  const ep = e.target.closest('[data-editprev]');
  if (ep) {
    const k = ep.dataset.editprev, r = rows[idx];
    const v = prompt(`เลขมิเตอร์${k === 'water' ? 'น้ำ' : 'ไฟ'}ครั้งก่อน (ใช้เมื่อเปลี่ยนมิเตอร์ใหม่ หรือเลขเดือนก่อนผิด)`, r[`${k}_prev`] ?? '');
    if (v == null) return;
    try { rows[idx] = await api(`${API}/${r.room_id}`, { method: 'PUT', body: { [`${k}_prev`]: v } }); renderCard(); } catch (err) { toast(err.message, true); }
  }
});
$('chips').onclick = async e => { const b = e.target.closest('[data-go]'); if (b && await saveCard()) go(+b.dataset.go); };
$('prevBtn').onclick = async () => { const L = list(), p = L.indexOf(rows[idx]); if (p > 0 && await saveCard()) go(rows.indexOf(L[p - 1])); };
$('saveNextBtn').onclick = async () => {
  if (!await saveCard()) return;
  const L = list(), p = L.indexOf(rows[idx]);
  // next room that still needs reading, else simply the next one
  const next = L.slice(p + 1).find(r => r.customer_name && !done(r)) || L[p + 1];
  if (next) go(rows.indexOf(next));
  else { renderCard(); toast(rows.every(r => !r.customer_name || done(r)) ? 'จดมิเตอร์ครบทุกห้องแล้ว 🎉' : 'บันทึกแล้ว (ห้องสุดท้าย)'); }
};
$('onlyTodo').onchange = () => renderChips();

// ================= table view =================
const calcT = (r, k) => {
  const u = units(r[`${k}_prev`], r[`${k}_curr`]);
  if (u == null) return ['', ''];
  return [u < 0 ? `<span class="neg">${money(u)}</span>` : money(u), u < 0 ? '' : money(u * r[`${k}_rate`])];
};
const inp = (r, f) => `<input data-room="${r.room_id}" data-f="${f}" inputmode="decimal" value="${r[f] ?? ''}">`;
const ph = (r, k) => (r[`${k}_photo`] ? `<a href="#" class="ph" data-photo="${esc(r[`${k}_photo`])}" title="ดูรูป${r[`${k}_src`] === 'ai' ? ' (AI อ่าน)' : ''}">📷</a>` : '');
function rowHtml(r, i) {
  const [wu, wb] = calcT(r, 'water'), [eu, eb] = calcT(r, 'elec');
  const newBld = i === 0 || rows[i - 1].building_id !== r.building_id;
  return (newBld ? `<tr class="bld-head"><td colspan="11">🏢 ${esc(r.building)}</td></tr>` : '') +
    `<tr class="${r.saved ? 'saved' : ''}" id="r${r.room_id}">
    <td><b>${esc(r.room)}</b></td><td>${r.customer_name ? esc(r.customer_name) : '<span class="muted">ว่าง</span>'}</td>
    <td class="bl">${inp(r, 'water_prev')}</td><td>${inp(r, 'water_curr')}${ph(r, 'water')}</td><td class="num">${wu}</td><td class="num">${wb}</td>
    <td class="bl">${inp(r, 'elec_prev')}</td><td>${inp(r, 'elec_curr')}${ph(r, 'elec')}</td><td class="num">${eu}</td><td class="num">${eb}</td>
    <td class="bl muted" style="font-size:12px">${r.read_date ? r.read_date.split('-').reverse().join('/') : ''}</td></tr>`;
}
function renderTable() {
  $('rows').innerHTML = rows.map(rowHtml).join('') || '<tr><td colspan="11" class="muted">ยังไม่มีห้อง — เพิ่มที่เมนู "ห้องและอาคาร"</td></tr>';
}
const tbody = $('rows');
tbody.addEventListener('change', async e => {
  const el = e.target.closest('input[data-f]'); if (!el) return;
  const v = el.value.replace(/,/g, '').trim();
  if (v !== '' && isNaN(Number(v))) { toast('ใส่ตัวเลขเท่านั้น', true); return; }
  try {
    const r = await api(`${API}/${el.dataset.room}`, { method: 'PUT', body: { [el.dataset.f]: v } });
    rows[rows.findIndex(x => x.room_id === r.room_id)] = r;
    const tr = document.getElementById(`r${r.room_id}`);
    const tmp = document.createElement('tbody'); tmp.innerHTML = rowHtml(r, 1);
    const a = document.activeElement?.dataset;
    tr.replaceWith(tmp.firstElementChild);
    if (a?.room) tbody.querySelector(`input[data-room="${a.room}"][data-f="${a.f}"]`)?.focus();
  } catch (err) { toast(err.message, true); }
});
tbody.addEventListener('keydown', e => {
  if (e.key !== 'Enter') return;
  const el = e.target.closest('input[data-f]'); if (!el) return;
  e.preventDefault();
  const all = [...tbody.querySelectorAll(`input[data-f="${el.dataset.f}"]`)];
  const next = all[all.indexOf(el) + (e.shiftKey ? -1 : 1)];
  if (next) next.focus(); else el.blur(); // moving focus fires the native change event (which saves)
});
tbody.addEventListener('focusin', e => e.target.select?.());
tbody.addEventListener('click', e => { const a = e.target.closest('[data-photo]'); if (a) { e.preventDefault(); showPhoto(a.dataset.photo); } });

// ---------- start ----------
await fetchRows();
if (!aiOn) $('aiWarn').innerHTML = '<div class="line-warn">ถ่ายรูปมิเตอร์เก็บไว้ได้เลย แต่การให้ AI อ่านตัวเลขอัตโนมัติต้องตั้งค่าก่อน — ผู้ดูแลระบบตั้งได้ที่ <a href="/ai.html">ตั้งค่าระบบ › AI อ่านมิเตอร์</a></div>';
// start at the first occupied room that still needs reading
idx = Math.max(0, rows.findIndex(r => r.customer_name && !done(r)));
setView(view);
