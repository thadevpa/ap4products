// Data access for the rental module (port of service.js). Used by the HTTP routes and by the Excel import.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rental;

/// <summary>Parsed cell value: a number (amount) or a text mark ('-', 'ศ', 'ฟ', ...).</summary>
public sealed record CellValue(double? Amount, string? Mark);

/// <summary>Parsed renter text "พิชา (810)*" -> name 'พิชา', rate 810.</summary>
public sealed record Renter(string Name, double? Rate);

public sealed class RentalService
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Regex NumRx = new(@"^-?[0-9]+(\.[0-9]+)?\z");
    static readonly Regex Ws = new(@"\s+");
    static readonly Regex RateRx = new(@"\(([0-9]+(?:\.[0-9]+)?)\)");
    static readonly Regex ParenRx = new(@"\([^\n\r

]*?\)");

    static readonly Dictionary<string, (string rows, string cells)> Table = new()
    {
        ["income"] = ("income_rows", "income_cells"),
        ["expense"] = ("expense_rows", "expense_cells"),
    };

    private readonly Db _db;
    private readonly Customers _customers;

    public RentalService(Db db, Customers customers) { _db = db; _customers = customers; }

    // '' -> clear, '1,250' -> amount 1250, anything else -> text mark ('-', 'ศ', 'ฟ', ...)
    public static CellValue? ParseCell(JsonNode? raw)
    {
        if (raw is null) return null;
        var p = J.ToPlain(raw);
        if (p is null) return null;
        if (p is double d) return double.IsFinite(d) ? new CellValue(d, null) : null;
        var s = J.Str(raw).Trim();
        if (s.Length == 0) return null;
        var n = s.Replace(",", "");
        if (NumRx.IsMatch(n)) return new CellValue(double.Parse(n, NumberStyles.Float, Inv), null);
        return new CellValue(null, s.Length > 40 ? s[..40] : s);
    }

    // "พิชา (810)*" -> { name: 'พิชา', rate: 810 }
    public static Renter ParseRenter(object? text)
    {
        var s = Ws.Replace(J.Str(text), " ").Trim();
        var m = RateRx.Match(s);
        var name = Ws.Replace(ParenRx.Replace(s, "").Replace("*", ""), " ").Trim();
        return new Renter(name == "-" ? "" : name, m.Success ? double.Parse(m.Groups[1].Value, NumberStyles.Float, Inv) : null);
    }

    public static int DaysIn(double y, double m) => Js.DaysIn(y, m);

    // ---------- cars ----------
    public List<Row> ListCars() =>
        // latest tax / insurance / พ.ร.บ. expiry for the list's reminder columns
        _db.All(@"SELECT cars.*,
          (SELECT MAX(expiry_date) FROM car_taxes WHERE car_id = cars.id AND expiry_date <> '') AS tax_expiry,
          (SELECT MAX(end_date) FROM car_insurances WHERE car_id = cars.id AND kind = 'ประกันภัย' AND end_date <> '') AS ins_expiry,
          (SELECT MAX(end_date) FROM car_insurances WHERE car_id = cars.id AND kind = 'พ.ร.บ.' AND end_date <> '') AS act_expiry
        FROM cars  ORDER BY sort, id");

    public Row? GetCar(double id) => ListCars().FirstOrDefault(c => c.Val("id") is long l && l == id);

    /// <summary>id 0/NaN = create (every field, defaults for missing ones); otherwise update only the fields sent.</summary>
    public Row? SaveCar(JsonObject data, double id = 0)
    {
        var isUpdate = Js.Truthy(id);
        string Str(string k) => J.Trim(J.Get(data, k));
        var conv = new (string key, Func<object?> fn)[]
        {
            ("code", () => Str("code")), ("name", () => Str("name")), ("plate", () => Str("plate")), ("partner", () => Str("partner")),
            ("cost_type", () => Str("cost_type") is { Length: > 0 } s ? s : "ค่างวด"),
            ("default_rate", () => RateOrNull(J.Get(data, "default_rate"))),
            ("sort", () => J.Num(J.NumOr0(J.Get(data, "sort")))),
            ("active", () => J.ToPlain(J.Get(data, "active")) is false or 0d or "0" ? 0L : 1L),
            ("note", () => Str("note")),
            ("brand", () => Str("brand")), ("model", () => Str("model")), ("color", () => Str("color")), ("reg_year", () => Str("reg_year")),
            ("reg_date", () => Js.IsoRx.IsMatch(Str("reg_date")) ? Str("reg_date") : ""),
            ("plate_province", () => Str("plate_province")), ("vin", () => Str("vin").ToUpperInvariant()), ("engine_no", () => Str("engine_no").ToUpperInvariant()),
        };
        var f = new Dictionary<string, object?>();
        foreach (var (k, fn) in conv) if (!isUpdate || J.Has(data, k)) f[k] = fn();
        if ((!isUpdate || f.ContainsKey("name")) && !J.Truthy(f.GetValueOrDefault("name"))) throw new Exception("ต้องระบุชื่อรถ");
        var keys = f.Keys.ToList();
        if (isUpdate)
        {
            if (keys.Count == 0) return GetCar(id);
            _db.Run($"UPDATE cars SET {string.Join(", ", keys.Select(k => $"{k} = ?"))} WHERE id = ?", [.. keys.Select(k => f[k]), Js.Bind(id)]);
            return GetCar(id);
        }
        var sortNode = J.ToPlain(J.Get(data, "sort"));
        if (sortNode is null or "") f["sort"] = J.Num(J.NumOr0(_db.Get("SELECT MAX(sort) AS m FROM cars")?.Val("m")) + 1);
        var r = _db.Run($"INSERT INTO cars ({string.Join(",", keys)}) VALUES ({Db.Marks(keys.Count)})", [.. keys.Select(k => f[k])]);
        return GetCar(r.LastInsertRowid);
    }

    public object DeleteCar(double id)
    {
        var b = Js.Bind(id);
        var used = _db.Get("SELECT (SELECT COUNT(*) FROM income_rows WHERE car_id = ?) + (SELECT COUNT(*) FROM expense_rows WHERE car_id = ?)"
            + " + (SELECT COUNT(*) FROM car_taxes WHERE car_id = ?) + (SELECT COUNT(*) FROM car_insurances WHERE car_id = ?)"
            + " + (SELECT COUNT(*) FROM car_maintenance WHERE car_id = ?) AS n", b, b, b, b, b)!.Val("n");
        if (J.Truthy(used)) { _db.Run("UPDATE cars SET active = 0 WHERE id = ?", b); return new { deactivated = true }; }
        _db.Run("DELETE FROM cars WHERE id = ?", b);
        return new { deleted = true };
    }

    // ---------- month sheet ----------
    static Dictionary<string, object?> CellJson(Row c) => new() { ["amount"] = c.Val("amount"), ["mark"] = c.Val("mark") };

    public object GetMonth(double year, double month)
    {
        var y = Js.Bind(year); var m = Js.Bind(month);
        List<Row> Load(string kind)
        {
            var (rt, ct) = Table[kind];
            var rows = _db.All($"SELECT * FROM {rt} WHERE year = ? AND month = ? ORDER BY sort, id", y, m);
            var cells = _db.All($"SELECT c.* FROM {ct} c JOIN {rt} r ON r.id = c.row_id WHERE r.year = ? AND r.month = ?", y, m);
            var byRow = new Dictionary<string, JsMap<object?>>(StringComparer.Ordinal);
            foreach (var c in cells)
            {
                var rk = Js.Key(c.Val("row_id"));
                if (!byRow.TryGetValue(rk, out var map)) byRow[rk] = map = new JsMap<object?>();
                map[Js.Key(c.Val("day"))] = CellJson(c);
            }
            return rows.Select(r => r.Clone().With("cells",
                byRow.TryGetValue(Js.Key(r.Val("id")), out var mp) ? mp.ToJson(v => v) : new Dictionary<string, object?>())).ToList();
        }
        var income = Load("income");
        var cust = _customers.GetMany(income.Select(r => r.LongN("customer_id")));
        foreach (var r in income)
        {
            var cid = r.LongN("customer_id");
            var name = cid is long id && cust.TryGetValue(id, out var c) ? c.Str("name") : "";
            r["customer_name"] = name != "" ? name : r.Val("renter_name");
        }
        return new { year = Js.Out(year), month = Js.Out(month), days = DaysIn(year, month), cars = ListCars(), income, expense = Load("expense") };
    }

    public object NextSort(string kind, double year, double month) =>
        J.Num(J.NumOr0(_db.Get($"SELECT MAX(sort) AS m FROM {Table[kind].rows} WHERE year = ? AND month = ?", Js.Bind(year), Js.Bind(month))?.Val("m")) + 1);

    static object? SortArg(JsonObject data, Func<object> next) => J.Get(data, "sort") is { } n ? (J.ToPlain(n) is { } p ? (n is JsonValue ? p : Js.Stringify(n)) : next()) : next();

    public Row? AddIncomeRow(double year, double month, JsonObject data)
    {
        var r = _db.Run("INSERT INTO income_rows (year, month, sort) VALUES (?, ?, ?)", Js.Bind(year), Js.Bind(month), SortArg(data, () => NextSort("income", year, month)));
        return UpdateIncomeRow(r.LastInsertRowid, data);
    }

    /// <summary>v === '' || v == null ? null : Number(String(v).replace(/,/g, '')) || null</summary>
    internal static object? RateOrNull(JsonNode? v)
    {
        var p = J.ToPlain(v);
        if (p is null or "") return null;
        var d = J.NumNoComma(v);
        return Js.Truthy(d) ? J.Num(d) : null;
    }

    public Row? UpdateIncomeRow(double id, JsonObject data)
    {
        var row = _db.Get("SELECT * FROM income_rows WHERE id = ?", Js.Bind(id)) ?? throw new Exception("ไม่พบแถว");
        var next = row.Clone();
        if (J.Has(data, "car_id"))
        {
            var v = J.Get(data, "car_id");
            next["car_id"] = J.Truthy(v) ? Js.Bind(J.Number(v)) : null;
            if (J.Truthy(next["car_id"]))
            {
                var car = _db.Get("SELECT default_rate FROM cars WHERE id = ?", next["car_id"]);
                if (car is not null && next["rate"] is null && !J.Has(data, "rate")) next["rate"] = car.Val("default_rate");
            }
        }
        if (J.Has(data, "renter_name"))
        {
            var p = ParseRenter(J.Get(data, "renter_name"));
            next["renter_name"] = p.Name;
            next["customer_id"] = p.Name != "" ? _customers.FindOrCreateByName(p.Name)!.Val("id") : null;
            if (J.Truthy(next["customer_id"])) _customers.AddGroup(next.LongN("customer_id"), "rental");
            if (p.Rate is not null && !J.Has(data, "rate")) next["rate"] = J.Num(p.Rate.Value);
        }
        if (J.Has(data, "customer_id") && !J.Has(data, "renter_name"))
        {
            var v = J.Get(data, "customer_id");
            var c = J.Truthy(v) && Js.WholeId(J.Number(v)) is long cid ? _customers.Get(cid) : null;
            next["customer_id"] = c?.Val("id");
            next["renter_name"] = c is null ? "" : c.Val("name") ?? "";
        }
        if (J.Has(data, "rate")) next["rate"] = RateOrNull(J.Get(data, "rate"));
        foreach (var k in new[] { "deposit", "note" }) if (J.Has(data, k)) next[k] = J.Trim(J.Get(data, k));
        if (J.Has(data, "sort")) next["sort"] = J.Num(J.NumOr0(J.Get(data, "sort")));
        _db.Run("UPDATE income_rows SET car_id=?, customer_id=?, renter_name=?, rate=?, deposit=?, note=?, sort=? WHERE id=?",
            next["car_id"], next["customer_id"], next["renter_name"], next["rate"], next["deposit"], next["note"], next["sort"], Js.Bind(id));
        return GetRow("income", id);
    }

    public Row? AddExpenseRow(double year, double month, JsonObject data)
    {
        var r = _db.Run("INSERT INTO expense_rows (year, month, sort) VALUES (?, ?, ?)", Js.Bind(year), Js.Bind(month), SortArg(data, () => NextSort("expense", year, month)));
        return UpdateExpenseRow(r.LastInsertRowid, data);
    }

    public Row? UpdateExpenseRow(double id, JsonObject data)
    {
        var row = _db.Get("SELECT * FROM expense_rows WHERE id = ?", Js.Bind(id)) ?? throw new Exception("ไม่พบแถว");
        var next = row.Clone();
        if (J.Has(data, "car_id"))
        {
            var v = J.Get(data, "car_id");
            next["car_id"] = J.Truthy(v) ? Js.Bind(J.Number(v)) : null;
            if (J.Truthy(next["car_id"]) && !J.Truthy(next["description"]) && !J.Has(data, "description"))
            {
                var ct = _db.Get("SELECT cost_type FROM cars WHERE id = ?", next["car_id"])?.Val("cost_type");
                next["description"] = J.Truthy(ct) ? ct : "";
                next["recurring"] = 1L;
            }
        }
        foreach (var k in new[] { "description", "note" }) if (J.Has(data, k)) next[k] = J.Trim(J.Get(data, k));
        if (J.Has(data, "recurring")) next["recurring"] = J.Truthy(J.Get(data, "recurring")) ? 1L : 0L;
        if (J.Has(data, "sort")) next["sort"] = J.Num(J.NumOr0(J.Get(data, "sort")));
        _db.Run("UPDATE expense_rows SET car_id=?, description=?, recurring=?, note=?, sort=? WHERE id=?",
            next["car_id"], next["description"], next["recurring"], next["note"], next["sort"], Js.Bind(id));
        return GetRow("expense", id);
    }

    public Row? GetRow(string kind, double id)
    {
        var (rt, ct) = Table[kind];
        var row = _db.Get($"SELECT * FROM {rt} WHERE id = ?", Js.Bind(id));
        if (row is null) return null;
        var cells = new JsMap<object?>();
        foreach (var c in _db.All($"SELECT * FROM {ct} WHERE row_id = ?", Js.Bind(id))) cells[Js.Key(c.Val("day"))] = CellJson(c);
        row["cells"] = cells.ToJson(v => v);
        if (kind == "income")
        {
            var name = J.Truthy(row.Val("customer_id")) ? _customers.Get(row.Long("customer_id"))?.Str("name") ?? "" : "";
            row["customer_name"] = name != "" ? name : row.Val("renter_name");
        }
        return row;
    }

    public void DeleteRow(string kind, double id) => _db.Run($"DELETE FROM {Table[kind].rows} WHERE id = ?", Js.Bind(id));

    static double NumProp(JsonNode? ch, string k) =>
        ch is JsonObject o && o.TryGetPropertyValue(k, out var v) ? J.Number(v) : double.NaN;

    /// <summary>changes: [{ row_id, day, value }] -> number of cells written.</summary>
    public long SetCells(string kind, IEnumerable<JsonNode?> changes)
    {
        var (rt, ct) = Table[kind];
        return _db.Tx(() =>
        {
            long n = 0;
            var touched = new List<double>();
            foreach (var ch in changes)
            {
                if (ch is null) throw new Exception("Cannot read properties of null (reading 'day')");
                double day = NumProp(ch, "day"), rowId = NumProp(ch, "row_id");
                if (!(day >= 1 && day <= 31) || _db.Get($"SELECT 1 FROM {rt} WHERE id = ?", Js.Bind(rowId)) is null) continue;
                var v = ParseCell(ch is JsonObject o ? J.Get(o, "value") : null);
                if (v is not null)
                    _db.Upsert(ct, [("row_id", Js.Bind(rowId)), ("day", Js.Bind(day))], ("amount", v.Amount is double a ? J.Num(a) : null), ("mark", v.Mark));
                else _db.Run($"DELETE FROM {ct} WHERE row_id = ? AND day = ?", Js.Bind(rowId), Js.Bind(day));
                if (!touched.Contains(rowId)) touched.Add(rowId);
                n++;
            }
            if (kind == "expense") foreach (var rowId in touched) WriteBackHistory(rowId);
            return n;
        });
    }

    // ---------- one amount entered in the popup of the month page ----------
    static (int y, int m, int d, double amount) EntryArgs(JsonObject b)
    {
        if (!DateOnly.TryParseExact(J.Str(J.Get(b, "date")), "yyyy-MM-dd", Inv, DateTimeStyles.None, out var d) || d.Year is < 2000 or > 2200) throw new Exception("วันที่ไม่ถูกต้อง");
        var amount = J.NumNoComma(J.Get(b, "amount"));
        if (!J.IsNum(amount) || J.Round2(amount) <= 0) throw new Exception("ยอดเงินต้องมากกว่า 0");
        return (d.Year, d.Month, d.Day, J.Round2(amount));
    }

    long? EntryCar(JsonObject b)
    {
        var v = J.Get(b, "car_id");
        if (!J.Truthy(v)) return null;
        return _db.Get("SELECT id FROM cars WHERE id = ?", Js.Bind(J.Number(v)))?.Long("id") ?? throw new Exception("ไม่พบรถ");
    }

    /// <summary>{ car_id, row_id?, date, amount }: adds to the cell of that day. The car's row is created when the month has none;
    /// row_id says which one when the car has several (the renter changed during the month).</summary>
    public object AddIncomeEntry(JsonObject b)
    {
        var (y, m, d, amount) = EntryArgs(b);
        return _db.Tx(() =>
        {
            var car = EntryCar(b) ?? throw new Exception("เลือกรถก่อน");
            var rows = _db.All("SELECT id FROM income_rows WHERE year = ? AND month = ? AND car_id = ? ORDER BY sort, id", y, m, car);
            var want = J.NumOr0(J.Get(b, "row_id"));
            long id;
            if (want != 0) id = rows.FirstOrDefault(r => r.Long("id") == want)?.Long("id") ?? throw new Exception("ไม่พบแถวของรถคันนี้ในเดือนที่เลือก");
            else if (rows.Count > 1) throw new Exception("รถคันนี้มีผู้เช่าหลายคนในเดือนนี้ เลือกผู้เช่าก่อน");
            else id = rows.Count == 1 ? rows[0].Long("id") : AddIncomeRow(y, m, new JsonObject { ["car_id"] = car })!.Long("id");
            if (_db.Run("UPDATE income_cells SET amount = ROUND(COALESCE(amount, 0) + ?, 2), mark = NULL WHERE row_id = ? AND day = ?", J.Num(amount), id, d).Changes == 0)
                _db.Run("INSERT INTO income_cells (row_id, day, amount) VALUES (?, ?, ?)", id, d, J.Num(amount));
            return (object)new { row_id = id, year = y, month = m, created = rows.Count == 0 };
        });
    }

    /// <summary>{ car_id?, date, amount, description, note }: fills the car's row for the same item (e.g. the empty ค่างวด row of a template)
    /// when that day is free, otherwise adds a row. Rows made from a car history record are left alone.</summary>
    public sealed record ExpenseEntry(long row_id, int year, int month, bool created, int day);
    public ExpenseEntry AddExpenseEntry(JsonObject b)
    {
        var (y, m, d, amount) = EntryArgs(b);
        string desc = J.Trim(J.Get(b, "description")), note = J.Trim(J.Get(b, "note"));
        if (desc == "") throw new Exception("กรอกรายการค่าใช้จ่ายก่อน");
        return _db.Tx(() =>
        {
            var car = EntryCar(b);
            var row = _db.All(@"SELECT r.id, r.note, (SELECT COUNT(*) FROM expense_cells WHERE row_id = r.id) AS used FROM expense_rows r
                WHERE r.year = ? AND r.month = ? AND (r.car_id = ? OR (r.car_id IS NULL AND ? IS NULL)) AND r.description = ? AND r.source IS NULL
                AND NOT EXISTS (SELECT 1 FROM expense_cells c WHERE c.row_id = r.id AND c.day = ?) ORDER BY r.sort, r.id", y, m, car, car, desc, d)
                .FirstOrDefault(r => note == "" || r.Str("note") == note || (r.Str("note") == "" && r.Long("used") == 0));
            long id;
            if (row is null) id = AddExpenseRow(y, m, new JsonObject { ["car_id"] = car, ["description"] = desc, ["note"] = note, ["recurring"] = false })!.Long("id");
            else
            {
                id = row.Long("id");
                if (note != "") _db.Run("UPDATE expense_rows SET note = ? WHERE id = ?", note, id);
            }
            _db.Run("INSERT INTO expense_cells (row_id, day, amount) VALUES (?, ?, ?)", id, d, J.Num(amount));
            return new ExpenseEntry(id, (int)y, (int)m, row is null, (int)d);
        });
    }

    static readonly Regex ColorKey = new(@"^(d([1-9]|[12]\d|3[01])|[a-z_]{1,20})$");
    static readonly Regex ColorValue = new(@"^#[0-9a-fA-F]{6}$");

    /// <summary>changes: [{ row_id, key, color }] (color "" clears) -> number of cells changed.</summary>
    public long SetColors(string kind, IEnumerable<JsonNode?> changes)
    {
        var rt = Table[kind].rows;
        return _db.Tx(() =>
        {
            long n = 0;
            var rows = new Dictionary<double, JsonObject>();
            foreach (var ch in changes)
            {
                if (ch is not JsonObject o) continue;
                var rowId = NumProp(ch, "row_id");
                var key = J.Get(o, "key")?.ToString() ?? "";
                var color = (J.Get(o, "color")?.ToString() ?? "").Trim();
                if (!ColorKey.IsMatch(key) || (color != "" && !ColorValue.IsMatch(color))) continue;
                if (!rows.TryGetValue(rowId, out var map))
                {
                    var row = _db.Get($"SELECT colors FROM {rt} WHERE id = ?", Js.Bind(rowId));
                    if (row is null) continue;
                    var s = row.Val("colors") as string;
                    map = (string.IsNullOrEmpty(s) ? null : Js.Parse(s) as JsonObject) ?? new JsonObject();
                    rows[rowId] = map;
                }
                if (color == "") map.Remove(key); else map[key] = color.ToLowerInvariant();
                n++;
            }
            foreach (var (rowId, map) in rows)
                _db.Run($"UPDATE {rt} SET colors = ? WHERE id = ?", map.Count == 0 ? null : map.ToJsonString(), Js.Bind(rowId));
            return n;
        });
    }

    // an expense row made from a car history record (tax/insurance/maintenance): copy the sheet total back to the record
    public void WriteBackHistory(double rowId)
    {
        var src = _db.Get("SELECT source FROM expense_rows WHERE id = ?", Js.Bind(rowId))?.Val("source");
        var parts = (J.Truthy(src) ? J.Str(src) : "").Split(':');
        if (!CarHistory.AmountColumn.TryGetValue(parts[0], out var target)) return;
        var total = _db.Get("SELECT SUM(amount) AS t FROM expense_cells WHERE row_id = ? AND amount IS NOT NULL", Js.Bind(rowId))!.Val("t");
        var recId = parts.Length > 1 ? J.Number(parts[1]) : double.NaN;
        _db.Run($"UPDATE {target.table} SET {target.column} = ? WHERE id = ?", total, Js.Bind(recId));
    }

    // Start a new month from the previous one: same cars/renters/rates, and recurring expenses with their amounts.
    // Rows that only hold a car (AddTemplate, AddCarsToYear) are filled in instead of added again.
    public object CopyFromPrevious(double year, double month)
    {
        double py = month == 1 ? year - 1 : year, pm = month == 1 ? 12 : month - 1;
        var days = DaysIn(year, month);
        return _db.Tx(() =>
        {
            // blank = a car and nothing typed yet
            List<Row> blankInc = [], blankExp = [];

            foreach (var r in _db.All("SELECT * FROM income_rows r WHERE year=? AND month=? AND NOT EXISTS (SELECT 1 FROM income_cells c WHERE c.row_id = r.id)", Js.Bind(year), Js.Bind(month)))
                if (r.Val("car_id") is not null && r.Val("customer_id") is null && r.Str("renter_name") + r.Str("deposit") + r.Str("note") == "") blankInc.Add(r);
            foreach (var r in _db.All("SELECT * FROM expense_rows r WHERE year=? AND month=? AND recurring = 1 AND NOT EXISTS (SELECT 1 FROM expense_cells c WHERE c.row_id = r.id)", Js.Bind(year), Js.Bind(month)))
                if (r.Val("car_id") is not null && r.Str("note") == "") blankExp.Add(r);
            var rows = _db.ScalarLong("SELECT (SELECT COUNT(*) FROM income_rows WHERE year=? AND month=?) + (SELECT COUNT(*) FROM expense_rows WHERE year=? AND month=?)", Js.Bind(year), Js.Bind(month), Js.Bind(year), Js.Bind(month));
            if (rows > blankInc.Count + blankExp.Count) throw new Exception("เดือนนี้มีข้อมูลแล้ว คัดลอกได้เฉพาะเดือนที่ว่าง หรือมีแต่รายชื่อรถ");
            Row? Take(List<Row> blank, Func<Row, bool> same) { var hit = blank.FirstOrDefault(same); if (hit is not null) blank.Remove(hit); return hit; }

            var inc = _db.All("SELECT * FROM income_rows WHERE year=? AND month=? ORDER BY sort, id", Js.Bind(py), Js.Bind(pm));
            foreach (var r in inc)
                if (Take(blankInc, b => r.LongN("car_id") is long car && b.LongN("car_id") == car) is { } b)
                    _db.Run("UPDATE income_rows SET customer_id = ?, renter_name = ?, rate = ?, deposit = ?, sort = ? WHERE id = ?",
                        r.Val("customer_id"), r.Val("renter_name"), r.Val("rate"), r.Val("deposit"), r.Val("sort"), b.Val("id"));
                else _db.Run("INSERT INTO income_rows (year, month, car_id, customer_id, renter_name, rate, deposit, note, sort) VALUES (?,?,?,?,?,?,?,?,?)",
                    Js.Bind(year), Js.Bind(month), r.Val("car_id"), r.Val("customer_id"), r.Val("renter_name"), r.Val("rate"), r.Val("deposit"), "", r.Val("sort"));
            var exp = _db.All("SELECT * FROM expense_rows WHERE year=? AND month=? AND recurring = 1 ORDER BY sort, id", Js.Bind(py), Js.Bind(pm));
            foreach (var r in exp)
            {
                long id;
                if (Take(blankExp, b => r.LongN("car_id") is long car && b.LongN("car_id") == car && b.Str("description") == r.Str("description")) is { } b)
                {
                    id = b.Long("id");
                    _db.Run("UPDATE expense_rows SET sort = ? WHERE id = ?", r.Val("sort"), id);
                }
                else id = _db.Run("INSERT INTO expense_rows (year, month, car_id, description, recurring, note, sort) VALUES (?,?,?,?,1,?,?)",
                    Js.Bind(year), Js.Bind(month), r.Val("car_id"), r.Val("description"), "", r.Val("sort")).LastInsertRowid;
                // days past the end of a shorter month are added up on its last day
                foreach (var g in _db.All("SELECT * FROM expense_cells WHERE row_id = ? AND amount IS NOT NULL ORDER BY day", r.Val("id")).GroupBy(c => Math.Min(c.Dbl("day"), days)))
                    _db.Run("INSERT INTO expense_cells (row_id, day, amount) VALUES (?,?,?)", id, Js.Bind(g.Key), g.Sum(c => c.Dbl("amount")));
            }
            return (object)new { income = inc.Count, expense = exp.Count, from = new { year = Js.Out(py), month = Js.Out(pm) } };
        });
    }

    /// <summary>
    /// Start a month with the car rows only (no renters, deposits or amounts), taken from the latest earlier month that has cars
    /// (any year), or from the car list when there is none. Cars already in the month are skipped, so it is safe to run again.
    /// </summary>
    public object AddTemplate(double year, double month)
    {
        var y = Js.Bind(year); var m = Js.Bind(month);
        return _db.Tx(() =>
        {
            var src = _db.Get(@"SELECT TOP 1 year, month FROM (SELECT year, month, car_id FROM income_rows UNION ALL SELECT year, month, car_id FROM expense_rows) x
                                WHERE car_id IS NOT NULL AND year * 12 + month < ? ORDER BY year DESC, month DESC", Js.Bind(year * 12 + month));
            List<Row> inc, exp;
            if (src is null)
            {
                inc = _db.All("SELECT id AS car_id, default_rate FROM cars WHERE active = 1 ORDER BY sort, id");
                exp = _db.All("SELECT id AS car_id, cost_type AS description FROM cars WHERE active = 1 ORDER BY sort, id");
            }
            else
            {
                inc = _db.All(@"SELECT r.car_id, c.default_rate FROM income_rows r JOIN cars c ON c.id = r.car_id
                                WHERE r.year = ? AND r.month = ? AND c.active = 1 ORDER BY r.sort, r.id", src.Val("year"), src.Val("month"));
                // monthly items only (ค่างวด/ค่าเช่าช่วง), not one-off repairs; cars no longer rented out can still have instalments
                exp = _db.All(@"SELECT r.car_id, r.description FROM expense_rows r JOIN cars c ON c.id = r.car_id
                                WHERE r.year = ? AND r.month = ? AND r.recurring = 1 ORDER BY r.sort, r.id", src.Val("year"), src.Val("month"));
            }
            long ni = 0, ne = 0;
            foreach (var r in inc)
            {
                if (_db.Get("SELECT 1 FROM income_rows WHERE year = ? AND month = ? AND car_id = ?", y, m, r.Val("car_id")) is not null) continue;
                _db.Run("INSERT INTO income_rows (year, month, car_id, rate, sort) VALUES (?,?,?,?,?)", y, m, r.Val("car_id"), r.Val("default_rate"), NextSort("income", year, month));
                ni++;
            }
            foreach (var r in exp)
            {
                if (_db.Get("SELECT 1 FROM expense_rows WHERE year = ? AND month = ? AND car_id = ? AND description = ?", y, m, r.Val("car_id"), r.Val("description")) is not null) continue;
                _db.Run("INSERT INTO expense_rows (year, month, car_id, description, recurring, sort) VALUES (?,?,?,?,1,?)", y, m, r.Val("car_id"), r.Val("description"), NextSort("expense", year, month));
                ne++;
            }
            return (object)new { income = ni, expense = ne, from = src is null ? null : new { year = src.Val("year"), month = src.Val("month") } };
        });
    }

    /// <summary>
    /// Every car in use (active, in the order of the car list) gets an income row and its monthly expense row (ค่างวด/ค่าเช่าช่วง) in all
    /// 12 months. No renters or amounts. Cars that already have the row are skipped, so nothing typed changes and it is safe to run again.
    /// </summary>
    public object AddCarsToYear(double year)
    {
        var y = Js.Bind(year);
        return _db.Tx(() =>
        {
            var cars = _db.All("SELECT id, cost_type, default_rate FROM cars WHERE active = 1 ORDER BY sort, id");
            if (cars.Count == 0) throw new Exception("ยังไม่มีรถที่ใช้งาน เพิ่มรถที่หน้า รถ ก่อน");
            long ni = 0, ne = 0;
            for (var m = 1; m <= 12; m++)
            {
                var inc = _db.All("SELECT car_id FROM income_rows WHERE year = ? AND month = ? AND car_id IS NOT NULL", y, m).Select(r => r.Long("car_id")).ToHashSet();
                var exp = _db.All("SELECT r.car_id FROM expense_rows r JOIN cars c ON c.id = r.car_id WHERE r.year = ? AND r.month = ? AND (r.recurring = 1 OR r.description = c.cost_type)", y, m).Select(r => r.Long("car_id")).ToHashSet();
                foreach (var c in cars)
                {
                    var id = c.Long("id");
                    if (!inc.Contains(id))
                    {
                        // the rent last used for the car
                        var rate = _db.Get("SELECT TOP 1 rate FROM income_rows WHERE car_id = ? AND rate IS NOT NULL AND year * 12 + month < ? ORDER BY year DESC, month DESC, id DESC", id, Js.Bind(year * 12 + m))?.Val("rate") ?? c.Val("default_rate");
                        _db.Run("INSERT INTO income_rows (year, month, car_id, rate, sort) VALUES (?,?,?,?,?)", y, m, id, rate, NextSort("income", year, m));
                        ni++;
                    }
                    if (!exp.Contains(id))
                    {
                        _db.Run("INSERT INTO expense_rows (year, month, car_id, description, recurring, sort) VALUES (?,?,?,?,1,?)", y, m, id, c.Str("cost_type"), NextSort("expense", year, m));
                        ne++;
                    }
                }
            }
            return (object)new { cars = cars.Count, income = ni, expense = ne };
        });
    }

    // ---------- year summary (like sheet "2569") ----------
    static void AddAt(List<double> arr, long index, double v)
    {
        if (index < 0) return; // arr[-1] is a plain property, not serialised
        while (arr.Count <= index) arr.Add(double.NaN); // holes -> undefined (+= gives NaN -> null in JSON)
        arr[(int)index] += v;
    }
    static List<double> Empty() => [.. Enumerable.Repeat(0.0, 12)];
    static object ArrJson(List<double> a) => a.Select(Js.Out).ToList();

    public object GetSummary(double year)
    {
        var y = Js.Bind(year);
        var income = new JsMap<List<double>>();
        var expense = new JsMap<List<double>>();
        var general = new JsMap<List<double>>();
        foreach (var r in _db.All(@"SELECT r.month, r.car_id, SUM(c.amount) AS total FROM income_rows r JOIN income_cells c ON c.row_id = r.id
                                  WHERE r.year = ? AND c.amount IS NOT NULL GROUP BY r.month, r.car_id ORDER BY r.month, r.car_id", y))
            AddAt(income.GetOrAdd(Js.Key(r.Val("car_id") ?? 0L), Empty), r.Long("month") - 1, r.Dbl("total"));
        foreach (var r in _db.All(@"SELECT r.month, r.car_id, r.description, SUM(c.amount) AS total FROM expense_rows r JOIN expense_cells c ON c.row_id = r.id
                                  WHERE r.year = ? AND c.amount IS NOT NULL GROUP BY r.month, r.car_id, r.description ORDER BY r.month, r.car_id, r.description", y))
        {
            if (J.Truthy(r.Val("car_id"))) AddAt(expense.GetOrAdd(Js.Key(r.Val("car_id")), Empty), r.Long("month") - 1, r.Dbl("total"));
            else AddAt(general.GetOrAdd(J.Truthy(r.Val("description")) ? r.Str("description") : "อื่นๆ", Empty), r.Long("month") - 1, r.Dbl("total"));
        }
        var usedIds = income.Keys.Concat(expense.Keys).Select(k => J.Number(k)).ToHashSet();
        var cars = ListCars().Where(c => c.Truthy("active") || usedIds.Contains(c.Dbl("id"))).ToList();
        // per-car expense detail by description, for drill-down
        var detail = _db.All(@"SELECT r.car_id, r.description, r.month, SUM(c.amount) AS total FROM expense_rows r JOIN expense_cells c ON c.row_id = r.id
                                 WHERE r.year = ? AND r.car_id IS NOT NULL AND c.amount IS NOT NULL GROUP BY r.car_id, r.description, r.month ORDER BY r.car_id, r.description, r.month", y);
        return new
        {
            year = Js.Out(year), cars,
            income = income.ToJson(ArrJson), expense = expense.ToJson(ArrJson), general = general.ToJson(ArrJson), detail,
        };
    }

    public IEnumerable<CustomerUsage> CustomerUsage(long customerId)
    {
        var n = _db.ScalarLong("SELECT COUNT(*) AS n FROM income_rows WHERE customer_id = ?", customerId);
        return [new CustomerUsage("rental", "รถเช่า (แถวรายได้)", n)];
    }
}
