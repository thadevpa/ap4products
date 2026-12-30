// Per-car history: tax renewals (ประวัติการต่อภาษี), insurance / พ.ร.บ. (ประวัติประกัน) and maintenance (ประวัติการบำรุงรักษา).
// Each record with a date and an amount can be posted as an expense row on the month sheet of that date
// (expense_rows.source = '<kind>:<id>'). Editing the record moves/updates that row; editing the amount on the
// sheet writes it back to the record (see RentalService.SetCells); deleting the row on the sheet just unlinks it.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rental;

public static class CarHistory
{
    /// <summary>amount column of each history table, for writing sheet edits back (RentalService.SetCells)</summary>
    public static readonly Dictionary<string, (string table, string column)> AmountColumn = new(StringComparer.Ordinal)
    {
        ["taxes"] = ("car_taxes", "amount"), ["insurances"] = ("car_insurances", "premium"), ["maintenance"] = ("car_maintenance", "amount"),
    };

    public static readonly string[] MaintKinds = ["เช็คระยะ", "เปลี่ยนน้ำมันเครื่อง", "ยาง", "แบตเตอรี่", "เบรก", "แอร์", "ซ่อม", "ทำสี/เคลมตัวถัง", "ล้าง/ดูแลรถ", "อื่นๆ"];

    static readonly Regex IntStrip = new(@"[,\s]");

    // const date = v => (isDate(String(v ?? '').trim()) ? String(v).trim() : '');
    static object? Date(JsonNode? v) { var s = J.Trim(v); return Js.IsoRx.IsMatch(s) ? s : ""; }
    static object? Text(JsonNode? v) => J.Trim(v);
    static object? Money(JsonNode? v) => J.MoneyOrNull(v) is double d ? J.Num(d) : null;
    // parseInt(String(v ?? '').replace(/[,\s]/g, ''), 10), kept only when finite and >= 0
    static object? Int(JsonNode? v)
    {
        var s = IntStrip.Replace(J.Str(v), "");
        int i = 0; var neg = false;
        if (i < s.Length && s[i] is '+' or '-') { neg = s[i] == '-'; i++; }
        var start = i;
        while (i < s.Length && s[i] is >= '0' and <= '9') i++;
        if (i == start) return null;
        var d = double.Parse(s[start..i], System.Globalization.CultureInfo.InvariantCulture);
        if (neg) d = -d;
        return double.IsFinite(d) && d >= 0 ? J.Num(d) : null;
    }
    static string Join(string sep, params object?[] parts) => string.Join(sep, parts.Where(J.Truthy).Select(J.Str));

    sealed record Kind(string Table, string Order, (string name, Func<JsonNode?, object?> conv)[] Fields,
        Func<Row, object?> ExpDate, Func<Row, object?> ExpAmount, Func<Row, object?> Desc, Func<Row, string> Note);

    static readonly Dictionary<string, Kind> Kinds = new(StringComparer.Ordinal)
    {
        ["taxes"] = new("car_taxes", "t.expiry_date DESC, t.paid_date DESC, t.id DESC",
            [("paid_date", Date), ("expiry_date", Date), ("amount", Money), ("note", Text)],
            r => r.Val("paid_date"), r => r.Val("amount"), _ => "ภาษี",
            r => J.Truthy(r.Val("expiry_date")) ? $"ต่อภาษี ถึง {r.Str("expiry_date")}" : "ต่อภาษี"),
        ["insurances"] = new("car_insurances", "t.end_date DESC, t.start_date DESC, t.id DESC",
            [
                ("kind", v => J.ToPlain(v) is string s && (s == "ประกันภัย" || s == "พ.ร.บ.") ? s : "ประกันภัย"),
                ("company", Text), ("policy_no", Text), ("coverage", Text), ("start_date", Date), ("end_date", Date),
                ("premium", Money), ("sum_insured", Money), ("note", Text),
            ],
            r => r.Val("start_date"), r => r.Val("premium"),
            r => r.Val("kind") is "พ.ร.บ." ? "พ.ร.บ." : "ประกัน",
            r => Join(" ", r.Val("company"), r.Val("coverage"))),
        ["maintenance"] = new("car_maintenance", "t.service_date DESC, t.id DESC",
            [
                ("service_date", Date),
                ("kind", v => J.ToPlain(v) is string s && MaintKinds.Contains(s) ? s : (J.Trim(v) is { Length: > 0 } t ? t : "อื่นๆ")),
                ("mileage", Int), ("garage", Text), ("description", Text), ("amount", Money), ("next_date", Date), ("next_mileage", Int), ("note", Text),
            ],
            r => r.Val("service_date"), r => r.Val("amount"), r => r.Val("kind"),
            r => { var s = Join(" · ", r.Val("description"), r.Val("garage")); return s.Length > 200 ? s[..200] : s; }),
    };

