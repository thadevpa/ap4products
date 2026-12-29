// Shared by the room contract pages: status names, term math, and how a contract's balance is shown.
import { money, thaiDate } from '/thai.js';

export const STATUS = { draft: 'ร่าง', active: 'มีผล', closed: 'สิ้นสุด' };
export const unitOf = rentType => (rentType === 'รายวัน' ? 'วัน' : 'เดือน');

const parse = s => { const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s || ''); return m ? [+m[1], +m[2], +m[3]] : null; };
const iso = d => d.toISOString().slice(0, 10);
export const addDays = (s, n) => { const p = parse(s); return p ? iso(new Date(Date.UTC(p[0], p[1] - 1, p[2] + n))) : ''; };
// last day of a period of `term` months/days from start (same rule as the server)
export function periodEnd(start, term, rentType) {
  const p = parse(start), t = Math.floor(Number(term));
  if (!p || !(t >= 1)) return '';
  if (rentType === 'รายวัน') return addDays(start, t - 1);
  const y = p[0] + Math.floor((p[1] - 1 + t) / 12), m = (p[1] - 1 + t) % 12;
  const dim = new Date(Date.UTC(y, m + 1, 0)).getUTCDate();
  // the day before the same date `term` months later; when that month is too short (31 Jan + 1), its last day
  return p[2] > dim ? iso(new Date(Date.UTC(y, m, dim))) : addDays(iso(new Date(Date.UTC(y, m, p[2]))), -1);
}

// money owed on the room's invoices since the contract started
export function balanceHtml(b) {
  if (!b) return '';
  if (b.missing) return `<span class="muted" style="font-size:12px">กรอก${b.missing}ก่อน</span>`;
  const out = [];
  if (b.overdue > 0) out.push(`<span class="badge late">ค้างชำระ ${money(b.overdue)} บาท</span> <span class="muted" style="font-size:12px">เลยกำหนด ${b.overdue_days} วัน</span>`);
  if (b.unpaid > b.overdue) out.push(`<span class="badge wait">รอชำระ ${money(b.unpaid - b.overdue)} บาท</span>`);
  if (b.unbilled_months?.length) out.push(`<span class="muted" style="font-size:12px">ยังไม่ออกบิล ${b.unbilled_months.length} เดือน</span>`);
  if (!out.length) out.push(b.started ? '<span class="badge on">ไม่มีค้าง</span>' : '<span class="muted" style="font-size:12px">ยังไม่ถึงวันเริ่มเช่า</span>');
  return out.join('<br>');
}

// where the lease stands: days left, ending soon, ended
export function termHtml(b) {
  if (!b || b.missing) return '';
  const renew = b.periods > 1 ? ` <span class="muted" style="font-size:12px">(ต่อ ${b.periods - 1} ครั้ง)</span>` : '';
  if (b.ended) return `<span class="badge late">ครบสัญญาแล้ว</span> ${thaiDate(b.last_date)}${renew}`;
  if (b.expiring) return `<span class="badge wait">ใกล้ครบ เหลือ ${b.days_left} วัน</span> ${thaiDate(b.last_date)}${renew}`;
  return `ถึง ${thaiDate(b.last_date)} <span class="muted" style="font-size:12px">เหลือ ${b.days_left} วัน</span>${renew}`;
}
