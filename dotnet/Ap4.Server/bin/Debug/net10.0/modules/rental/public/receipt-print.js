import { api, esc } from '/shell.js';
import { bahtText } from './contract-fields.js';
import { isTaxInvoice, docTitle } from './vat.js';

const q = new URLSearchParams(location.search);
// ?t=<token>: public share link sent by LINE (no login); ?ids=1,2,3: staff view
const token = q.get('t');
// a subscriber's links look like /t/<code>/m/...: the data must come from the same business
const base = /^\/t\/[^/]+/.exec(location.pathname)?.[0] || '';
let ids = (q.get('ids') || '').split(',').map(Number).filter(Boolean);
let list, st;
if (token) {
  const res = await fetch(`${base}/p/rental/receipts/${encodeURIComponent(token)}`);
  const data = await res.json().catch(() => ({}));
  if (!res.ok) { document.getElementById('doc').innerHTML = `<p style="padding:20px">${esc(data.error || 'ไม่พบเอกสาร')}</p>`; throw new Error('not found'); }
  list = [data.receipt]; st = data.settings; ids = [data.receipt.id];
  document.querySelector('.toolbar .hint').textContent = 'กดปุ่มเพื่อบันทึกเป็น PDF หรือพิมพ์ · บนมือถือเลือก "บันทึกเป็น PDF" ในหน้าต่างพิมพ์';
} else {
  [list, st] = await Promise.all([api(`/api/m/rental/receipts?ids=${ids.join(',')}`), api('/api/m/rental/receipts/settings')]);
}

const m2 = n => Number(n || 0).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const qty = n => Number(n || 0).toLocaleString('en-US', { maximumFractionDigits: 2 });
const dmy = s => { const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s || ''); return m ? `${m[3]}/${m[2]}/${m[1]}` : ''; };
const U = (v, w) => `<span class="u" style="min-width:${w}mm">${esc(v)}</span>`;
const METHODS = ['เงินสด', 'เช็ค', 'โอนเงิน', 'บัตรเครดิต'];

