import { mountShell, api, esc } from '/shell.js';
import { MONTHS, be, money, params, monthTabs, yearSelect } from './common.js';
import { stickyHead } from './sticky-head.js';

const { year } = params();
await mountShell({ title: `สรุปปี ${be(year)}` });
document.getElementById('title').textContent = `สรุปทั้งปี ${be(year)}`;
document.getElementById('tabs').innerHTML = monthTabs(year, 'year');
document.getElementById('yearBox').append(yearSelect(year, y => { location.href = `summary.html?y=${y}`; }));

const s = await api(`/api/m/rental/summary/${year}`);
const zeros = () => Array(12).fill(0);
const sum = a => a.reduce((x, y) => x + y, 0);
const addArr = (a, b) => a.map((v, i) => v + (b?.[i] || 0));
const num = (v, extra = '') => `<td class="num ${v === 0 ? 'zero' : v < 0 ? 'neg' : ''} ${extra}">${v === 0 ? '-' : money(v)}</td>`;
const monthHead = first => `<tr>${first}${MONTHS.map((m, i) => `<th><a href="month.html?y=${year}&m=${i + 1}">${m}</a></th>`).join('')}<th>รวม</th>`;
const subClass = c => (c.cost_type === 'ค่าเช่าช่วง' ? 'sublease' : '');

// ---------- income ----------
let incTotal = zeros();
const incRows = s.cars.map(c => {
  const arr = s.income[c.id] || zeros();
  incTotal = addArr(incTotal, arr);
  return `<tr class="${subClass(c)}"><td>${esc(c.name)}</td><td class="code">${esc(c.code)}</td>${arr.map(v => num(v)).join('')}${num(sum(arr), 'tot')}</tr>`;
});
if (s.income[0]) { // rows without a car
  incTotal = addArr(incTotal, s.income[0]);
  incRows.push(`<tr><td class="muted">ไม่ระบุรถ</td><td></td>${s.income[0].map(v => num(v)).join('')}${num(sum(s.income[0]), 'tot')}</tr>`);
}
document.getElementById('incomeTbl').innerHTML = `<thead>${monthHead('<th>รถ</th><th>รหัส</th>')}</tr></thead><tbody>${incRows.join('')}
  <tr class="sum"><td>รวม</td><td></td>${incTotal.map(v => num(v)).join('')}${num(sum(incTotal))}</tr></tbody>`;

// ---------- expense ----------
let expTotal = zeros();
const detailByCar = {};
for (const d of s.detail) ((detailByCar[d.car_id] ||= {})[d.description || 'อื่นๆ'] ||= zeros())[d.month - 1] += d.total;

const expRows = [];
const generalEntries = Object.entries(s.general);
if (generalEntries.length) {
  const garr = generalEntries.reduce((acc, [, arr]) => addArr(acc, arr), zeros());
  expTotal = addArr(expTotal, garr);
  expRows.push(`<tr class="clickable" data-car="general"><td>▸ ทั่วไป/อื่นๆ</td><td class="code">${generalEntries.length} รายการ</td>${garr.map(v => num(v)).join('')}${num(sum(garr), 'tot')}<td></td></tr>`);
  for (const [desc, arr] of generalEntries) {
    expRows.push(`<tr class="detail" data-parent="general" hidden><td>${esc(desc)}</td><td></td>${arr.map(v => num(v)).join('')}${num(sum(arr))}<td></td></tr>`);
  }
}
for (const c of s.cars) {
  const arr = s.expense[c.id] || zeros();
  expTotal = addArr(expTotal, arr);
  const profit = sum(s.income[c.id] || zeros()) - sum(arr);
  expRows.push(`<tr class="${subClass(c)} clickable" data-car="${c.id}"><td>▸ ${esc(c.name)}</td><td class="code">${esc(c.code)}</td>${arr.map(v => num(v)).join('')}${num(sum(arr), 'tot')}${num(profit, 'tot')}</tr>`);
  for (const [desc, darr] of Object.entries(detailByCar[c.id] || {})) {
    expRows.push(`<tr class="detail" data-parent="${c.id}" hidden><td>${esc(desc)}</td><td></td>${darr.map(v => num(v)).join('')}${num(sum(darr))}<td></td></tr>`);
  }
}
const expTbl = document.getElementById('expenseTbl');
expTbl.innerHTML = `<thead>${monthHead('<th>รายการ / รถ</th><th>รหัส</th>')}<th>กำไรต่อคันต่อปี</th></tr></thead><tbody>${expRows.join('')}
  <tr class="sum"><td>รวม</td><td></td>${expTotal.map(v => num(v)).join('')}${num(sum(expTotal))}<td></td></tr></tbody>`;
expTbl.onclick = e => {
  const tr = e.target.closest('tr[data-car]');
  if (!tr) return;
  const rows = expTbl.querySelectorAll(`tr[data-parent="${tr.dataset.car}"]`);
  const open = rows[0]?.hidden;
  rows.forEach(r => { r.hidden = !open; });
  tr.cells[0].textContent = tr.cells[0].textContent.replace(/^[▸▾]/, open ? '▾' : '▸');
};

// ---------- profit ----------
const profit = incTotal.map((v, i) => v - expTotal[i]);
document.getElementById('profitTbl').innerHTML = `<thead>${monthHead('<th></th>')}</tr></thead><tbody>
  <tr><td>รายได้</td>${incTotal.map(v => num(v)).join('')}${num(sum(incTotal), 'tot')}</tr>
  <tr><td>รายจ่าย</td>${expTotal.map(v => num(v)).join('')}${num(sum(expTotal), 'tot')}</tr>
  <tr class="profit"><td>กำไร</td>${profit.map(v => num(v)).join('')}${num(sum(profit))}</tr></tbody>`;

document.getElementById('kIncome').textContent = money(sum(incTotal));
document.getElementById('kExpense').textContent = money(sum(expTotal));
const kp = document.getElementById('kProfit');
kp.textContent = money(sum(profit));
kp.classList.toggle('neg', sum(profit) < 0);

// keep each table's month header visible while the page scrolls
document.querySelectorAll('.summary-wrap').forEach(w => stickyHead(w));
