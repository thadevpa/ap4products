// Import the yearly rental workbook (sheet "2569" = car list/summary, sheets มค..ธค = daily entries).
// usage: node modules/rental/import-excel.js "<file.xlsx>" [--year 2026] [--force]
const path = require('path');
const ExcelJS = require('exceljs');
const { openDb, migrate, tx } = require('../../core/db');
const coreSchema = require('../../core/schema');
const { createCustomers } = require('../../core/customers');
const mod = require('./module');
const { createService, parseRenter } = require('./service');

const MONTHS = ['มค', 'กพ', 'มีค', 'เมย', 'พค', 'มิย', 'กค', 'สค', 'กย', 'ตค', 'พย', 'ธค'];
const RECURRING = ['ค่างวด', 'ค่าเช่าช่วง', 'ค่าเนต'];

const args = process.argv.slice(2);
const file = args.find(a => !a.startsWith('--'));
const force = args.includes('--force');
let year = Number(args[args.indexOf('--year') + 1]) || null;
if (!file) { console.error('usage: node modules/rental/import-excel.js <file.xlsx> [--year 2026] [--force]'); process.exit(1); }

// collapse duplicated Thai vowel/tone marks typed twice, e.g. "ตั๊ั๊ก" -> "ตั๊ก"
const fixThai = s => String(s ?? '').replace(/([ัิ-ฺ็-๎]{1,3})\1+/g, '$1').replace(/\s+/g, ' ').trim();
const norm = s => fixThai(s).replace(/\s+/g, '').toLowerCase();
const plateOf = s => { const m = fixThai(s).replace(/\s+/g, '').match(/(\d?[ก-ฮ]{1,3})(\d{3,4})/); return m ? { key: m[1] + m[2], digits: m[2] } : null; };

function cellValue(c) {
  let v = c?.value;
  if (v && typeof v === 'object') {
    if ('result' in v) v = v.result;
    else if (v.richText) v = v.richText.map(t => t.text).join('');
    else if ('formula' in v || 'sharedFormula' in v) v = null;
    else if (v instanceof Date) v = null;
  }
  if (v && typeof v === 'object') v = null;
  return v ?? null;
}
const text = c => fixThai(cellValue(c) ?? '');

