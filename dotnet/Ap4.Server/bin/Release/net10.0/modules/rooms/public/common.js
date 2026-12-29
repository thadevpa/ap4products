// Shared bits for room module pages: month/year selection and tabs.
export const MONTHS = ['มค', 'กพ', 'มีค', 'เมย', 'พค', 'มิย', 'กค', 'สค', 'กย', 'ตค', 'พย', 'ธค'];
export const MONTHS_FULL = ['มกราคม', 'กุมภาพันธ์', 'มีนาคม', 'เมษายน', 'พฤษภาคม', 'มิถุนายน', 'กรกฎาคม', 'สิงหาคม', 'กันยายน', 'ตุลาคม', 'พฤศจิกายน', 'ธันวาคม'];
export function ymParams() {
  const q = new URLSearchParams(location.search), now = new Date();
  return { year: Number(q.get('y')) || now.getFullYear(), month: Number(q.get('m')) || now.getMonth() + 1 };
}
export function monthNav(year, month) {
  const sel = `<select id="yearSel">${Array.from({ length: 8 }, (_, i) => new Date().getFullYear() - 5 + i)
    .concat(year).filter((v, i, a) => a.indexOf(v) === i).sort()
    .map(y => `<option value="${y}" ${y === year ? 'selected' : ''}>ปี ${y + 543}</option>`).join('')}</select>`;
  const tabs = `<nav class="month-tabs">${MONTHS.map((m, i) => `<a class="${month === i + 1 ? 'active' : ''}" href="?y=${year}&m=${i + 1}">${m}</a>`).join('')}</nav>`;
  return { sel, tabs, bind: () => { document.getElementById('yearSel').onchange = e => { location.search = `?y=${e.target.value}&m=${month}`; }; } };
}
