import { mountShell, api, esc, toast } from '/shell.js';
import { splitVat } from './vat.js';
await mountShell({ title: 'ภาษีซื้อ-ภาษีขาย' });
const API = '/api/m/rental/vat', $ = id => document.getElementById(id);
const MONTHS = ['มกราคม', 'กุมภาพันธ์', 'มีนาคม', 'เมษายน', 'พฤษภาคม', 'มิถุนายน', 'กรกฎาคม', 'สิงหาคม', 'กันยายน', 'ตุลาคม', 'พฤศจิกายน', 'ธันวาคม'];
const money = n => Number(n || 0).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const thd = s => { const [y, m, d] = s.split('-'); return `${d}/${m}/${+y + 543}`; };
const num = s => Number(String(s).replace(/,/g, ''));
const LABEL = { sale: 'ภาษีขาย', purchase: 'ภาษีซื้อ' };

const q = new URLSearchParams(location.search), now = new Date();
let onlyVat = false;
let year = +q.get('y') || now.getFullYear(), month = +q.get('m') || now.getMonth() + 1, data;
const base = () => `${API}/month/${year}/${month}`;

$('selM').innerHTML = MONTHS.map((t, i) => `<option value="${i + 1}">${t}</option>`).join('');
function go(y, m) { if (m < 1) { y--; m = 12; } if (m > 12) { y++; m = 1; } year = y; month = m; load().catch(fail); }
const fail = err => toast(err.message, true);
$('prevM').onclick = () => go(year, month - 1);
$('nextM').onclick = () => go(year, month + 1);
$('selM').onchange = () => go(year, +$('selM').value);
$('selY').onchange = () => go(+$('selY').value, month);

let seq = 0;
async function load() {
  const my = ++seq, d = await api(base());
  if (my !== seq) return; // a newer month was chosen meanwhile
  data = d;
  history.replaceState(null, '', `?y=${year}&m=${month}`);
  const top = Math.max(now.getFullYear() + 1, year), low = Math.min(now.getFullYear() - 5, year);
  $('selY').innerHTML = Array.from({ length: top - low + 1 }, (_, i) => `<option value="${top - i}">${top - i + 543}</option>`).join('');
  $('selY').value = year; $('selM').value = month;
  $('sheetLink').href = `month.html?y=${year}&m=${month}`;
  render();
}

