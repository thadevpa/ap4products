import { mountShell, api, esc, toast } from '/shell.js';
import { MONTHS, MONTHS_FULL, be, money, yearSelect } from './common.js';
import { lineBadge, showLinkCode } from '/line-link.js';
import { thaiDate } from './contract-fields.js';

const API = '/api/m/rental/receipts';
await mountShell({ title: 'ใบเสร็จ' });

// Default to last month: receipts are issued after the month ends.
const q = new URLSearchParams(location.search);
const now = new Date();
const prev = new Date(now.getFullYear(), now.getMonth() - 1, 1);
let year = Number(q.get('y')) || prev.getFullYear();
let month = Number(q.get('m')) || prev.getMonth() + 1;
const go = (y, m) => { location.search = `?y=${y}&m=${m}`; };

const pad = n => String(n).padStart(2, '0');
document.getElementById('issueDate').value = `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
document.getElementById('yearBox').append(yearSelect(year, y => go(y, month)));
document.getElementById('tabs').innerHTML = `<nav class="month-tabs">${MONTHS.map((m, i) =>
  `<a class="${month === i + 1 ? 'active' : ''}" href="?y=${year}&m=${i + 1}">${m}</a>`).join('')}</nav>`;
document.getElementById('title').textContent = `ใบแจ้งหนี้/ใบเสร็จรับเงิน · ${MONTHS_FULL[month - 1]} ${be(year)}`;

let data;
// payment status badge for a receipt summary
const payBadge = x => x.status === 'void' ? ''
  : x.paid ? `<span class="badge on" title="รับเงิน ${thaiDate(x.paid_date)}">ชำระแล้ว</span>`
  : x.overdue_days ? `<span class="badge late">ค้าง ${x.overdue_days} วัน</span>`
  : `<span class="badge wait" title="ครบกำหนด ${thaiDate(x.due_date)}">รอชำระ</span>`;
const sentInfo = x => [x.line_sent_at && `ส่งไลน์ ${thaiDate(x.line_sent_at.slice(0, 10))}`, x.reminded_at && `ทวง ${x.remind_count} ครั้ง ล่าสุด ${thaiDate(x.reminded_at.slice(0, 10))}`].filter(Boolean).join(' · ');
const lineCell = (customerId, links) => !customerId ? '<span class="muted" title="แถวนี้ไม่ได้ผูกกับลูกค้า">-</span>'
  : links[customerId] ? lineBadge(links[customerId]) : `<button class="small" data-link="${customerId}">ผูก LINE</button>`;

async function loadOverdue() {
  const od = await api(`${API}/overdue`);
  const card = document.getElementById('overdueCard');
  card.hidden = !od.receipts.length;
  document.getElementById('overdueSum').textContent = od.receipts.length ? `${od.receipts.length} ใบ · ${money(od.receipts.reduce((s, x) => s + x.total, 0))} บาท` : '';
  document.getElementById('overdueRows').innerHTML = od.receipts.map(x => `<tr>
    <td><a href="receipt.html?id=${x.id}">${esc(x.doc_no)}</a></td><td>${esc(x.customer_name)}</td><td>${thaiDate(x.due_date)}</td>
    <td class="num">${x.overdue_days}</td><td class="num">${money(x.total)}</td><td>${lineCell(x.customer_id, od.links)}</td>
    <td class="muted" style="font-size:12px">${x.reminded_at ? `${thaiDate(x.reminded_at.slice(0, 10))} (${x.remind_count})` : '-'}</td>
    <td><div class="acts">${od.links[x.customer_id] ? `<button class="small primary" data-remind="${x.id}">แจ้งเตือน LINE</button>` : ''}<button class="small" data-paid="${x.id}" data-vat="${x.vat_mode}">รับเงินแล้ว</button></div></td></tr>`).join('');
  card.dataset.ids = od.receipts.filter(x => od.links[x.customer_id]).map(x => x.id).join(',');
}

async function load() {
  data = await api(`${API}/month/${year}/${month}`);
  document.getElementById('lineWarn').innerHTML = !data.line.configured
    ? '<div class="line-warn">ยังไม่ได้เชื่อม LINE — ผู้ดูแลระบบตั้งค่าได้ที่เมนู <a href="/line.html">ตั้งค่าระบบ › LINE</a></div>'
    : !/^https:/.test(data.line.public_url) ? '<div class="line-warn">ยังไม่ได้ตั้ง "URL สาธารณะ" แบบ https — ส่งลิงก์ใบเสร็จทางไลน์ไม่ได้ (<a href="/line.html">ตั้งค่า LINE</a>)</div>' : '';
  document.getElementById('nextNo').textContent = `เลขที่ถัดไป: ${data.next_no}`;
  const tb = document.getElementById('rows');
  tb.innerHTML = data.rows.map(r => {
    const recs = r.receipts;
    const active = recs.find(x => x.status !== 'void');
    const recHtml = recs.map(x => `<div class="${x.status === 'void' ? 'muted' : ''}">
        <a href="receipt.html?id=${x.id}">${esc(x.doc_no)}</a> ${money(x.total)}
        ${x.status === 'void' ? '<span class="badge void">ยกเลิก</span>' : (Math.abs(x.total - (x.vat_mode === 'excl' ? x.vat : 0) - r.income) > 0.005 ? '<span class="badge" title="ยอดใบเสร็จไม่ตรงกับรายได้ในตาราง">ยอดไม่ตรง</span>' : '')}
        ${x.status !== 'void' && x.vat_mode ? `<span class="badge" title="VAT ${money(x.vat)}">VAT</span>${x.no_address ? ' <span class="badge wait" title="ใบกำกับภาษีต้องมีชื่อและที่อยู่ลูกค้า">ขาดชื่อ/ที่อยู่</span>' : ''}` : ''}
        ${x.status !== 'void' && sentInfo(x) ? `<div class="muted" style="font-size:11px">${sentInfo(x)}</div>` : ''}</div>`).join('');
    const linked = active && data.links[r.customer_id];
    return `<tr>
      <td>${!active && r.income > 0 ? `<input type="checkbox" class="chk" value="${r.id}">` : ''}</td>
      <td>${esc(r.car_name || '')}</td><td>${esc(r.customer_name || '')}</td>
      <td class="num">${r.days || ''}</td><td class="num">${money(r.rate)}</td><td class="num">${money(r.income, true)}</td>
      <td>${recHtml || (r.income > 0 ? '<span class="muted">ยังไม่ออก</span>' : '')}</td>
      <td>${active ? payBadge(active) : ''}</td>
      <td>${r.income > 0 || active ? lineCell(r.customer_id, data.links) : ''}</td>
      <td><div class="acts">${active
        ? `<a href="receipt.html?id=${active.id}"><button class="small">แก้ไข</button></a><a href="receipt-print.html?ids=${active.id}" target="_blank"><button class="small">PDF</button></a>`
          + (!active.paid ? `<button class="small" data-paid="${active.id}" data-vat="${active.vat_mode}">รับเงินแล้ว</button>` : '')
          + (linked ? `<button class="small primary" data-line="${active.id}">ส่ง LINE</button>` : '')
          + (linked && active.overdue_days ? `<button class="small danger" data-remind="${active.id}">ทวงถาม</button>` : '')
        : r.income > 0 ? `<button class="small primary" data-gen="${r.id}">ออกใบเสร็จ</button>` : ''}</div></td></tr>`;
  }).join('') || '<tr><td colspan="10" class="muted">เดือนนี้ยังไม่มีแถวรายได้</td></tr>';
  document.getElementById('sumIncome').textContent = money(data.rows.reduce((s, r) => s + r.income, 0));
  document.getElementById('chkAll').checked = false;
}

async function generate(rowIds) {
  const issue_date = document.getElementById('issueDate').value;
  try {
    const r = await api(`${API}/month/${year}/${month}/generate`, { method: 'POST', body: { row_ids: rowIds, issue_date } });
    toast(r.created.length ? `สร้างใบเสร็จ ${r.created.length} ใบ` : 'ไม่มีแถวที่ต้องสร้างใหม่');
    await load();
    return r.created;
  } catch (e) { toast(e.message, true); return []; }
}

async function sendLine(ids, kind) {
  const what = kind === 'reminder' ? 'แจ้งเตือนค้างชำระ' : 'ส่งเอกสาร';
  try {
    const r = await api(`${API}/line`, { method: 'POST', body: { ids, kind } });
    const errs = r.results.filter(x => !x.ok);
    if (errs.length) toast(`${what}ทางไลน์ ${r.sent} ใบ · ไม่สำเร็จ ${errs.length}: ${errs.slice(0, 3).map(x => `${x.doc_no || x.id} ${x.error}`).join(', ')}`, true);
    else toast(`${what}ทางไลน์แล้ว ${r.sent} ใบ`);
  } catch (e) { toast(e.message, true); }
  await refresh();
}
async function refresh() { await Promise.all([load(), loadOverdue()]); }

// one handler for both tables
document.getElementById('app').addEventListener('click', async e => {
  const b = e.target.closest('[data-gen],[data-paid],[data-line],[data-remind],[data-link]');
  if (!b) return;
  const d = b.dataset;
  if (d.gen) return generate([Number(d.gen)]);
  if (d.link) { await showLinkCode(Number(d.link)).catch(err => toast(err.message, true)); return refresh(); }
  if (d.paid && d.vat) return askPaidDate(Number(d.paid));
  if (d.paid) {
    try { await api(`${API}/${d.paid}/paid`, { method: 'POST', body: {} }); toast('บันทึกรับเงินแล้ว'); } catch (err) { toast(err.message, true); }
    return refresh();
  }
  if (d.line) return sendLine([Number(d.line)], 'receipt');
  if (d.remind && confirm('ส่งข้อความแจ้งเตือนค้างชำระทางไลน์?')) return sendLine([Number(d.remind)], 'reminder');
});
const paidDlg = document.getElementById('paidDlg');
function askPaidDate(id) {
  document.getElementById('paidDate').value = `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
  document.getElementById('paidForm').onsubmit = async e => {
    e.preventDefault();
    paidDlg.close();
    try { await api(`${API}/${id}/paid`, { method: 'POST', body: { date: document.getElementById('paidDate').value } }); toast('ออกใบกำกับภาษีแล้ว'); } catch (err) { toast(err.message, true); }
    refresh();
  };
  paidDlg.showModal();
}
document.getElementById('paidCancel').onclick = () => paidDlg.close();
document.getElementById('remindAllBtn').onclick = () => {
  const ids = (document.getElementById('overdueCard').dataset.ids || '').split(',').map(Number).filter(Boolean);
  if (!ids.length) return toast('ไม่มีใบค้างชำระของลูกค้าที่ผูกไลน์แล้ว', true);
  if (confirm(`ส่งแจ้งเตือนค้างชำระทางไลน์ ${ids.length} ใบ?`)) sendLine(ids, 'reminder');
};
document.getElementById('lineAllBtn').onclick = () => {
  const recs = data.receipts.filter(x => x.status !== 'void' && data.links[x.customer_id]);
  const fresh = recs.filter(x => !x.line_sent_at);
  if (!recs.length) return toast('ไม่มีใบของลูกค้าที่ผูกไลน์แล้ว', true);
  const ids = (fresh.length ? fresh : recs).map(x => x.id);
  const msg = fresh.length ? `ส่งเอกสารทางไลน์ ${fresh.length} ใบ (เฉพาะที่ยังไม่เคยส่ง)?` : `ทุกใบเคยส่งแล้ว ส่งซ้ำทั้งหมด ${recs.length} ใบ?`;
  if (confirm(msg)) sendLine(ids, 'receipt');
};
document.getElementById('chkAll').onchange = e => document.querySelectorAll('.chk').forEach(c => { c.checked = e.target.checked; });
document.getElementById('genSelBtn').onclick = () => {
  const ids = [...document.querySelectorAll('.chk:checked')].map(c => Number(c.value));
  if (!ids.length) return toast('ยังไม่ได้เลือกแถว', true);
  generate(ids);
};
document.getElementById('genBtn').onclick = () => {
  const n = data.rows.filter(r => r.income > 0 && !r.receipts.some(x => x.status !== 'void')).length;
  if (!n) return toast('ทุกแถวที่มีรายได้ออกใบเสร็จแล้ว');
  if (confirm(`สร้างใบเสร็จ ${n} ใบ สำหรับ ${MONTHS_FULL[month - 1]} ${be(year)} ?`)) generate([]);
};
document.getElementById('printAllBtn').onclick = () => {
  const ids = data.receipts.filter(x => x.status !== 'void').map(x => x.id);
  if (!ids.length) return toast('เดือนนี้ยังไม่มีใบเสร็จ', true);
  open(`receipt-print.html?ids=${ids.join(',')}`, '_blank');
};