    static Kind KindOf(string name) => Kinds.TryGetValue(name, out var k) ? k : throw new Exception("ประเภทไม่ถูกต้อง");

    static Dictionary<string, object?> Pick(Kind k, JsonObject body, bool all)
    {
        var f = new Dictionary<string, object?>();
        foreach (var (name, conv) in k.Fields) if (all || J.Has(body, name)) f[name] = conv(J.Get(body, name));
        return f;
    }

    static string Select(Kind k, string name) => $@"SELECT t.*, e.id AS expense_id, e.year AS expense_year, e.month AS expense_month
    FROM {k.Table} t LEFT JOIN expense_rows e ON e.source = CONCAT('{name}:', t.id)";

    /// <summary>Wanted state of the linked expense row: Keep (undefined), Auto, On (true), Off (false).</summary>
    enum Want { Keep, Auto, On, Off }

    public static void Setup(ModuleContext ctx, VatReport vat)
    {
        var db = ctx.Db;
        var r = ctx.Router;

        List<Row> List(string name, double carId) { var k = Kinds[name]; return db.All($"{Select(k, name)} WHERE t.car_id = ? ORDER BY {k.Order}", Js.Bind(carId)); }
        Row? GetOne(string name, double id) => db.Get($"{Select(Kinds[name], name)} WHERE t.id = ?", Js.Bind(id));

        void RemoveExpense(string source)
        {
            var row = db.Get("SELECT id FROM expense_rows WHERE source = ?", source);
            if (row is not null) { db.Run("DELETE FROM expense_cells WHERE row_id = ?", row.Val("id")); db.Run("DELETE FROM expense_rows WHERE id = ?", row.Val("id")); }
        }

        // want: On = post/update the expense row, Off = remove it, Keep = keep the current state,
        // Auto = post it when the record has a date and an amount
        void SyncExpense(string name, Row rec, Want want)
        {
            var spec = Kinds[name];
            var source = $"{name}:{rec.Str("id")}";
            var ex = db.Get("SELECT * FROM expense_rows WHERE source = ?", source);
            object? d = spec.ExpDate(rec), amt = spec.ExpAmount(rec);
            var on = want switch
            {
                Want.Keep => ex is not null,
                Want.Auto => Js.IsDateCoerced(d) && J.Truthy(amt),
                Want.On => true,
                _ => false,
            };
            if (!on) { RemoveExpense(source); return; }
            if (!Js.IsDateCoerced(d)) throw new Exception("ต้องระบุวันที่ก่อน จึงจะบันทึกเป็นรายจ่ายได้");
            if (!J.Truthy(amt)) throw new Exception("ต้องระบุจำนวนเงินก่อน จึงจะบันทึกเป็นรายจ่ายได้");
            var parts = J.Str(d).Split('-').Select(p => J.Number(p)).ToArray();
            double y = parts[0], m = parts[1], day = parts[2];
            object? rowId;
            if (ex is not null)
            {
                rowId = ex.Val("id");
                db.Run("UPDATE expense_rows SET year = ?, month = ?, car_id = ?, description = ?, note = ? WHERE id = ?",
                    Js.Bind(y), Js.Bind(m), rec.Val("car_id"), spec.Desc(rec), spec.Note(rec), ex.Val("id"));
                db.Run("DELETE FROM expense_cells WHERE row_id = ?", ex.Val("id"));
            }
            else
            {
                var sort = J.NumOr0(db.Get("SELECT MAX(sort) AS m FROM expense_rows WHERE year = ? AND month = ?", Js.Bind(y), Js.Bind(m))?.Val("m")) + 1;
                rowId = db.Run("INSERT INTO expense_rows (year, month, car_id, description, recurring, note, sort, source) VALUES (?,?,?,?,0,?,?,?)",
                    Js.Bind(y), Js.Bind(m), rec.Val("car_id"), spec.Desc(rec), spec.Note(rec), J.Num(sort), source).LastInsertRowid;
            }
            db.Run("INSERT INTO expense_cells (row_id, day, amount) VALUES (?, ?, ?)", rowId, Js.Bind(day), amt);
        }

        Want WantOf(JsonObject body, Want dflt) => J.Has(body, "to_expense") ? (J.Truthy(J.Get(body, "to_expense")) ? Want.On : Want.Off) : dflt;

        // everything the car detail page needs in one call
        r.Get("/cars/{id}/history", req =>
        {
            var id = req.ParamNum("id");
            return new { taxes = List("taxes", id), insurances = List("insurances", id), maintenance = List("maintenance", id), maint_kinds = MaintKinds };
        });
        r.Post("/cars/{id}/{kind}", req =>
        {
            var name = req.Param("kind");
            var k = KindOf(name);
            var carId = req.ParamNum("id");
            if (db.Get("SELECT id FROM cars WHERE id = ?", Js.Bind(carId)) is null) throw new Exception("ไม่พบรถ");
            var body = req.Body;
            var f = Pick(k, body, true);
            var keys = f.Keys.ToList();
            return db.Tx(() =>
            {
                var id = db.Run($"INSERT INTO {k.Table} (car_id, {string.Join(",", keys)}) VALUES (?, {Db.Marks(keys.Count)})",
                    [Js.Bind(carId), .. keys.Select(c => f[c])]).LastInsertRowid;
                SyncExpense(name, db.Get($"SELECT * FROM {k.Table} WHERE id = ?", id)!, WantOf(body, Want.Auto));
                // VAT of the expense, typed in the month sheet's popup
                if (J.Get(body, "expense_vat") is JsonObject ev && db.Get("SELECT x.row_id, x.day FROM expense_rows r JOIN expense_cells x ON x.row_id = r.id WHERE r.source = ?", $"{name}:{id}") is { } cell)
                    vat.AddWithExpense(cell.Dbl("row_id"), cell.Dbl("day"), ev);
                return (object?)GetOne(name, id);
            });
        });
        r.Put("/car-history/{kind}/{id}", req =>
        {
            var name = req.Param("kind");
            var k = KindOf(name);
            var id = req.ParamNum("id");
            var body = req.Body;
            var f = Pick(k, body, false);
            var keys = f.Keys.ToList();
            return db.Tx(() =>
            {
                if (keys.Count > 0) db.Run($"UPDATE {k.Table} SET {string.Join(", ", keys.Select(c => $"{c} = ?"))} WHERE id = ?", [.. keys.Select(c => f[c]), Js.Bind(id)]);
                var rec = db.Get($"SELECT * FROM {k.Table} WHERE id = ?", Js.Bind(id)) ?? throw new Exception("ไม่พบรายการ");
                SyncExpense(name, rec, WantOf(body, Want.Keep));
                return (object?)GetOne(name, id);
            });
        });
        r.Delete("/car-history/{kind}/{id}", req =>
        {
            var name = req.Param("kind");
            var k = KindOf(name);
            var id = req.ParamNum("id");
            db.Tx(() => { RemoveExpense($"{name}:{J.NumToString(id)}"); db.Run($"DELETE FROM {k.Table} WHERE id = ?", Js.Bind(id)); });
            return (object?)null;
        });
    }
}
