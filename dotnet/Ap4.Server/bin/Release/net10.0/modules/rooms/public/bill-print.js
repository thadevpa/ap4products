// A4 invoice (ใบแจ้งหนี้) / receipt (ใบเสร็จรับเงิน) for room bills.
// Staff: ?ids=1,2&doc=inv|rc   Tenant (no login): ?t=<share token>   ?print=1 opens the print dialog.
import { bahtText, thaiDate, money2 } from '/thai.js';

const q = new URLSearchParams(location.search);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const MONTHS = ['มกราคม', 'กุมภาพันธ์', 'มีนาคม', 'เมษายน', 'พฤษภาคม', 'มิถุนายน', 'กรกฎาคม', 'สิงหาคม', 'กันยายน', 'ตุลาคม', 'พฤศจิกายน', 'ธันวาคม'];
const get = async url => { const r = await fetch(url, { headers: { 'x-app': '1' } }); const j = await r.json(); if (!r.ok) throw new Error(j.error || r.status); return j; };

// a subscriber's links look like /t/<code>/m/...: the data must come from the same business
const base = /^\/t\/[^/]+/.exec(location.pathname)?.[0] || '';
let bills, st;
try {
  if (q.get('t')) {
    const r = await get(`${base}/p/rooms/bills/${encodeURIComponent(q.get('t'))}`);
    bills = [r.bill]; st = r.settings;
  } else {
    [bills, st] = await Promise.all([get(`/api/m/rooms/bills?ids=${encodeURIComponent(q.get('ids') || '')}`), get('/api/m/rooms/settings')]);
  }
} catch (e) {
  document.getElementById('doc').innerHTML = `<p style="text-align:center;margin:60px">ไม่พบเอกสาร (${esc(e.message)})</p>`;
  throw e;
}
// which document: explicit ?doc=, otherwise receipt when paid
const kindOf = b => (q.get('doc') === 'inv' ? 'inv' : q.get('doc') === 'rc' ? (b.payment?.paid ? 'rc' : 'inv') : b.payment?.paid ? 'rc' : 'inv');

