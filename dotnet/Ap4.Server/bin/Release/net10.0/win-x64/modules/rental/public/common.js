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
