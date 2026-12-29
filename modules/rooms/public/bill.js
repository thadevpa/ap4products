import { mountShell, api, esc, toast } from '/shell.js';
import { lineBadge, showLinkCode } from '/line-link.js';
import { bahtText, money2, todayISO } from '/thai.js';

await mountShell({ title: 'ใบแจ้งหนี้ห้องเช่า' });
const id = Number(new URLSearchParams(location.search).get('id'));
const API = `/api/m/rooms/bills/${id}`;
const $ = i => document.getElementById(i);
const form = $('form');
let doc;

const itemRow = (it = { description: '', qty: 1, unit_price: 0 }) => {
  const tr = document.createElement('tr');
  tr.innerHTML = `<td class="idx"></td><td><textarea rows="1">${esc(it.description)}</textarea></td>
    <td><input class="q" inputmode="decimal" value="${it.qty}"></td><td><input class="p" inputmode="decimal" value="${it.unit_price}"></td>
    <td class="num sum"></td><td><button type="button" class="small">✕</button></td>`;
  tr.querySelector('button').onclick = () => { tr.remove(); recalc(); };
  $('items').append(tr);
};
const items = () => [...$('items').children].map(tr => ({ description: tr.querySelector('textarea').value,
  qty: Number(tr.querySelector('.q').value.replace(/,/g, '')) || 0, unit_price: Number(tr.querySelector('.p').value.replace(/,/g, '')) || 0 }));
function recalc() {
  let t = 0;
  [...$('items').children].forEach((tr, i) => {
    tr.querySelector('.idx').textContent = i + 1;
    const it = items()[i], s = Math.round(it.qty * it.unit_price * 100) / 100; t += s;
    tr.querySelector('.sum').textContent = money2(s);
  });
  $('total').textContent = money2(t); $('words').textContent = `(${bahtText(Math.round(t * 100) / 100)})`;
  return t;
}
$('items').addEventListener('input', recalc);
$('addItem').onclick = () => { itemRow(); recalc(); };
$('paid').onchange = () => { if ($('paid').checked) { if (!$('pdate').value) $('pdate').value = todayISO(); if (!$('pamount').value) $('pamount').value = recalc().toFixed(2); } };

function fill(d) {
  doc = d;
  for (const el of form.elements) if (el.name && el.name in d) el.value = d[el.name] ?? '';
  $('items').innerHTML = ''; d.items.forEach(itemRow); recalc();
  const p = d.payment || {};
  $('paid').checked = !!p.paid; $('method').value = p.method || ''; $('bank').value = p.bank || ''; $('ref').value = p.ref || '';
  $('pdate').value = p.date || ''; $('pamount').value = p.amount ?? '';
  const late = !p.paid && d.status === 'issued' && d.due_date && d.due_date < todayISO();
  $('title').textContent = `${p.paid ? 'ใบเสร็จรับเงิน' : 'ใบแจ้งหนี้'} ${d.doc_no}`;
  $('statusBadge').innerHTML = d.status === 'void' ? '<span class="badge void">ยกเลิก</span>' : p.paid ? '<span class="badge on">ชำระแล้ว</span>' : late ? '<span class="badge late">ค้างชำระ</span>' : '<span class="badge wait">รอชำระ</span>';
  $('lineStatus').innerHTML = !d.customer_id ? '' : d.line_link ? lineBadge(d.line_link) : '<button type="button" class="small" id="linkBtn">ผูก LINE</button>';
  if ($('linkBtn')) $('linkBtn').onclick = async () => { await showLinkCode(d.customer_id); fill(await api(API)); };
  $('sendLine').hidden = !d.line_link || d.status === 'void';
  $('remind').hidden = !d.line_link || !late;
  $('printRc').hidden = !p.paid;
  $('voidBtn').textContent = d.status === 'void' ? 'นำกลับมาใช้' : 'ยกเลิกใบนี้';
  $('backLink').href = `bills.html?y=${d.year}&m=${d.month}`;
  document.title = `${d.doc_no} · ห้องเช่า`;
}
async function save(extra = {}) {
  const body = { ...Object.fromEntries(new FormData(form)), items: items(), ...extra,
    payment: { paid: $('paid').checked, method: $('method').value, bank: $('bank').value, ref: $('ref').value, date: $('pdate').value, amount: $('pamount').value } };
  try { fill(await api(API, { method: 'PUT', body })); toast('บันทึกแล้ว'); return true; } catch (e) { toast(e.message, true); return false; }
}
form.onsubmit = e => { e.preventDefault(); save(); };
$('printInv').onclick = async () => { if (await save()) open(`bill-print.html?ids=${id}&doc=inv&print=1`); };
$('printRc').onclick = async () => { if (await save()) open(`bill-print.html?ids=${id}&doc=rc&print=1`); };
const line = async kind => {
  try { const r = await api('/api/m/rooms/bills/line', { method: 'POST', body: { ids: [id], kind } });
    if (r.failed) toast(r.results[0].error, true); else { toast(kind === 'reminder' ? 'ส่งแจ้งเตือนแล้ว' : 'ส่งทางไลน์แล้ว'); fill(await api(API)); } }
  catch (e) { toast(e.message, true); }
};
$('sendLine').onclick = async () => { if (await save()) line('doc'); };
$('remind').onclick = () => line('reminder');
$('copyLink').onclick = async () => {
  try { const { url } = await api(`/api/m/rooms/bills/${id}/share`, { method: 'POST', body: {} }); await navigator.clipboard.writeText(url); toast('คัดลอกลิงก์แล้ว'); }
  catch (e) { toast(e.message, true); }
};
$('voidBtn').onclick = () => save({ status: doc.status === 'void' ? 'issued' : 'void' });
$('delBtn').onclick = async () => {
  if (!confirm(`ลบ ${doc.doc_no} ถาวร? (แนะนำ "ยกเลิกใบนี้" แทน เพื่อเก็บประวัติเลขที่)`)) return;
  await api(API, { method: 'DELETE' }); location.href = `bills.html?y=${doc.year}&m=${doc.month}`;
};
fill(await api(API));