function page(b) {
  const kind = kindOf(b), p = b.payment || {};
  const title = kind === 'rc' ? 'ใบเสร็จรับเงิน' : 'ใบแจ้งหนี้';
  const no = kind === 'rc' ? b.receipt_no || b.doc_no : b.doc_no;
  const meta = [
    ['เลขที่', no],
    ['วันที่', thaiDate(kind === 'rc' ? p.date || b.issue_date : b.issue_date)],
    ...(kind === 'rc' ? [['อ้างอิงใบแจ้งหนี้', b.doc_no]] : [['ครบกำหนดชำระ', thaiDate(b.due_date)]]),
    ['ประจำเดือน', `${MONTHS[b.month - 1]} ${b.year + 543}`],
    ['ห้อง', b.room_label],
  ];
  const rows = b.items.map((it, i) => `<tr><td class="c">${i + 1}</td><td class="desc">${esc(it.description)}</td>
    <td class="n">${Number(it.qty).toLocaleString('en-US', { maximumFractionDigits: 2 })}</td><td class="n">${money2(it.unit_price)}</td>
    <td class="n">${money2(Math.round(it.qty * it.unit_price * 100) / 100)}</td></tr>`).join('');
  const box = on => `<span class="${on ? 'on' : ''}">${on ? '☑' : '☐'}</span>`;
  const pay = kind === 'rc'
    ? `<div class="pay">ชำระโดย ${['เงินสด', 'โอนเงิน', 'เช็ค', 'บัตรเครดิต'].map(m => `${box(p.method === m)} ${m}`).join('&nbsp;&nbsp;')}
        &nbsp; ธนาคาร <span class="u" style="min-width:34mm">${esc(p.bank)}</span> เลขที่ <span class="u" style="min-width:24mm">${esc(p.ref)}</span>
        วันที่ <span class="u" style="min-width:22mm">${thaiDate(p.date)}</span> จำนวนเงิน <span class="u" style="min-width:22mm">${p.amount === '' || p.amount == null ? '' : money2(p.amount)}</span></div>`
    : (st.pay_bank || st.pay_account_no
      ? `<div class="pay" style="border:1px solid #000;padding:6px 10px;display:inline-block">กรุณาชำระภายในวันที่ <b>${thaiDate(b.due_date)}</b> โดยโอนเข้าบัญชี
          ${esc(st.pay_bank || '')} เลขที่ <b>${esc(st.pay_account_no || '')}</b>${st.pay_account_name ? ` ชื่อบัญชี ${esc(st.pay_account_name)}` : ''}</div>`
      : `<div class="pay">กรุณาชำระภายในวันที่ <b>${thaiDate(b.due_date)}</b></div>`);
  return `<section class="page">
    ${b.status === 'void' ? '<div class="void-mark">ยกเลิก</div>' : ''}
    <div class="head">
      <div><img class="logo" src="${st.logo || 'logo.jpg'}" alt="">
        <p class="company"><b>${esc(st.company_name)}</b><br>${esc(st.company_address)}${st.company_phone ? `<br>โทร ${esc(st.company_phone)}` : ''}
        ${st.company_tax_id ? `<br>เลขประจำตัวผู้เสียภาษี ${esc(st.company_tax_id)}${st.company_branch ? ` (${esc(st.company_branch)})` : ''}` : ''}</p></div>
      <div><h1 class="doc-title">${title}</h1><div class="meta">${meta.map(([k, v]) => `<span>${k}</span><span>${esc(v)}</span>`).join('')}</div></div>
    </div>
    <div class="block"><b>${kind === 'rc' ? 'ได้รับเงินจาก' : 'เรียน'}</b><br>${esc(b.customer_name)}
      ${b.customer_address ? `<br>${esc(b.customer_address)}` : ''}${b.customer_tax_id ? `<br>เลขประจำตัว ${esc(b.customer_tax_id)}` : ''}${b.customer_phone ? `<br>โทร ${esc(b.customer_phone)}` : ''}</div>
    <table class="items"><thead><tr><th style="width:10mm">#</th><th>รายละเอียด</th><th style="width:20mm">จำนวน</th><th style="width:26mm">ราคาต่อหน่วย</th><th style="width:28mm">ยอดรวม</th></tr></thead>
      <tbody>${rows}</tbody></table>
    <div class="sum"><div class="words">(${bahtText(b.total)})</div><table><tr><td><b>รวมทั้งสิ้น</b></td><td class="n"><b>${money2(b.total)} บาท</b></td></tr></table></div>
    ${b.note ? `<div class="note">หมายเหตุ: ${esc(b.note)}</div>` : ''}
    <div class="grow"></div>
    ${pay}
    <div class="signs">
      <div class="side"><div class="lines"><div>${kind === 'rc' ? 'ผู้ชำระเงิน' : 'ผู้เช่า'}</div><div>วันที่</div></div></div>
      <div class="side" style="text-align:center">${st.stamp ? `<img class="stamp" src="${st.stamp}" alt="">` : ''}
        <div class="lines" style="${st.stamp ? 'margin-top:2mm' : ''}"><div>${kind === 'rc' ? 'ผู้รับเงิน' : 'ผู้ออกเอกสาร'}${st.seller ? `<br>(${esc(st.seller)})` : ''}</div><div>วันที่</div></div></div>
    </div>
  </section>`;
}

document.getElementById('doc').innerHTML = bills.map(page).join('');
if (bills.length === 1) {
  const b = bills[0];
  document.title = [st.company_name, kindOf(b) === 'rc' ? b.receipt_no || b.doc_no : b.doc_no, b.customer_name].filter(Boolean).join('_');
}
if (q.get('print') === '1') setTimeout(() => print(), 400);