function page(r, copy = '') {
  const p = r.payment || {};
  const paid = !!p.paid, tax = isTaxInvoice(r);
  const branch = b => (b ? `(${esc(b)})` : '');
  return `<section class="page">
  ${r.status === 'void' ? '<div class="void-mark">ยกเลิก</div>' : ''}
  <div class="head">
    <div>
      <img class="logo" src="${st.logo || 'logo.jpg'}" alt="">
      <p class="company"><b>${esc(st.company_name)}</b> ${branch(st.company_branch)}<br>${esc(st.company_address)}</p>
      ${st.company_tax_id ? `<p class="company">เลขประจำตัวผู้เสียภาษี ${esc(st.company_tax_id)}</p>` : ''}
      ${st.company_phone ? `<p class="block" style="margin-bottom:0">เบอร์มือถือ ${esc(st.company_phone)}</p>` : ''}
      <div class="block">ลูกค้า<br><b>${esc(r.customer_name)}</b>
        ${r.customer_address ? `<br>${esc(r.customer_address)}` : ''}
        ${r.customer_tax_id ? `<br>เลขประจำตัวผู้เสียภาษี ${esc(r.customer_tax_id)}` : ''}
        ${r.customer_phone ? `<br>โทร ${esc(r.customer_phone)}` : ''}
        ${r.customer_branch ? `<br><br>${branch(r.customer_branch)}` : ''}</div>
    </div>
    <div style="min-width:78mm">
      <p class="doc-title">${docTitle(r)}</p>
      ${tax ? `<p class="set">${copy || 'ต้นฉบับ'} (เอกสารออกเป็นชุด)</p>` : ''}
      <div class="meta">
        <span>เลขที่</span><span>${esc(r.doc_no)}</span>
        <span>วันที่</span><span>${dmy(tax ? p.date || r.issue_date : r.issue_date)}</span>
        ${tax ? '' : `<span>ครบกำหนด</span><span>${dmy(r.due_date)}</span>`}
        ${st.seller ? `<span>ผู้ขาย</span><span>${esc(st.seller)}</span>` : ''}
      </div>
    </div>
  </div>
  <table class="items">
    <thead><tr><th style="width:10mm">#</th><th>รายละเอียด</th><th style="width:22mm">จำนวน</th><th style="width:30mm">ราคาต่อหน่วย</th><th style="width:30mm;text-align:right">ยอดรวม</th></tr></thead>
    <tbody>${r.items.map((it, i) => `<tr><td class="c">${i + 1}</td><td class="desc">${esc(it.description)}</td>
      <td class="c">${qty(it.qty)}</td><td class="n">${m2(it.unit_price)}</td><td class="n">${m2(Math.round(it.qty * it.unit_price * 100) / 100)}</td></tr>`).join('')}</tbody>
  </table>
  <div class="sum">
    <div class="words">(${esc(bahtText(r.total))})</div>
    <table><tr><td style="text-align:right">${r.vat_mode ? 'มูลค่าก่อนภาษีมูลค่าเพิ่ม' : 'รวมเป็นเงิน'}</td><td class="n">${m2(r.total - (r.vat || 0))}</td><td>บาท</td></tr>
      ${r.vat_mode ? `<tr><td style="text-align:right">ภาษีมูลค่าเพิ่ม 7%</td><td class="n">${m2(r.vat)}</td><td>บาท</td></tr>` : ''}
      <tr><td style="text-align:right">จำนวนเงินรวมทั้งสิ้น</td><td class="n">${m2(r.total)}</td><td>บาท</td></tr></table>
  </div>
  ${r.vat_mode === 'incl' ? '<div style="font-size:12px;margin-top:4px">ราคาต่อหน่วยและยอดรวมในตารางรวมภาษีมูลค่าเพิ่มแล้ว</div>' : ''}
  ${r.note ? `<div class="note"><b>หมายเหตุ</b><br>${esc(r.note)}</div>` : ''}
  <div class="grow"></div>
  <div class="pay">
    <div>การชำระเงินจะสมบูรณ์เมื่อบริษัทได้รับเงินเรียบร้อยแล้ว &nbsp;${METHODS.map(m => `<span class="${paid && p.method === m ? 'on' : ''}">${m}</span>`).join(' / ')}</div>
    <div style="margin-top:6px;white-space:nowrap">ธนาคาร ${U(paid ? p.bank : '', 40)} เลขที่ ${U(paid ? p.ref : '', 26)} วันที่ ${U(paid ? dmy(p.date) : '', 24)} จำนวนเงิน ${U(paid && p.amount !== '' ? m2(p.amount) : '', 26)}</div>
  </div>
  <div class="signs">
    <div class="side">ในนาม ${esc(r.customer_name)}<div class="lines"><div>ผู้จ่ายเงิน</div><div>วันที่</div></div></div>
    <div>${st.stamp ? `<img class="stamp" src="${st.stamp}" alt="">` : ''}</div>
    <div class="side" style="text-align:right">ในนาม ${esc(st.company_name)}<div class="lines"><div>ผู้รับเงิน</div><div>วันที่</div></div></div>
  </div>
</section>`;
}

const order = new Map(ids.map((x, i) => [x, i]));
list.sort((a, b) => order.get(a.id) - order.get(b.id));
// staff print the customer's original and the copy the seller must keep; the customer's link shows the original only
const copyBox = document.getElementById('copyBox'), copyOn = document.getElementById('copy');
copyBox.hidden = !!token || !list.some(isTaxInvoice);
function draw() {
  document.getElementById('doc').innerHTML = list.map(r => page(r) + (isTaxInvoice(r) && !copyBox.hidden && copyOn.checked ? page(r, 'สำเนา') : '')).join('') || '<p style="padding:20px">ไม่พบใบเสร็จ</p>';
}
copyOn.onchange = draw;
draw();
const short = token ? [] : list.filter(r => isTaxInvoice(r) && !(r.customer_name?.trim() && r.customer_address?.trim()));
if (short.length) document.getElementById('warn').textContent = `⚠ ใบกำกับภาษีขาดชื่อหรือที่อยู่ลูกค้า: ${short.map(r => r.doc_no).slice(0, 5).join(', ')}${short.length > 5 ? ` และอีก ${short.length - 5} ใบ` : ''}`;
document.title = list.length === 1 ? `${st.company_name || ''}_${list[0].doc_no}_${list[0].customer_name}` : `ใบเสร็จ ${list.length} ใบ`;
if (q.get('print') === '1' && list.length) setTimeout(() => print(), 300);