(async () => {
  const wb = new ExcelJS.Workbook();
  await wb.xlsx.readFile(file);
  const summarySheet = wb.worksheets.find(w => /^25\d\d$/.test(w.name.trim()));
  if (!year) year = summarySheet ? Number(summarySheet.name) - 543 : new Date().getFullYear();
  console.log(`Importing ${path.basename(file)} as year ${year} (พ.ศ. ${year + 543})`);

  const dataDir = process.env.DATA_DIR || path.join(__dirname, '..', '..', 'data');
  const coreDb = openDb(path.join(dataDir, 'core.db')); migrate(coreDb, coreSchema);
  const db = openDb(path.join(dataDir, 'modules', 'rental.db')); migrate(db, mod.migrations);
  const customers = createCustomers(coreDb).api;
  const svc = createService(db, customers, fn => fn()); // whole import runs in one transaction below

  const existing = db.prepare('SELECT (SELECT COUNT(*) FROM income_rows WHERE year=?) + (SELECT COUNT(*) FROM expense_rows WHERE year=?) AS n').get(year, year).n;
  if (existing && !force) { console.error(`ปี ${year + 543} มีข้อมูลอยู่แล้ว (${existing} แถว) ใช้ --force เพื่อลบแล้วนำเข้าใหม่`); process.exit(1); }

  const report = tx(db, () => {
    if (existing) {
      db.prepare('DELETE FROM income_rows WHERE year = ?').run(year);
      db.prepare('DELETE FROM expense_rows WHERE year = ?').run(year);
    }

    // ---- cars from summary sheet (column A name, B code), sort = position (matches the "N name" prefix used in later month sheets)
    let cars = svc.listCars();
    if (summarySheet) {
      let idx = 0;
      for (let r = 2; r <= summarySheet.rowCount; r++) {
        const name = text(summarySheet.getCell(r, 1)), code = text(summarySheet.getCell(r, 2));
        if (!name || name === 'รวม' || name.startsWith('รายจ่าย')) break;
        if (!cars.some(c => norm(c.name) === norm(name))) {
          const plate = plateOf(name);
          svc.saveCar({ name, code, plate: plate ? plate.key : '', partner: code.replace(/#.*$/, ''), sort: idx });
        }
        idx++;
      }
      cars = svc.listCars();
    }

    function matchCar(label) {
      const t = fixThai(label);
      if (!t) return null;
      const idx = t.match(/^(\d{1,2})\s/);
      if (idx) { const c = cars.find(x => x.sort === Number(idx[1])); if (c) return c; }
      const p = plateOf(t);
      if (p) {
        const exact = cars.find(c => c.plate && c.plate === p.key);
        if (exact) return exact;
        const byDigits = cars.filter(c => c.plate && c.plate.endsWith(p.digits));
        if (byDigits.length === 1) return byDigits[0];
      }
      const n = norm(t);
      return cars.find(c => !c.plate && n.startsWith(norm(c.name))) || null;
    }

    const stats = [];
    const unmatched = new Set();
    const lastRate = {}, costType = {};
    MONTHS.forEach((mName, mi) => {
      const ws = wb.getWorksheet(mName);
      if (!ws) return;
      const month = mi + 1;
      const head = ws.getRow(1);
      const dayCols = {}; let noteCol = null, totalCol = null; const cHead = text(ws.getCell(1, 3));
      head.eachCell((c, col) => {
        const v = cellValue(c);
        if (typeof v === 'number' && v >= 1 && v <= 31 && col >= 4) dayCols[col] = v;
        if (text(c) === 'หมายเหตุ') noteCol = col;
        if (text(c) === 'รวม') totalCol = col;
      });
      const readCells = row => {
        const out = [];
        for (const [col, day] of Object.entries(dayCols)) {
          const v = cellValue(row.getCell(Number(col)));
          if (v == null || (typeof v === 'string' && !v.trim())) continue;
          out.push({ day, value: typeof v === 'number' ? v : fixThai(v) });
        }
        // Some rows have only the month total typed into the "รวม" column with no day: keep it on the last day.
        const tot = totalCol ? cellValue(row.getCell(totalCol)) : null;
        if (typeof tot === 'number' && tot !== 0 && !out.some(x => typeof x.value === 'number' && x.value !== 0)) {
          const last = Math.max(...Object.values(dayCols));
          const i = out.findIndex(x => x.day === last);
          if (i >= 0) out.splice(i, 1);
          out.push({ day: last, value: tot });
          out.fromTotal = true;
        }
        return out;
      };
      let section = 'income', inc = 0, exp = 0, sort = 0;
      for (let r = 2; r <= Math.min(ws.rowCount, 200); r++) {
        const row = ws.getRow(r);
        const a = text(row.getCell(1)), b = text(row.getCell(2)), c = text(row.getCell(3));
        if (section === 'income' && a.startsWith('รวมรายได้')) { section = 'gap'; continue; }
        if (section === 'gap') {
          if (!a && !b && !c) continue;
          section = 'expense'; sort = 0;
          if (a === 'รถ' || c === 'รายจ่าย') continue; // header row; some sheets have none
        }
        if (section === 'expense' && a.startsWith('รวมรายจ่าย')) break;
        if (!a && !b && !c) continue;
        const cells = readCells(row);
        const note = noteCol ? text(row.getCell(noteCol)) : '';
        const car = matchCar(a);
        if (section === 'income') {
          if (!car) { unmatched.add(`${mName}: รายได้ "${a}"`); }
          const renter = parseRenter(b);
          const nums = cells.filter(x => typeof x.value === 'number').map(x => x.value);
          const mode = nums.length ? nums.sort((x, y) => nums.filter(v => v === y).length - nums.filter(v => v === x).length)[0] : null;
          const rate = renter.rate ?? mode;
          const ir = svc.addIncomeRow(year, month, {
            car_id: car?.id ?? null, renter_name: renter.name, rate,
            deposit: cHead === 'ประกัน' ? c : '', note: note || (!car ? a : '') || (cells.fromTotal ? 'ยอดจากช่องรวม (ไม่ระบุวัน)' : ''), sort: ++sort,
          });
          svc.setCells('income', cells.map(x => ({ row_id: ir.id, day: x.day, value: x.value })));
          if (car && rate) lastRate[car.id] = rate;
          inc += cells.reduce((s, x) => s + (typeof x.value === 'number' ? x.value : 0), 0);
        } else if (section === 'expense') {
          const desc = car ? (c || 'อื่นๆ') : [a, c].filter(Boolean).join(' ');
          if (car && (c === 'ค่างวด' || c === 'ค่าเช่าช่วง')) costType[car.id] = c;
          const er = svc.addExpenseRow(year, month, {
            car_id: car?.id ?? null, description: desc, recurring: RECURRING.includes(c) || RECURRING.includes(a) ? 1 : 0, note: note || (cells.fromTotal ? 'ยอดจากช่องรวม (ไม่ระบุวัน)' : ''), sort: ++sort,
          });
          svc.setCells('expense', cells.map(x => ({ row_id: er.id, day: x.day, value: x.value })));
          exp += cells.reduce((s, x) => s + (typeof x.value === 'number' ? x.value : 0), 0);
        }
      }
      stats.push({ month: mName, income: Math.round(inc * 100) / 100, expense: Math.round(exp * 100) / 100 });
    });
    for (const [id, rate] of Object.entries(lastRate)) db.prepare('UPDATE cars SET default_rate = ? WHERE id = ?').run(rate, id);
    for (const [id, t] of Object.entries(costType)) db.prepare('UPDATE cars SET cost_type = ? WHERE id = ?').run(t, id);
    return { stats, unmatched: [...unmatched] };
  });

  // compare with the summary sheet totals (row "รวม" of income and expense blocks)
  if (summarySheet) {
    const totals = { income: null, expense: null };
    let seen = 0;
    for (let r = 2; r <= Math.min(summarySheet.rowCount, 200); r++) {
      if (text(summarySheet.getCell(r, 1)) === 'รวม') {
        const arr = Array.from({ length: 12 }, (_, i) => Number(cellValue(summarySheet.getCell(r, 3 + i))) || 0);
        if (seen++ === 0) totals.income = arr; else { totals.expense = arr; break; }
      }
    }
    console.log('\nเดือน   รายได้(นำเข้า)  รายได้(ชีทสรุป)   รายจ่าย(นำเข้า)  รายจ่าย(ชีทสรุป)');
    report.stats.forEach((s, i) => {
      const f = n => (n == null ? '-' : n.toLocaleString('en-US', { maximumFractionDigits: 2 })).padStart(14);
      const flag = (a, b) => (b != null && Math.abs(a - b) > 0.5 ? ' ≠' : '  ');
      console.log(`${s.month.padEnd(5)} ${f(s.income)} ${f(totals.income?.[i])}${flag(s.income, totals.income?.[i])} ${f(s.expense)} ${f(totals.expense?.[i])}${flag(s.expense, totals.expense?.[i])}`);
    });
  } else console.table(report.stats);
  if (report.unmatched.length) console.log('\nแถวที่จับคู่รถไม่ได้ (นำเข้าเป็น "ไม่ระบุรถ"):\n  ' + report.unmatched.join('\n  '));
  console.log('\nเสร็จแล้ว');
})().catch(e => { console.error(e); process.exit(1); });
