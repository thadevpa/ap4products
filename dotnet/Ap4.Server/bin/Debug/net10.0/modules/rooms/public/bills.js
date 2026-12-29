import { mountShell, api, esc, toast } from '/shell.js';
import { lineBadge, showLinkCode } from '/line-link.js';
import { thaiDate, money, todayISO } from '/thai.js';
import { ymParams, monthNav, MONTHS_FULL } from './common.js';

const API = '/api/m/rooms/bills';
await mountShell({ title: 'ใบแจ้งหนี้ / ใบเสร็จ ห้องเช่า' });
const { year, month } = ymParams();
const nav = monthNav(year, month);
document.getElementById('yearBox').innerHTML = nav.sel; nav.bind();
document.getElementById('tabs').innerHTML = nav.tabs;
document.getElementById('title').textContent = `ใบแจ้งหนี้ / ใบเสร็จ · ${MONTHS_FULL[month - 1]} ${year + 543}`;
document.getElementById('issueDate').value = todayISO();
const $ = id => document.getElementById(id);

const payBadge = x => x.status === 'void' ? '<span class="badge void">ยกเลิก</span>'
  : x.paid ? `<span class="badge on" title="รับเงิน ${thaiDate(x.paid_date)}">ชำระแล้ว</span>`
  : x.overdue_days ? `<span class="badge late">ค้าง ${x.overdue_days} วัน</span>`
  : `<span class="badge wait" title="ครบกำหนด ${thaiDate(x.due_date)}">รอชำระ</span>`;
const lineCell = (cid, links) => !cid ? '' : links[cid] ? lineBadge(links[cid]) : `<button class="small" data-link="${cid}">ผูก LINE</button>`;
const sent = x => [x.line_sent_at && `ส่งไลน์ ${thaiDate(x.line_sent_at.slice(0, 10))}`, x.reminded_at && `ทวง ${x.remind_count} ครั้ง`].filter(Boolean).join(' · ');

let data;
async function loadOverdue() {
  const od = await api(`${API}/overdue`);
  $('overdueCard').hidden = !od.bills.length;
  $('overdueSum').textContent = od.bills.length ? `${od.bills.length} ใบ · ${money(od.bills.reduce((s, x) => s + x.total, 0))} บาท` : '';
  $('overdueRows').innerHTML = od.bills.map(x => `<tr><td><a href="bill.html?id=${x.id}">${esc(x.doc_no)}</a></td><td>${esc(x.room_label)}</td><td>${esc(x.customer_name)}</td>
    <td>${thaiDate(x.due_date)}</td><td class="num">${x.overdue_days}</td><td class="num">${money(x.total)}</td><td>${lineCell(x.customer_id, od.links)}</td>
    <td><div class="acts">${od.links[x.customer_id] ? `<button class="small primary" data-remind="${x.id}">แจ้งเตือน LINE</button>` : ''}<button class="small" data-paid="${x.id}">รับเงินแล้ว</button></div></td></tr>`).join('');
  $('overdueCard').dataset.ids = od.bills.filter(x => od.links[x.customer_id]).map(x => x.id).join(',');
}