function render() {
  const s = data.summary, sent = !!data.sent_at, c = data.company;
  $('kOut').textContent = money(s.output_vat);
  $('kOutS').textContent = `ยอดขายที่เสียภาษี ${money(s.sales_taxable)}${s.sales_exempt ? ` · ยกเว้น ${money(s.sales_exempt)}` : ''}`;
  $('kIn').textContent = money(s.input_vat);
  $('kInS').textContent = `ยอดซื้อ ${money(s.purchases)}${s.unclaimed_vat ? ` · ไม่ใช้เครดิต ${money(s.unclaimed_vat)}` : ''}`;
  $('carry').value = money(s.carry_in); $('carry').disabled = sent;
  $('kCarryS').innerHTML = data.prev_credit !== s.carry_in && !sent
    ? `เดือนก่อนชำระเกิน ${money(data.prev_credit)} <button class="small no-print" id="useCarry">ใช้ยอดนี้</button>` : 'จากเดือนก่อน (ถ้าไม่ได้ขอคืน)';
  if ($('useCarry')) $('useCarry').onclick = () => saveCarry(data.prev_credit);
  const over = s.credit > 0;
  $('kNetL').textContent = over ? 'ภาษีที่ชำระเกิน (ยกไปเดือนหน้าหรือขอคืน)' : 'ภาษีที่ต้องชำระ';
  $('kNet').textContent = money(over ? s.credit : s.payable);
  $('kNet').className = `v ${over ? 'in' : 'pay'}`;

  $('sentBtn').textContent = sent ? 'เปิดแก้ไขอีกครั้ง' : 'ทำเครื่องหมายว่าส่งบัญชีแล้ว';
  $('sentNote').hidden = !sent;
  if (sent) $('sentNote').textContent = `✓ ส่งบัญชีแล้วเมื่อ ${thd(data.sent_at.slice(0, 10))} ${data.sent_at.slice(11)} โดย ${data.sent_by} · รายการถูกล็อกไว้`;
  const noInv = data.entries.filter(e => e.kind === 'sale' && e.source && !e.doc_no).length, part = data.entries.filter(e => e.kind === 'purchase' && e.vat && !e.claim).length;
  const notes = sent ? (data.changed_after_sent ? ['ตารางรายรับ-รายจ่ายถูกแก้หลังส่งบัญชี รายงานนี้ยังเป็นยอดเดิม กด "เปิดแก้ไขอีกครั้ง" เพื่ออัปเดต'] : [])
    : [...(noInv ? [`มีรายได้ ${noInv} แถวที่ยังไม่มีเลขที่ใบกำกับภาษี`] : []), ...(part ? [`มีรายจ่าย ${part} รายการที่กรอก VAT แล้วแต่ยังไม่ใช้เครดิตภาษีซื้อ`] : []),
      ...(!c.company_name || !c.company_tax_id ? ['ยังไม่ได้กรอกชื่อหรือเลขผู้เสียภาษีของกิจการ (ใบเสร็จ › ตั้งค่าหัวเอกสาร)'] : [])];
  $('notes').hidden = !notes.length;
  $('notes').innerHTML = notes.map(n => `<div>• ${esc(n)}</div>`).join('');
  $('printHead').innerHTML = `<b style="font-size:17px">รายงานภาษีซื้อ-ภาษีขาย เดือน${MONTHS[month - 1]} ${year + 543}</b><div>${esc(c.company_name)} · เลขประจำตัวผู้เสียภาษี ${esc(c.company_tax_id || '-')} · ${esc(c.company_branch)}</div><div>${esc(c.company_address)}</div>`;

  $('tables').innerHTML = ['sale', 'purchase'].map(kind => {
    const rows = data.entries.filter(e => e.kind === kind && !(kind === 'purchase' && onlyVat && !e.vat)), sum = k => rows.reduce((t, e) => t + e[k], 0);
    return `<div class="sec-head"><h2>รายงาน${LABEL[kind]}</h2><span class="muted">${rows.length} รายการ</span><span class="spacer"></span>
      ${sent ? '' : (kind === 'sale' ? `<label class="check no-print">รายได้ที่ไม่มีใบกำกับ <select id="incMode"><option value="incl">รวม VAT แล้ว</option><option value="excl">ยังไม่รวม VAT</option></select></label>` : `<label class="check no-print"><input type="checkbox" id="onlyVat" ${onlyVat ? 'checked' : ''}> เฉพาะที่มี VAT</label>`) + `<button class="no-print" data-new="${kind}" title="รายการที่ไม่ได้อยู่ในตารางรายเดือน">+ เพิ่มเอง</button>`}</div>
    <div class="card scroll"><table class="list"><thead><tr><th>#</th><th>วันที่</th><th>เลขที่ใบกำกับภาษี</th><th>${kind === 'sale' ? 'ผู้ซื้อ' : 'ผู้ขาย'}</th><th>รายการ</th><th class="n">ก่อน VAT</th><th class="n">VAT 7%</th><th class="n">รวม</th><th class="no-print"></th></tr></thead>
    <tbody>${rows.map((e, i) => `<tr><td>${i + 1}</td><td class="nw">${thd(e.doc_date)}</td><td>${esc(e.doc_no || '-')}</td>
      <td>${esc(e.party_name || '-')}<div class="muted" style="font-size:12px">${esc([e.party_tax_id, e.party_branch].filter(Boolean).join(' · '))}</div></td>
      <td style="min-width:150px">${esc(e.description)} ${e.mode === 'exempt' ? `<span class="badge">${kind === 'sale' ? 'ยกเว้น VAT' : 'ยังไม่กรอก VAT'}</span>` : kind === 'purchase' && !e.claim ? `<span class="badge">${e.doc_no && e.party_name && e.party_tax_id ? 'ไม่ใช้เครดิต' : 'ข้อมูลใบกำกับไม่ครบ'}</span>` : ''}${e.source ? '' : ' <span class="badge">เพิ่มเอง</span>'}
        ${e.warn ? `<div class="warn">⚠ ${esc(e.warn)}</div>` : ''}
        ${kind === 'sale' && !e.invoice && !e.doc_date.startsWith(`${year}-${String(month).padStart(2, '0')}`) ? '<div class="warn">⚠ วันที่เอกสารอยู่คนละเดือนกับเดือนภาษี</div>' : ''}</td>
      <td class="n">${money(e.base)}</td><td class="n">${money(e.vat)}</td><td class="n">${money(e.total)}</td>
      <td class="no-print">${sent || e.invoice ? '' : `<button class="small" data-edit="${e.id}">${kind === 'purchase' && e.source && !e.edited ? 'กรอก VAT' : 'แก้ไข'}</button>`}</td></tr>`).join('') || '<tr><td colspan="9" class="muted">ยังไม่มีรายการ</td></tr>'}</tbody>
    ${rows.length ? `<tfoot><tr><td colspan="5">รวม</td><td class="n">${money(sum('base'))}</td><td class="n">${money(sum('vat'))}</td><td class="n">${money(sum('total'))}</td><td class="no-print"></td></tr></tfoot>` : ''}</table></div>`;
  }).join('');
  if ($('incMode')) {
    $('incMode').value = data.income_mode;
    $('incMode').onchange = async e => { try { await api(`${API}/income-mode`, { method: 'PUT', body: { mode: e.target.value } }); } catch (err) { fail(err); } await load().catch(fail); };
  }
  if ($('onlyVat')) $('onlyVat').onchange = e => { onlyVat = e.target.checked; render(); };
}
$('tables').onclick = e => {
  const b = e.target.closest('button'); if (!b) return;
  if (b.dataset.new) openForm(b.dataset.new, {});
  else if (b.dataset.edit) { const x = data.entries.find(r => r.id === +b.dataset.edit); openForm(x.kind, x); }
};

