import { mountShell, api, esc, toast } from '/shell.js';
import { bahtText, money, num } from './contract-fields.js';
import { splitVat, docTitle } from './vat.js';
import { lineBadge, showLinkCode } from '/line-link.js';

const API = '/api/m/rental/receipts';
await mountShell({ title: 'ใบเสร็จ' });
const id = Number(new URLSearchParams(location.search).get('id'));
const form = document.getElementById('form');
const $ = s => document.getElementById(s);
let rec = await api(`${API}/${id}`);
let payAmountTouched = false;

const r2 = n => Math.round(n * 100) / 100;
function itemRow(it = { description: '', qty: 1, unit_price: '' }) {
  const tr = document.createElement('tr');
  tr.innerHTML = `<td class="idx"></td>
    <td><textarea class="d">${esc(it.description)}</textarea></td>
    <td><input class="q" inputmode="decimal" value="${esc(it.qty)}"></td>
    <td><input class="p" inputmode="decimal" value="${esc(money(it.unit_price))}"></td>
    <td class="num amt"></td>
    <td><button type="button" class="icon-btn" title="ลบรายการ">✕</button></td>`;
  tr.querySelector('button').onclick = () => { tr.remove(); recalc(); };
  return tr;
}
const items = () => [...$('items').rows].map(tr => ({
  description: tr.querySelector('.d').value, qty: num(tr.querySelector('.q').value) || 0, unit_price: num(tr.querySelector('.p').value) || 0,
}));
function recalc() {
  let sum = 0;
  [...$('items').rows].forEach((tr, i) => {
    tr.querySelector('.idx').textContent = i + 1;
    const a = r2((num(tr.querySelector('.q').value) || 0) * (num(tr.querySelector('.p').value) || 0));
    tr.querySelector('.amt').textContent = money(a.toFixed(2));
    sum += a;
  });
  const vs = splitVat(r2(sum), $('vatMode').value), m2 = n => n.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  sum = vs.total;
  $('vatLines').hidden = !$('vatMode').value;
  $('vatLines').textContent = `ก่อน VAT ${m2(vs.base)} · VAT 7% ${m2(vs.vat)}`;
  vatHint();
  $('total').textContent = Number(sum).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  $('words').textContent = sum ? `(${bahtText(sum)})` : '';
  if (!payAmountTouched) $('pay_amount').value = money(sum);
}

// what is still missing for a full tax invoice
function vatHint() {
  const on = !!$('vatMode').value, msg = [];
  if (on && !$('paid').checked) msg.push('ตอนนี้พิมพ์เป็น "ใบแจ้งหนี้" จะเป็น "ใบกำกับภาษี/ใบเสร็จรับเงิน" เมื่อติ๊กรับเงินแล้ว');
  if (on && $('paid').checked) msg.push(`วันที่บนใบกำกับภาษีใช้วันที่รับเงิน ${$('pay_date').value ? '' : '(ยังไม่ได้กรอก จึงใช้วันที่ของเอกสาร)'}`);
  if (on && !(form.elements.customer_name.value.trim() && form.elements.customer_address.value.trim())) msg.push('⚠ ใบกำกับภาษีเต็มรูปต้องมีชื่อและที่อยู่ลูกค้า');
  $('vatWarn').hidden = !msg.length;
  $('vatWarn').innerHTML = msg.map(esc).join('<br>');
}
function fill() {
  document.title = `${rec.doc_no} · ใบเสร็จ`;
  $('title').textContent = `${docTitle(rec)} ${rec.doc_no}`;
  $('vatMode').value = rec.vat_mode || '';
  $('backLink').href = `receipts.html?y=${rec.year}&m=${rec.month}`;
  $('statusBadge').textContent = rec.status === 'void' ? 'ยกเลิก' : 'ออกแล้ว';
  $('statusBadge').className = 'badge' + (rec.status === 'void' ? ' void' : ' on');
  $('voidBtn').textContent = rec.status === 'void' ? 'นำกลับมาใช้' : 'ยกเลิกใบนี้';
  $('lineStatus').innerHTML = !rec.customer_id ? '' : rec.line_link ? lineBadge(rec.line_link) : '<button type="button" class="small" id="linkBtn">ผูก LINE</button>';
  $('lineBtn').hidden = !rec.line_link || rec.status === 'void';
  $('remindBtn').hidden = !rec.line_link || rec.status === 'void' || rec.payment?.paid || !(rec.due_date < new Date().toISOString().slice(0, 10));
  const lb = document.getElementById('linkBtn');
  if (lb) lb.onclick = async () => { await showLinkCode(rec.customer_id).catch(e => toast(e.message, true)); rec = await api(`${API}/${id}`); fill(); };
  for (const k of ['doc_no', 'issue_date', 'due_date', 'customer_name', 'customer_branch', 'customer_phone', 'customer_address', 'customer_tax_id', 'note'])
    form.elements[k].value = rec[k] ?? '';
  $('items').replaceChildren(...rec.items.map(itemRow));
  const p = rec.payment || {};
  $('paid').checked = !!p.paid;
  $('pay_method').value = p.method || ''; $('pay_bank').value = p.bank || ''; $('pay_ref').value = p.ref || ''; $('pay_date').value = p.date || '';
  $('pay_amount').value = money(p.amount);
  payAmountTouched = p.amount !== '' && p.amount != null && Math.abs(num(p.amount) - rec.total) > 0.005;
  recalc();
}