async function load() {
  data = await api(`${API}/month/${year}/${month}`);
  $('lineWarn').innerHTML = !data.line.configured
    ? '<div class="line-warn">ยังไม่ได้เชื่อม LINE — ผู้ดูแลระบบตั้งค่าได้ที่เมนู <a href="/line.html">ตั้งค่าระบบ › LINE</a></div>'
    : !/^https:/.test(data.line.public_url) ? '<div class="line-warn">ยังไม่ได้ตั้ง "URL สาธารณะ" แบบ https — ส่งเอกสารทางไลน์ไม่ได้ (<a href="/line.html">ตั้งค่า LINE</a>)</div>' : '';
  $('nextNo').textContent = `เลขที่ถัดไป: ${data.next_no}`;
  const act = data.bills.filter(b => b.status !== 'void');
  const occupied = data.rooms.filter(r => r.customer_id).length;
  $('stats').innerHTML = [
    ['ห้องมีผู้เช่า', `${occupied} / ${data.rooms.length}`],
    ['จดมิเตอร์แล้ว', `${data.rooms.filter(r => r.customer_id && r.meter_done).length} / ${occupied}`],
    ['ออกใบแจ้งหนี้', `${act.length} ใบ`],
    ['ยอดแจ้งหนี้', money(act.reduce((s, b) => s + b.total, 0))],
    ['รับเงินแล้ว', money(act.filter(b => b.paid).reduce((s, b) => s + b.total, 0))],
    ['ค้างรับ', money(act.filter(b => !b.paid).reduce((s, b) => s + b.total, 0))],
  ].map(([l, v]) => `<div class="card"><span class="muted" style="font-size:12px">${l}</span><b>${v}</b></div>`).join('');
  let lastB = null;
  $('rows').innerHTML = data.rooms.map(r => {
    const head = r.building_id !== lastB ? `<tr class="bld-head"><td colspan="10">🏢 ${esc(r.building_name)}</td></tr>` : '';
    lastB = r.building_id;
    const a = r.bills.find(b => b.status !== 'void');
    const linked = a && data.links[r.customer_id];
    const can = !a && r.customer_id && !r.error;
    return head + `<tr>
      <td>${can ? `<input type="checkbox" class="chk" value="${r.id}">` : ''}</td>
      <td><b>${esc(r.name)}</b> ${r.rent_type === 'รายวัน' ? '<span class="badge day">รายวัน</span>' : ''}</td>
      <td>${r.customer_id ? esc(r.customer_name) : '<span class="muted">ว่าง</span>'}</td>
      <td>${!r.customer_id ? '' : r.meter_done ? '<span class="badge on">จดแล้ว</span>' : `<a href="meters.html?y=${year}&m=${month}"><span class="badge wait">ยังไม่จด</span></a>`}</td>
      <td class="num">${r.error ? `<span class="badge late" title="${esc(r.error)}">ผิดพลาด</span>` : a ? money(a.total) : money(r.preview)}</td>
      <td>${r.bills.map(b => `<div class="${b.status === 'void' ? 'muted' : ''}"><a href="bill.html?id=${b.id}">${esc(b.doc_no)}</a>${b.status !== 'void' && sent(b) ? `<div class="muted" style="font-size:11px">${sent(b)}</div>` : ''}</div>`).join('')}</td>
      <td>${a?.receipt_no ? esc(a.receipt_no) : ''}</td>
      <td>${a ? payBadge(a) : ''}</td>
      <td>${a || r.customer_id ? lineCell(r.customer_id, data.links) : ''}</td>
      <td><div class="acts">${a
        ? `<a href="bill.html?id=${a.id}"><button class="small">แก้ไข</button></a><a href="bill-print.html?ids=${a.id}" target="_blank"><button class="small">PDF</button></a>`
          + (!a.paid ? `<button class="small" data-paid="${a.id}">รับเงินแล้ว</button>` : '')
          + (linked ? `<button class="small primary" data-line="${a.id}">ส่ง LINE</button>` : '')
          + (linked && a.overdue_days ? `<button class="small danger" data-remind="${a.id}">ทวงถาม</button>` : '')
        : can ? `<button class="small primary" data-gen="${r.id}">ออกใบแจ้งหนี้</button>` : ''}</div></td></tr>`;
  }).join('') || '<tr><td colspan="10" class="muted">ยังไม่มีห้อง — เพิ่มที่เมนู "ห้องและอาคาร"</td></tr>';
  $('chkAll').checked = false;
}

async function generate(roomIds) {
  const missing = data.rooms.filter(r => r.customer_id && !r.meter_done && !r.bills.some(b => b.status !== 'void') && (!roomIds || roomIds.includes(r.id)));
  if (missing.length && !confirm(`ยังไม่จดมิเตอร์ ${missing.length} ห้อง (${missing.map(r => r.name).join(', ')})\nบิลของห้องเหล่านี้จะไม่มีค่าน้ำ/ค่าไฟ — ออกต่อหรือไม่?`)) return;
  try {
    const r = await api(`${API}/month/${year}/${month}/generate`, { method: 'POST', body: { room_ids: roomIds, issue_date: $('issueDate').value } });
    toast(`ออกใบแจ้งหนี้ ${r.created.length} ใบ` + (r.skipped.length ? ` · ข้าม ${r.skipped.length} ห้อง` : ''));
    load();
  } catch (e) { toast(e.message, true); }
}
async function sendLine(ids, kind) {
  if (!ids.length) return toast('ไม่มีรายการที่ส่งได้ (ต้องออกใบแล้วและผู้เช่าผูกไลน์แล้ว)', true);
  if (ids.length > 1 && !confirm(`ส่งทางไลน์ ${ids.length} รายการ?`)) return;
  try {
    const r = await api(`${API}/line`, { method: 'POST', body: { ids, kind } });
    if (r.failed) toast(`ส่งได้ ${r.sent} · ไม่สำเร็จ ${r.failed}: ${r.results.filter(x => !x.ok).map(x => `${x.doc_no || ''} ${x.error}`).join(', ')}`, true);
    else toast(kind === 'reminder' ? `แจ้งเตือนค้างชำระแล้ว ${r.sent} รายการ` : `ส่งเอกสารทางไลน์แล้ว ${r.sent} รายการ`);
    load(); loadOverdue();
  } catch (e) { toast(e.message, true); }
}