async function saveCarry(v) { try { await api(`${base()}/carry`, { method: 'PUT', body: { carry_in: v } }); } catch (err) { fail(err); } await load().catch(fail); }
$('carry').onchange = () => saveCarry($('carry').value);
$('sentBtn').onclick = async () => {
  const on = !data.sent_at;
  if (!confirm(on ? 'ทำเครื่องหมายว่าส่งบัญชีแล้ว และล็อกรายการของเดือนนี้?' : 'เปิดให้แก้ไขเดือนนี้อีกครั้ง?')) return;
  try { await api(`${base()}/sent`, { method: 'PUT', body: { sent: on } }); await load(); } catch (err) { fail(err); }
};
$('xlsBtn').onclick = () => { location.href = `${base()}/excel`; };

// ---------- add / edit one line ----------
const f = $('form').elements;
let cur = null;
function openForm(kind, e) {
  cur = { kind, id: e.id, source: e.source };
  const sheetExp = kind === 'purchase' && !!e.source; // amount and "VAT included" come from the month sheet
  $('form').reset();
  $('fTitle').textContent = `${e.id ? 'แก้ไข' : 'เพิ่ม'}รายการ${LABEL[kind]}`;
  $('lParty').textContent = kind === 'sale' ? 'ชื่อผู้ซื้อ / ผู้รับบริการ' : 'ชื่อผู้ขาย / ผู้ให้บริการ';
  for (const k of ['doc_no', 'party_name', 'party_tax_id', 'party_branch', 'description']) f[k].value = e[k] || '';
  const isNow = year === now.getFullYear() && month === now.getMonth() + 1;
  f.doc_date.value = e.doc_date || `${year}-${String(month).padStart(2, '0')}-${String(isNow ? now.getDate() : 1).padStart(2, '0')}`;
  f.mode.value = sheetExp ? 'incl' : e.mode || 'incl';
  const amount = e.id ? (e.mode === 'incl' ? e.total : e.base) : '';
  f.amount.readOnly = !!e.source; $('modeBox').hidden = sheetExp;
  $('lAmount').textContent = sheetExp ? 'ยอดเงินรวม VAT (จากตาราง)' : e.source ? 'จำนวนเงิน (จากตาราง)' : 'จำนวนเงิน';
  $('lVat').textContent = kind === 'purchase' ? 'จำนวน VAT (บาท)' : 'VAT ตามใบกำกับ (กรอกเมื่อเศษสตางค์ไม่ตรง)';
  $('vat7').hidden = kind === 'sale';
  f.amount.value = amount ? money(amount) : '';
  if (kind === 'purchase' ? e.vat : e.id && split(amount, e.mode)[1] !== e.vat) f.vat.value = money(e.vat);
  f.claim.checked = !e.edited || !!e.claim || !(e.doc_no && e.party_name && e.party_tax_id);
  $('fDel').hidden = !e.id || (!!e.source && !e.edited);
  $('fDel').textContent = e.source ? 'ล้างข้อมูลที่กรอก' : 'ลบ';
  // names used before this month's page fill in the tax id and branch
  $('parties').innerHTML = [...new Set(data.entries.filter(x => x.kind === kind && x.party_name).map(x => x.party_name))].map(n => `<option value="${esc(n)}">`).join('');
  calc();
  $('dlg').showModal();
}
// preview only: the server does the real calculation
const split = (amount, mode) => { const s = splitVat(num(amount), mode); return [s.base, s.vat, s.total]; };
function calc() {
  const ex = f.mode.value === 'exempt';
  f.vat.disabled = ex; if (ex) f.vat.value = '';
  $('claimBox').hidden = cur.kind === 'sale' || ex;
  let [b, v, t] = split(f.amount.value || 0, f.mode.value);
  if (cur.kind === 'purchase' && !ex && f.vat.value.trim() === '') { b = t = num(f.amount.value || 0); v = 0; } // nothing typed: no VAT
  else if (f.vat.value.trim() !== '') { v = num(f.vat.value); if (f.mode.value === 'incl') b = t - v; else t = b + v; }
  for (const [id, n] of [['cBase', b], ['cVat', v], ['cTotal', t]]) $(id).textContent = isNaN(n) ? '-' : money(n);
}
['amount', 'mode', 'vat'].forEach(k => f[k].addEventListener('input', calc));
f.party_name.addEventListener('change', () => {
  const p = data.entries.find(x => x.kind === cur.kind && x.party_name === f.party_name.value);
  if (p) { f.party_tax_id.value ||= p.party_tax_id; f.party_branch.value ||= p.party_branch; }
});
$('vat7').onclick = () => { f.vat.value = money(split(f.amount.value || 0, f.mode.value)[1]); calc(); };
$('fCancel').onclick = () => $('dlg').close();
$('form').onsubmit = async e => {
  e.preventDefault();
  if ($('fSave').disabled) return;
  $('fSave').disabled = true;
  const body = { kind: cur.kind, claim: f.claim.checked };
  for (const k of ['doc_date', 'doc_no', 'party_name', 'party_tax_id', 'party_branch', 'description', 'amount', 'mode', 'vat']) body[k] = f[k].value;
  if (cur.kind === 'purchase' && !body.vat.trim()) body.vat = '0';
  try {
    await api(cur.id ? `${API}/entries/${cur.id}` : `${base()}/entries`, { method: cur.id ? 'PUT' : 'POST', body });
    $('dlg').close(); toast('บันทึกแล้ว'); await load();
  } catch (err) { fail(err); } finally { $('fSave').disabled = false; }
};
$('fDel').onclick = async () => {
  if (!confirm(cur.source ? 'ล้าง VAT และข้อมูลใบกำกับที่กรอกไว้? (ยอดในตารางไม่เปลี่ยน)' : 'ลบรายการนี้ออกจากรายงานภาษี?')) return;
  try { await api(`${API}/entries/${cur.id}`, { method: 'DELETE' }); $('dlg').close(); await load(); } catch (err) { fail(err); }
};

await load().catch(fail);