const body = extra => {
  const b = { items: items(), vat_mode: $('vatMode').value, ...extra };
  for (const k of ['doc_no', 'issue_date', 'due_date', 'customer_name', 'customer_branch', 'customer_phone', 'customer_address', 'customer_tax_id', 'note'])
    b[k] = form.elements[k].value;
  b.payment = { paid: $('paid').checked, method: $('pay_method').value, bank: $('pay_bank').value.trim(), ref: $('pay_ref').value.trim(),
    date: $('pay_date').value, amount: $('pay_amount').value.trim() };
  return b;
};
async function save(extra = {}) {
  try { rec = await api(`${API}/${id}`, { method: 'PUT', body: body(extra) }); fill(); toast('บันทึกแล้ว'); return true; }
  catch (e) { toast(e.message, true); return false; }
}

$('items').addEventListener('input', recalc);
$('vatMode').onchange = recalc;
['paid', 'pay_date'].forEach(k => $(k).addEventListener('change', vatHint));
['customer_name', 'customer_address'].forEach(k => form.elements[k].addEventListener('input', vatHint));
$('pay_amount').addEventListener('input', () => { payAmountTouched = true; });
$('addItem').onclick = () => { $('items').append(itemRow()); recalc(); };
form.addEventListener('submit', e => { e.preventDefault(); save(); });
$('pdfBtn').onclick = async () => { if (await save()) open(`receipt-print.html?ids=${id}&print=1`, '_blank'); };
async function sendLine(kind) {
  try {
    const r = await api(`${API}/line`, { method: 'POST', body: { ids: [id], kind } });
    if (r.failed) toast(r.results[0].error, true); else toast(kind === 'reminder' ? 'ส่งแจ้งเตือนค้างชำระแล้ว' : 'ส่งทางไลน์แล้ว');
  } catch (e) { toast(e.message, true); }
}
$('lineBtn').onclick = async () => { if (await save()) sendLine('receipt'); };
$('remindBtn').onclick = () => { if (confirm('ส่งข้อความแจ้งเตือนค้างชำระทางไลน์?')) sendLine('reminder'); };
$('shareBtn').onclick = async () => {
  try {
    const { url } = await api(`${API}/${id}/share`, { method: 'POST', body: {} });
    try { await navigator.clipboard.writeText(url); toast('คัดลอกลิงก์แล้ว'); } catch { prompt('ลิงก์สำหรับลูกค้า', url); }
  } catch (e) { toast(e.message, true); }
};
$('voidBtn').onclick = () => {
  if (rec.status !== 'void' && !confirm(`ยกเลิกใบเสร็จ ${rec.doc_no}? (เลขที่นี้จะไม่ถูกใช้ซ้ำ และสร้างใบใหม่ให้แถวนี้ได้)`)) return;
  save({ status: rec.status === 'void' ? 'issued' : 'void' });
};
$('delBtn').onclick = async () => {
  if (!confirm(`ลบใบเสร็จ ${rec.doc_no} ถาวร? ถ้าออกให้ลูกค้าไปแล้ว ควรใช้ "ยกเลิกใบนี้" แทน`)) return;
  try { await api(`${API}/${id}`, { method: 'DELETE' }); location.href = `receipts.html?y=${rec.year}&m=${rec.month}`; }
  catch (e) { toast(e.message, true); }
};
fill();