$('genBtn').onclick = () => generate(null);
$('genSelBtn').onclick = () => { const ids = [...document.querySelectorAll('.chk:checked')].map(c => +c.value); ids.length ? generate(ids) : toast('ยังไม่ได้เลือกห้อง', true); };
$('chkAll').onchange = e => document.querySelectorAll('.chk').forEach(c => { c.checked = e.target.checked; });
const activeBills = () => data.bills.filter(b => b.status !== 'void');
$('printInvBtn').onclick = () => { const ids = activeBills().map(b => b.id); ids.length ? open(`bill-print.html?ids=${ids}&doc=inv`) : toast('ยังไม่มีใบแจ้งหนี้', true); };
$('printRcBtn').onclick = () => { const ids = activeBills().filter(b => b.paid).map(b => b.id); ids.length ? open(`bill-print.html?ids=${ids}&doc=rc`) : toast('ยังไม่มีใบที่รับเงินแล้ว', true); };
$('lineAllBtn').onclick = () => sendLine(activeBills().filter(b => data.links[b.customer_id] && !b.line_sent_at).map(b => b.id), 'doc');
$('remindAllBtn').onclick = () => sendLine(($('overdueCard').dataset.ids || '').split(',').filter(Boolean).map(Number), 'reminder');

document.addEventListener('click', async e => {
  const t = e.target.closest('button'); if (!t) return;
  if (t.dataset.gen) generate([+t.dataset.gen]);
  if (t.dataset.line) sendLine([+t.dataset.line], 'doc');
  if (t.dataset.remind) sendLine([+t.dataset.remind], 'reminder');
  if (t.dataset.link) { await showLinkCode(+t.dataset.link); load(); loadOverdue(); }
  if (t.dataset.paid) {
    const d = prompt('วันที่รับเงิน (ปปปป-ดด-วว)', todayISO()); if (d == null) return;
    try { const r = await api(`${API}/${t.dataset.paid}/pay`, { method: 'POST', body: { date: d } }); toast(`รับเงินแล้ว · ใบเสร็จเลขที่ ${r.receipt_no}`); load(); loadOverdue(); }
    catch (err) { toast(err.message, true); }
  }
});

// ----- settings -----
const sform = $('sform');
const imgs = {};
const showImg = k => { const el = $(`${k}Img`); el.hidden = !imgs[k] && k !== 'logo'; el.src = imgs[k] || 'logo.jpg'; };
$('settingsBtn').onclick = async () => {
  const st = await api('/api/m/rooms/settings');
  sform.reset();
  for (const el of sform.elements) if (el.name && el.name in st) el.value = st[el.name] ?? '';
  imgs.logo = st.logo || ''; imgs.stamp = st.stamp || ''; showImg('logo'); showImg('stamp');
  $('dlg').showModal();
};
sform.addEventListener('change', e => {
  const k = e.target.dataset.img; if (!k || !e.target.files[0]) return;
  const img = new Image();
  img.onload = () => {
    const s = Math.min(1, 500 / Math.max(img.width, img.height));
    const c = document.createElement('canvas'); c.width = img.width * s; c.height = img.height * s;
    c.getContext('2d').drawImage(img, 0, 0, c.width, c.height);
    imgs[k] = c.toDataURL('image/png'); showImg(k); URL.revokeObjectURL(img.src);
  };
  img.src = URL.createObjectURL(e.target.files[0]);
});
sform.addEventListener('click', e => { const k = e.target.dataset.clear; if (k) { imgs[k] = ''; showImg(k); } });
$('dlg').addEventListener('close', async () => {
  if ($('dlg').returnValue !== 'ok') return;
  const body = Object.fromEntries([...new FormData(sform)].filter(([, v]) => typeof v === 'string'));
  body.logo = imgs.logo; body.stamp = imgs.stamp;
  try { await api('/api/m/rooms/settings', { method: 'PUT', body }); toast('บันทึกการตั้งค่าแล้ว'); load(); }
  catch (err) { toast(err.message, true); $('dlg').showModal(); }
});

load(); loadOverdue();