// ---------- settings dialog ----------
const dlg = document.getElementById('dlg');
const sform = document.getElementById('sform');
const imgs = {};
const DEFAULT_IMG = { logo: 'logo.jpg' };
const showImg = k => { const im = document.getElementById(k + 'Img'); const src = imgs[k] || DEFAULT_IMG[k] || ''; im.hidden = !src; im.src = src; im.title = imgs[k] ? '' : 'ค่าเริ่มต้น'; };

// shrink an uploaded image to at most 500px and return a data URL
const toDataUrl = file => new Promise((res, rej) => {
  const img = new Image();
  img.onload = () => {
    const s = Math.min(1, 500 / Math.max(img.width, img.height));
    const c = document.createElement('canvas');
    c.width = Math.round(img.width * s); c.height = Math.round(img.height * s);
    c.getContext('2d').drawImage(img, 0, 0, c.width, c.height);
    URL.revokeObjectURL(img.src);
    res(c.toDataURL('image/png'));
  };
  img.onerror = rej;
  img.src = URL.createObjectURL(file);
});

document.getElementById('settingsBtn').onclick = async () => {
  const st = await api(`${API}/settings`);
  // first time: borrow company details from the contract defaults
  if (!st.company_name) {
    const cd = await api('/api/m/rental/contracts/defaults').catch(() => ({}));
    st.company_name = cd.lessor_name || '';
    st.company_address = st.company_address || [cd.lessor_addr_no, cd.lessor_moo && `ม.${cd.lessor_moo}`, cd.lessor_road && `ถ.${cd.lessor_road}`,
      cd.lessor_subdistrict && `ต.${cd.lessor_subdistrict}`, cd.lessor_district && `อ.${cd.lessor_district}`, cd.lessor_province && `จ.${cd.lessor_province}`].filter(Boolean).join(' ');
    st.company_tax_id = st.company_tax_id || cd.lessor_reg_no || '';
    st.seller = st.seller || cd.lessor_rep_name || '';
  }
  for (const e of sform.elements) if (e.name) e.value = st[e.name] ?? '';
  imgs.logo = st.logo || ''; imgs.stamp = st.stamp || '';
  showImg('logo'); showImg('stamp');
  dlg.showModal();
};
sform.addEventListener('change', async e => {
  const k = e.target.dataset.img;
  if (!k || !e.target.files[0]) return;
  try { imgs[k] = await toDataUrl(e.target.files[0]); showImg(k); } catch { toast('อ่านไฟล์รูปไม่ได้', true); }
});
sform.addEventListener('click', e => {
  const k = e.target.dataset.clear;
  if (k) { imgs[k] = ''; showImg(k); }
});
dlg.addEventListener('close', async () => {
  if (dlg.returnValue !== 'ok') return;
  const body = { ...imgs };
  for (const e of sform.elements) if (e.name) body[e.name] = e.value.trim();
  try { await api(`${API}/settings`, { method: 'PUT', body }); toast('บันทึกการตั้งค่าแล้ว'); refresh(); }
  catch (err) { toast(err.message, true); }
});

refresh();
