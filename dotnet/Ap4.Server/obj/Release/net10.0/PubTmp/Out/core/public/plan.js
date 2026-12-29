// Shared by the subscription pages: price table, module picker, dates.
import { esc } from '/shell.js';

export const baht = n => Number(n || 0).toLocaleString('en-US', { minimumFractionDigits: Number.isInteger(Number(n)) ? 0 : 2, maximumFractionDigits: 2 });
export const day = s => { const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(s || ''); return m ? `${+m[3]}/${+m[2]}/${+m[1] + 543}` : ''; };
/** Date of a UTC timestamp from the database, in the time of this device. */
export const stamp = s => { const d = new Date(`${(s || '').replace(' ', 'T')}Z`); return isNaN(d) ? '' : `${d.getDate()}/${d.getMonth() + 1}/${d.getFullYear() + 543} ${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`; };
export const CYCLE = { month: 'รายเดือน', year: 'รายปี' };

/** q: { lines, amount, vat, total } */
export const quoteHtml = (q, cycle) => `<table class="quote">
  ${q.lines.map(l => `<tr><td>${esc(l.label)}</td><td>${baht(l.amount)}</td></tr>`).join('')}
  ${q.vat ? `<tr><td class="muted">มูลค่าก่อน VAT</td><td class="muted">${baht(q.amount)}</td></tr><tr><td class="muted">VAT 7%</td><td class="muted">${baht(q.vat)}</td></tr>` : ''}
  <tr class="total"><td>รวม${cycle === 'year' ? 'ต่อปี' : 'ต่อเดือน'}</td><td>${baht(q.total)} บาท</td></tr></table>`;

/** Checkboxes of modules; read them back with picked(). */
export const pickHtml = (modules, on = []) => modules.map(m => `<label class="check mod-pick"><input type="checkbox" value="${esc(m.id)}" ${on.includes(m.id) ? 'checked' : ''}>
  <span class="t">${esc(m.icon)} ${esc(m.name)}${m.description ? `<div class="muted">${esc(m.description)}</div>` : ''}</span>
  <span class="p">${m.monthly ? `${baht(m.monthly)} บาท/เดือน` : 'รวมในค่าบริการ'}</span></label>`).join('');
export const picked = el => [...el.querySelectorAll('input[type=checkbox]:checked')].map(i => i.value);

/** Shrink a picture so that it uploads quickly. Returns a JPEG data URL. */
export async function readPicture(file, max = 1600) {
  const url = URL.createObjectURL(file);
  try {
    const img = new Image();
    await new Promise((ok, no) => { img.onload = ok; img.onerror = () => no(new Error('เปิดไฟล์รูปไม่ได้')); img.src = url; });
    const k = Math.min(1, max / Math.max(img.naturalWidth, img.naturalHeight));
    const c = Object.assign(document.createElement('canvas'), { width: Math.round(img.naturalWidth * k), height: Math.round(img.naturalHeight * k) });
    const g = c.getContext('2d'); g.fillStyle = '#fff'; g.fillRect(0, 0, c.width, c.height); g.drawImage(img, 0, 0, c.width, c.height);
    return c.toDataURL('image/jpeg', 0.88);
  } finally { URL.revokeObjectURL(url); }
}
