// Import the yearly rental workbook (sheet "2569" = car list/summary, sheets มค..ธค = daily entries).
// usage: Ap4.Server import-rental <file.xlsx> [--year 2026] [--force]
// Port of modules/rental/import-excel.js (exceljs -> ClosedXML; cell values are read the way exceljs returned them).
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;
using ClosedXML.Excel;

namespace Ap4.Rental;

public static class RentalImport
{
    static readonly string[] Months = ["มค", "กพ", "มีค", "เมย", "พค", "มิย", "กค", "สค", "กย", "ตค", "พย", "ธค"];
    static readonly string[] Recurring = ["ค่างวด", "ค่าเช่าช่วง", "ค่าเนต"];
    const string FromTotalNote = "ยอดจากช่องรวม (ไม่ระบุวัน)";

    // collapse duplicated Thai vowel/tone marks typed twice, e.g. "ตั๊ั๊ก" -> "ตั๊ก"
    static readonly Regex DupMarks = new(@"([ัิ-ฺ็-๎]{1,3})\1+");
    static readonly Regex Ws = new(@"\s+");
    static readonly Regex PlateRx = new(@"([0-9]?[ก-ฮ]{1,3})([0-9]{3,4})");
    static readonly Regex IdxRx = new(@"^([0-9]{1,2})\s");
    static readonly Regex SummaryName = new(@"^25[0-9][0-9]\z");

    static string FixThai(object? s) => Ws.Replace(DupMarks.Replace(J.Str(s), "$1"), " ").Trim();
    static string Norm(object? s) => Ws.Replace(FixThai(s), "").ToLowerInvariant();
    static (string key, string digits)? PlateOf(object? s)
    {
        var m = PlateRx.Match(Ws.Replace(FixThai(s), ""));
        return m.Success ? (m.Groups[1].Value + m.Groups[2].Value, m.Groups[2].Value) : null;
    }

    /// <summary>
    /// cell.value as exceljs gives it, reduced like cellValue() in the JS script: formula -> cached result,
    /// rich text -> plain text, dates / errors / hyperlinks / other objects -> null. Merged cells read the
    /// top-left cell's value (exceljs merge semantics). Returns double, string, bool or null.
    /// </summary>
    static object? CellValue(IXLCell c)
    {
        if (c.IsMerged() && c.MergedRange() is { } mr) c = mr.FirstCell();
        if (c.HasHyperlink && !c.HasFormula) return null; // exceljs: { text, hyperlink } object
        XLCellValue v;
        try { v = c.HasFormula ? c.CachedValue : c.Value; } catch { return null; }
        return v.Type switch
        {
            XLDataType.Number => v.GetNumber(),
            XLDataType.Text => v.GetText(),
            XLDataType.Boolean => v.GetBoolean(),
            _ => null, // Blank, Error, DateTime, TimeSpan
        };
    }
    static string Text(IXLCell c) => FixThai(CellValue(c) ?? "");

    static int RowCount(IXLWorksheet ws) => ws.LastRowUsed(XLCellsUsedOptions.All)?.RowNumber() ?? 0;

    // node's String(n) for printing
    static string S(double d) => J.NumToString(d);

