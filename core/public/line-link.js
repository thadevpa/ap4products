// Shared LINE helpers for pages: link-code dialog and a small status badge.
import { api, esc, toast } from '/shell.js';

export const lineBadge = link => (link
  ? `<span class="badge on" title="ผูกไลน์แล้ว${link.display_name ? `: ${esc(link.display_name)}` : ''}">LINE ✓${link.display_name ? ` ${esc(link.display_name)}` : ''}</span>`
  : '<span class="badge" title="ยังไม่ผูกไลน์">ยังไม่ผูก LINE</span>');

let dlg;
function ensureDialog() {
  if (dlg) return dlg;
  dlg = document.createElement('dialog');
  dlg.innerHTML = `<div style="width:min(460px,80vw)">
    <h2 style="margin-top:0">ผูกไลน์ให้ลูกค้า</h2>
    <div id="llBody"></div>
    <div class="actions"><button type="button" id="llCopy">คัดลอกข้อความส่งลูกค้า</button><button type="button" class="primary" id="llClose">ปิด</button></div>
  </div>`;
  document.body.append(dlg);
  dlg.querySelector('#llClose').onclick = () => dlg.close();
  return dlg;
}

/** Create a one-time code for the customer and show instructions to pass on. Resolves when the dialog closes. */
export async function showLinkCode(customerId) {
  const r = await api(`/api/line/customers/${customerId}/link-code`, { method: 'POST', body: {} });
  const d = ensureDialog();
  const exp = new Date(r.expires_at).toLocaleDateString('th-TH', { day: 'numeric', month: 'short', year: 'numeric' });
  const friend = r.add_friend_url || '(ยังไม่ได้ตั้งค่าบอท)';
  const msg = `คุณ${r.customer}\nรับใบแจ้งหนี้/ใบเสร็จทางไลน์:\n1) เพิ่มเพื่อน ${r.bot_name ? `"${r.bot_name}" ` : ''}${friend}\n2) พิมพ์รหัส ${r.code} ส่งในแชท\n(รหัสใช้ได้ถึง ${exp})`;
  d.querySelector('#llBody').innerHTML = `
    <p>ลูกค้า: <b>${esc(r.customer)}</b></p>
    <p style="font-size:34px;font-weight:700;letter-spacing:6px;text-align:center;margin:10px 0">${esc(r.code)}</p>
    <ol style="padding-left:20px;line-height:1.7">
      <li>ให้ลูกค้าเพิ่มเพื่อนบอท ${r.add_friend_url ? `<a href="${esc(r.add_friend_url)}" target="_blank">${esc(r.bot_basic_id || r.add_friend_url)}</a>` : '<span class="muted">(ตั้งค่า LINE ก่อน)</span>'}</li>
      <li>ลูกค้าพิมพ์รหัส <b>${esc(r.code)}</b> ส่งในแชทของบอท</li>
      <li>บอทตอบกลับว่าผูกบัญชีแล้ว · กดรีเฟรชหน้านี้เพื่อดูสถานะ</li>
    </ol>
    <p class="muted" style="font-size:12px">รหัสใช้ได้ 1 ครั้ง ถึง ${esc(exp)} · สร้างรหัสใหม่ รหัสเก่าจะใช้ไม่ได้</p>`;
  d.querySelector('#llCopy').onclick = async () => {
    try { await navigator.clipboard.writeText(msg); toast('คัดลอกแล้ว'); } catch { prompt('คัดลอกข้อความนี้', msg); }
  };
  d.showModal();
  return new Promise(res => d.addEventListener('close', res, { once: true }));
}
