export const MONTHS = ['มค', 'กพ', 'มีค', 'เมย', 'พค', 'มิย', 'กค', 'สค', 'กย', 'ตค', 'พย', 'ธค'];
export const MONTHS_FULL = ['มกราคม', 'กุมภาพันธ์', 'มีนาคม', 'เมษายน', 'พฤษภาคม', 'มิถุนายน', 'กรกฎาคม', 'สิงหาคม', 'กันยายน', 'ตุลาคม', 'พฤศจิกายน', 'ธันวาคม'];
export const WEEKDAYS = ['อา', 'จ', 'อ', 'พ', 'พฤ', 'ศ', 'ส'];
export const be = y => y + 543;

export function money(n, blankZero = false) {
  if (n == null || n === '' || Number.isNaN(Number(n))) return '';
  const v = Math.round(Number(n) * 100) / 100;
  if (blankZero && v === 0) return '';
  return v.toLocaleString('en-US', { minimumFractionDigits: Number.isInteger(v) ? 0 : 2, maximumFractionDigits: 2 });
}

export function params() {
  const p = new URLSearchParams(location.search);
  const now = new Date();
  return { year: Number(p.get('y')) || now.getFullYear(), month: Number(p.get('m')) || now.getMonth() + 1 };
}

// Tabs like Excel's sheet tabs: [2569] มค กพ ... ธค
export function monthTabs(year, active) {
  return `<nav class="month-tabs">
    <a class="year ${active === 'year' ? 'active' : ''}" href="summary.html?y=${year}">สรุป ${be(year)}</a>
    ${MONTHS.map((m, i) => `<a class="${active === i + 1 ? 'active' : ''}" href="month.html?y=${year}&m=${i + 1}">${m}</a>`).join('')}
  </nav>`;
}

export function yearSelect(year, onChange) {
  const sel = document.createElement('select');
  const now = new Date().getFullYear();
  for (let y = now - 5; y <= now + 2; y++) sel.add(new Option(`ปี ${be(y)}`, y, false, y === year));
  if (![...sel.options].some(o => +o.value === year)) sel.add(new Option(`ปี ${be(year)}`, year, true, true));
  sel.onchange = () => onChange(Number(sel.value));
  return sel;
}

// ---------- contracts: type and outstanding rent (balance from /contracts/balances or /contracts/:id) ----------
export const CONTRACT_KINDS = { own: 'เช่าได้รถ', rent: 'เช่าปกติ' };

export function balanceHtml(b) {
  if (!b) return '';
  if (b.missing) return `<span class="bal-note">กรอก${b.missing}ในสัญญาก่อน</span>`;
  if (b.outstanding > 0) return `<span class="badge late">ค้าง ${money(b.outstanding)} บาท</span> <span class="bal-note">≈ ${b.outstanding_days} วัน</span>`;
  if (b.outstanding < 0) return `<span class="badge ahead">จ่ายล่วงหน้า ${money(-b.outstanding)} บาท</span>`;
  return b.elapsed_days ? '<span class="badge on">ไม่มีค้าง</span>' : '<span class="bal-note">ยังไม่ถึงวันเริ่มเช่า</span>';
}

// rent-to-own progress, or days left of a normal rental
export function progressHtml(b) {
  if (!b || b.missing) return '';
  if (b.cancel_date) return `<span class="badge late">ยกเลิกสัญญาแล้ว</span> <span class="bal-note">${b.cancel_date.split('-').reverse().join('/')}</span>`;
  if (b.kind === 'own') {
    if (b.own_target == null) return '<span class="bal-note">ไม่ได้กำหนดจำนวนวันที่จะได้รถ</span>';
    if (b.owned) return '<span class="badge on">ชำระครบ ได้รถแล้ว</span>';
    return `<span class="own-bar"><i style="width:${b.own_pct}%"></i></span>${b.own_pct}% · เหลือ ${money(b.own_remaining)} บาท <span class="bal-note">(≈ ${b.own_remaining_days} วัน)</span>`;
  }
  if (b.ended) return '<span class="bal-note">ครบกำหนดเช่าแล้ว</span>';
  return b.days_left != null ? `เหลือ ${b.days_left} วัน` : '';
}

// days that are not charged, e.g. "ฟ 2 · ศ 1"
export const skippedText = b => ['ฟ', 'ศ', '-'].filter(k => b.skipped?.[k]).map(k => `${k} ${b.skipped[k]}`).join(' · ');

export function balanceDetail(b) {
  if (!b || b.missing) return '';
  return `คิดค่าเช่า ${b.charged_days} วัน${b.free_days ? ` (ข้าม ${b.free_days} วัน: ${skippedText(b)})` : ''} × ${money(b.rate)} = ${money(b.due)} · จ่ายแล้ว ${money(b.paid)}`
    + (b.last_paid_date ? ` · จ่ายล่าสุด ${b.last_paid_date.split('-').reverse().join('/')}` : '');
}