    // The folder holding core/public and modules/*/public: AP4_ROOT, else the repository when running from a
    // build folder inside it, else the app folder (same rule as Ap4.Server).
    static string FindAppRoot()
    {
        if (Environment.GetEnvironmentVariable("AP4_ROOT") is { Length: > 0 } env) return Path.GetFullPath(env);
        for (var dir = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "core", "public")) && Directory.Exists(Path.Combine(dir.FullName, "dotnet"))) return dir.FullName;
        return AppContext.BaseDirectory;
    }

    sealed record Cell(double Day, object Value); // Value: double or string
    sealed record Stat(string month, double income, double expense);

    /// <summary>Entry point: args = [file.xlsx, --year N, --force] (a leading "import-rental" is ignored). Returns the exit code.</summary>
    public static async Task<int> Run(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* not a console */ }
        if (args.Length > 0 && args[0] == "import-rental") args = args[1..];
        var file = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        var force = args.Contains("--force");
        var yi = Array.IndexOf(args, "--year");
        var yArg = yi + 1 < args.Length ? J.NumOr0(args[yi + 1]) : 0;
        double? year = yArg != 0 ? yArg : null;
        if (file is null) { Console.Error.WriteLine("usage: Ap4.Server import-rental <file.xlsx> [--year 2026] [--force]"); return 1; }

        try
        {
            await Task.Yield();
            using var wb = new XLWorkbook(file);
            var summarySheet = wb.Worksheets.FirstOrDefault(w => SummaryName.IsMatch(w.Name.Trim()));
            year ??= summarySheet is not null ? J.Number(summarySheet.Name) - 543 : DateTime.Now.Year;
            var y = year.Value;
            Console.WriteLine($"Importing {Path.GetFileName(file)} as year {S(y)} (พ.ศ. {S(y + 543)})");

            var dataDir = Environment.GetEnvironmentVariable("DATA_DIR") is { Length: > 0 } dd ? dd : Path.Combine(FindAppRoot(), "data");
            var server = DbServer.FromConfig(Environment.GetEnvironmentVariable("ConnectionStrings__Ap4"), dataDir);
            server.Ready();
            var coreDb = server.Open("core");
            coreDb.Migrate(CoreSchema.Migrations);
            var db = server.Open("rental");
            db.Migrate(RentalModule.MigrationList);
            var customers = new Customers(coreDb);
            var svc = new RentalService(db, customers); // whole import runs in one transaction below (nested Tx joins it)

            var existing = db.ScalarLong("SELECT (SELECT COUNT(*) FROM income_rows WHERE year=?) + (SELECT COUNT(*) FROM expense_rows WHERE year=?) AS n", Js.Bind(y), Js.Bind(y));
            if (existing != 0 && !force) { Console.Error.WriteLine($"ปี {S(y + 543)} มีข้อมูลอยู่แล้ว ({existing} แถว) ใช้ --force เพื่อลบแล้วนำเข้าใหม่"); return 1; }

            var (stats, unmatched) = db.Tx(() => Import(wb, db, svc, summarySheet, y, existing));

            // compare with the summary sheet totals (row "รวม" of income and expense blocks)
            if (summarySheet is not null)
            {
                double[]? totIncome = null, totExpense = null;
                var seen = 0;
                for (int r = 2; r <= Math.Min(RowCount(summarySheet), 200); r++)
                {
                    if (Text(summarySheet.Cell(r, 1)) == "รวม")
                    {
                        var arr = Enumerable.Range(0, 12).Select(i => J.NumOr0(CellValue(summarySheet.Cell(r, 3 + i)))).ToArray();
                        if (seen++ == 0) totIncome = arr; else { totExpense = arr; break; }
                    }
                }
                Console.WriteLine("\nเดือน   รายได้(นำเข้า)  รายได้(ชีทสรุป)   รายจ่าย(นำเข้า)  รายจ่าย(ชีทสรุป)");
                for (int i = 0; i < stats.Count; i++)
                {
                    var s = stats[i];
                    static string F(double? n) => (n is null ? "-" : J.Money(n.Value, 0, 2)).PadLeft(14);
                    static string Flag(double a, double? b) => b is not null && Math.Abs(a - b.Value) > 0.5 ? " ≠" : "  ";
                    double? ti = totIncome is not null && i < totIncome.Length ? totIncome[i] : null;
                    double? te = totExpense is not null && i < totExpense.Length ? totExpense[i] : null;
                    Console.WriteLine($"{s.month.PadRight(5)} {F(s.income)} {F(ti)}{Flag(s.income, ti)} {F(s.expense)} {F(te)}{Flag(s.expense, te)}");
                }
            }
            else Console.WriteLine(ConsoleTable(stats));
            if (unmatched.Count > 0) Console.WriteLine("\nแถวที่จับคู่รถไม่ได้ (นำเข้าเป็น \"ไม่ระบุรถ\"):\n  " + string.Join("\n  ", unmatched));
            Console.WriteLine("\nเสร็จแล้ว");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static (List<Stat> stats, List<string> unmatched) Import(XLWorkbook wb, Db db, RentalService svc, IXLWorksheet? summarySheet, double year, long existing)
    {
        if (existing != 0)
        {
            db.Run("DELETE FROM income_rows WHERE year = ?", Js.Bind(year));
            db.Run("DELETE FROM expense_rows WHERE year = ?", Js.Bind(year));
        }

        // ---- cars from summary sheet (column A name, B code), sort = position (matches the "N name" prefix used in later month sheets)
        var cars = svc.ListCars();
        if (summarySheet is not null)
        {
            var idx = 0;
            for (int r = 2; r <= RowCount(summarySheet); r++)
            {
                string name = Text(summarySheet.Cell(r, 1)), code = Text(summarySheet.Cell(r, 2));
                if (name == "" || name == "รวม" || name.StartsWith("รายจ่าย", StringComparison.Ordinal)) break;
                if (!cars.Any(c => Norm(c.Val("name")) == Norm(name)))
                {
                    var plate = PlateOf(name);
                    var hash = code.IndexOf('#');
                    svc.SaveCar((JsonObject)Js.Node(new Dictionary<string, object?>
                    {
                        ["name"] = name, ["code"] = code, ["plate"] = plate?.key ?? "", ["partner"] = hash >= 0 ? code[..hash] : code, ["sort"] = idx,
                    })!);
                }
                idx++;
            }
            cars = svc.ListCars();
        }

        Row? MatchCar(string label)
        {
            var t = FixThai(label);
            if (t == "") return null;
            var im = IdxRx.Match(t);
            if (im.Success) { var n = double.Parse(im.Groups[1].Value, CultureInfo.InvariantCulture); var c = cars.FirstOrDefault(x => x.Dbl("sort") == n); if (c is not null) return c; }
            var p = PlateOf(t);
            if (p is { } pl)
            {
                var exact = cars.FirstOrDefault(c => c.Truthy("plate") && c.Str("plate") == pl.key);
                if (exact is not null) return exact;
                var byDigits = cars.Where(c => c.Truthy("plate") && c.Str("plate").EndsWith(pl.digits, StringComparison.Ordinal)).ToList();
                if (byDigits.Count == 1) return byDigits[0];
            }
            var nt = Norm(t);
            return cars.FirstOrDefault(c => !c.Truthy("plate") && nt.StartsWith(Norm(c.Val("name")), StringComparison.Ordinal));
        }

        var stats = new List<Stat>();
        var unmatched = new List<string>(); // Set: insertion order, no duplicates
        var lastRate = new SortedDictionary<long, double>();
        var costType = new SortedDictionary<long, string>();
        for (int mi = 0; mi < Months.Length; mi++)
        {
            var mName = Months[mi];
            var ws = wb.Worksheets.FirstOrDefault(w => w.Name == mName);
            if (ws is null) continue;
            var month = mi + 1;
            var dayCols = new SortedDictionary<int, double>(); int? noteCol = null, totalCol = null;
            var cHead = Text(ws.Cell(1, 3));
            var lastCol = ws.Row(1).LastCellUsed(XLCellsUsedOptions.All)?.Address.ColumnNumber ?? 0;
            for (int col = 1; col <= lastCol; col++)
            {
                var c = ws.Cell(1, col);
                var v = CellValue(c);
                if (v is double d && d >= 1 && d <= 31 && col >= 4) dayCols[col] = d;
                var tx = Text(c);
                if (tx == "หมายเหตุ") noteCol = col;
                if (tx == "รวม") totalCol = col;
            }
            (List<Cell> cells, bool fromTotal) ReadCells(IXLRow row)
            {
                var outList = new List<Cell>();
                foreach (var (col, day) in dayCols)
                {
                    var v = CellValue(row.Cell(col));
                    if (v is null || (v is string s && s.Trim() == "")) continue;
                    outList.Add(new Cell(day, v is double d ? d : FixThai(v)));
                }
                // Some rows have only the month total typed into the "รวม" column with no day: keep it on the last day.
                var tot = totalCol is int tc ? CellValue(row.Cell(tc)) : null;
                if (tot is double t && t != 0 && !outList.Any(x => x.Value is double xv && xv != 0))
                {
                    var last = dayCols.Count > 0 ? dayCols.Values.Max() : double.NegativeInfinity;
                    var i = outList.FindIndex(x => x.Day == last);
                    if (i >= 0) outList.RemoveAt(i);
                    outList.Add(new Cell(last, t));
                    return (outList, true);
                }
                return (outList, false);
            }
            JsonArray ChangesOf(long rowId, List<Cell> cells) =>
                (JsonArray)Js.Node(cells.Select(x => new Dictionary<string, object?> { ["row_id"] = rowId, ["day"] = x.Day, ["value"] = x.Value }).ToList())!;

            string section = "income"; double inc = 0, exp = 0; var sort = 0;
            for (int r = 2; r <= Math.Min(RowCount(ws), 200); r++)
            {
                var row = ws.Row(r);
                string a = Text(row.Cell(1)), b = Text(row.Cell(2)), c = Text(row.Cell(3));
                if (section == "income" && a.StartsWith("รวมรายได้", StringComparison.Ordinal)) { section = "gap"; continue; }
                if (section == "gap")
                {
                    if (a == "" && b == "" && c == "") continue;
                    section = "expense"; sort = 0;
                    if (a == "รถ" || c == "รายจ่าย") continue; // header row; some sheets have none
                }
                if (section == "expense" && a.StartsWith("รวมรายจ่าย", StringComparison.Ordinal)) break;
                if (a == "" && b == "" && c == "") continue;
                var (cells, fromTotal) = ReadCells(row);
                var note = noteCol is int nc ? Text(row.Cell(nc)) : "";
                var car = MatchCar(a);
                if (section == "income")
                {
                    if (car is null) { var u = $"{mName}: รายได้ \"{a}\""; if (!unmatched.Contains(u)) unmatched.Add(u); }
                    var renter = RentalService.ParseRenter(b);
                    var nums = cells.Where(x => x.Value is double).Select(x => (double)x.Value).ToList();
                    // nums.sort((x, y) => count(y) - count(x))[0]: the first value with the highest count (stable sort)
                    double? mode = nums.Count > 0 ? nums.OrderByDescending(x => nums.Count(v => v == x)).First() : null;
                    var rate = renter.Rate ?? mode;
                    var ir = svc.AddIncomeRow(year, month, (JsonObject)Js.Node(new Dictionary<string, object?>
                    {
                        ["car_id"] = car?.Val("id"), ["renter_name"] = renter.Name, ["rate"] = rate,
                        ["deposit"] = cHead == "ประกัน" ? c : "",
                        ["note"] = note != "" ? note : car is null && a != "" ? a : fromTotal ? FromTotalNote : "",
                        ["sort"] = ++sort,
                    })!)!;
                    svc.SetCells("income", ChangesOf(ir.Long("id"), cells));
                    if (car is not null && rate is double rt && Js.Truthy(rt)) lastRate[car.Long("id")] = rt;
                    inc += cells.Aggregate(0.0, (s, x) => s + (x.Value is double v ? v : 0));
                }
                else if (section == "expense")
                {
                    var desc = car is not null ? (c != "" ? c : "อื่นๆ") : string.Join(" ", new[] { a, c }.Where(x => x != ""));
                    if (car is not null && (c == "ค่างวด" || c == "ค่าเช่าช่วง")) costType[car.Long("id")] = c;
                    var er = svc.AddExpenseRow(year, month, (JsonObject)Js.Node(new Dictionary<string, object?>
                    {
                        ["car_id"] = car?.Val("id"), ["description"] = desc, ["recurring"] = Recurring.Contains(c) || Recurring.Contains(a) ? 1 : 0,
                        ["note"] = note != "" ? note : fromTotal ? FromTotalNote : "", ["sort"] = ++sort,
                    })!)!;
                    svc.SetCells("expense", ChangesOf(er.Long("id"), cells));
                    exp += cells.Aggregate(0.0, (s, x) => s + (x.Value is double v ? v : 0));
                }
            }
            stats.Add(new Stat(mName, J.Round2(inc), J.Round2(exp)));
        }
        foreach (var (id, rate) in lastRate) db.Run("UPDATE cars SET default_rate = ? WHERE id = ?", J.Num(rate), id);
        foreach (var (id, t) in costType) db.Run("UPDATE cars SET cost_type = ? WHERE id = ?", t, id);
        return (stats, unmatched);
    }

    // ---- console.table(stats), as node prints it (left-aligned cells, strings quoted)
    static int Width(string s)
    {
        var w = 0;
        foreach (var ch in s)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) continue;
            w++;
        }
        return w;
    }
    static string ConsoleTable(List<Stat> stats)
    {
        var head = new[] { "(index)", "month", "income", "expense" };
        var rows = stats.Select((s, i) => new[] { i.ToString(CultureInfo.InvariantCulture), $"'{s.month}'", S(s.income), S(s.expense) }).ToList();
        var widths = head.Select((h, c) => Math.Max(Width(h), rows.Count == 0 ? 0 : rows.Max(r => Width(r[c]))) + 2).ToArray();
        string Line(char l, char m, char r) => l + string.Join(m, widths.Select(w => new string('─', w))) + r;
        string Cells(string[] v) => "│" + string.Join("│", v.Select((x, c) => " " + x + new string(' ', widths[c] - 1 - Width(x)))) + "│";
        var sb = new StringBuilder();
        sb.AppendLine(Line('┌', '┬', '┐'));
        sb.AppendLine(Cells(head));
        sb.AppendLine(Line('├', '┼', '┤'));
        foreach (var r in rows) sb.AppendLine(Cells(r));
        sb.Append(Line('└', '┴', '┘'));
        return sb.ToString();
    }
}
