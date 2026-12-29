// Room rental API: buildings, rooms (+ tenant), meters, bills (invoice -> receipt), LINE, public share link.
// Port of modules/rooms/routes.js — same paths, JSON shapes, messages and semantics.
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;
using Microsoft.AspNetCore.Http;
using static Ap4.Rooms.Js;

namespace Ap4.Rooms;

internal sealed class RoomsRoutes
{
    static readonly string[] METHODS = ["เงินสด", "เช็ค", "โอนเงิน", "บัตรเครดิต"];
    static readonly string[] RENT_TYPES = ["รายเดือน", "รายวัน"];
    static readonly string[] SETTING_KEYS = ["company_name", "company_address", "company_phone", "company_tax_id", "company_branch", "seller", "logo", "stamp",
        "inv_prefix", "rc_prefix", "run_digits", "water_rate", "elec_rate", "water_min", "elec_min", "due_day",
        "pay_method", "pay_bank", "pay_account_no", "pay_account_name"];
    static readonly string[] PUBLIC_SETTING_KEYS = ["company_name", "company_address", "company_phone", "company_tax_id", "company_branch", "seller", "logo", "stamp",
        "pay_bank", "pay_account_no", "pay_account_name"];

    // JS regexes: no m flag, so $ is the very end (\z); \d is ASCII only ([0-9])
    static readonly Regex ImageSettingRx = new(@"^data:image/(png|jpe?g|gif|webp);base64,", RegexOptions.CultureInvariant);
    static readonly Regex PrefixRx = new(@"^[A-Za-z0-9\-_/]+\z", RegexOptions.CultureInvariant);
    static readonly Regex PhotoUploadRx = new(@"^data:image/(jpeg|png|webp);base64,([A-Za-z0-9+/=]+)\z", RegexOptions.CultureInvariant);
    static readonly Regex PhotoFileRx = new(@"^[0-9]{6}-r[0-9]+-(water|elec)-[a-z0-9]+\.(jpg|png|webp)\z", RegexOptions.CultureInvariant);
    static readonly Regex TokenRx = new(@"^[A-Za-z0-9_-]{20,}\z", RegexOptions.CultureInvariant);
    static readonly Regex HttpsRx = new(@"^https://", RegexOptions.CultureInvariant);
    // /\s*\(.*$/ — JS . excludes line terminators; \s includes U+FEFF
    static readonly Regex DescTailRx = new(@"[\s﻿]*\([^\n\r

]*\z", RegexOptions.CultureInvariant);

    readonly ModuleContext ctx;
    readonly Db db;
    readonly Customers customers;
    readonly Line line;
    readonly string PhotoDir;

    public RoomsRoutes(ModuleContext ctx)
    {
        this.ctx = ctx;
        db = ctx.Db;
        customers = ctx.Core.Customers;
        line = ctx.Core.Line;
        PhotoDir = Path.Combine(ctx.DataDir, "rooms", "meter-photos");
    }

    static (int y, int m) Ym(Req req)
    {
        double y = req.ParamNum("year"), m = req.ParamNum("month");
        if (!(y >= 2000 && y <= 2200) || !(m >= 1 && m <= 12)) throw new Exception("ปี/เดือนไม่ถูกต้อง");
        // JS would accept a fractional year/month here; such URLs are never produced by the frontend
        if (y != Math.Floor(y) || m != Math.Floor(m)) throw new Exception("ปี/เดือนไม่ถูกต้อง");
        return ((int)y, (int)m);
    }

    // ---------- settings ----------
    JsonObject GetSettings()
    {
        var r = db.Get("SELECT value FROM settings WHERE key = 'rooms'");
        var st = new JsonObject
        {
            ["inv_prefix"] = "RINV", ["rc_prefix"] = "RREC", ["run_digits"] = 3.0, ["water_rate"] = 18.0, ["elec_rate"] = 8.0,
            ["water_min"] = 0.0, ["elec_min"] = 0.0, ["due_day"] = 5.0, ["pay_method"] = "โอนเงิน",
        };
        if (r is not null)
            foreach (var (k, v) in J.ParseObject(r.Str("value")).ToList()) st[k] = v?.DeepClone();
        return st;
    }

    JsonObject SaveSettings(JsonObject b)
    {
        var cur = GetSettings();
        foreach (var k in SETTING_KEYS) if (b.ContainsKey(k)) cur[k] = b[k]?.DeepClone();
        foreach (var k in new[] { "logo", "stamp" })
        {
            var v = P(cur[k]);
            if (J.Truthy(v) && !ImageSettingRx.IsMatch(J.Str(v))) throw new Exception("ไฟล์รูปไม่ถูกต้อง");
            if (J.Truthy(v) && v is string s && s.Length > 1_500_000) throw new Exception("รูปใหญ่เกินไป");
        }
        foreach (var k in new[] { "inv_prefix", "rc_prefix" })
        {
            var t = Text(cur[k]);
            cur[k] = t;
            if (!PrefixRx.IsMatch(t)) throw new Exception("คำนำหน้าเลขที่ใช้ได้เฉพาะ A-Z 0-9 - _ /");
        }
        if (Str(cur["inv_prefix"]) == Str(cur["rc_prefix"])) throw new Exception("คำนำหน้าใบแจ้งหนี้และใบเสร็จต้องต่างกัน");
        var rd = Num(cur["run_digits"]); if (!J.Truthy(rd)) rd = 3;
        cur["run_digits"] = NumNode(Math.Min(Math.Max(rd, 1), 6));
        foreach (var k in new[] { "water_rate", "elec_rate", "water_min", "elec_min" })
            cur[k] = NumNode(Math.Max(Or0(NumOrNull(cur[k]) ?? 0), 0));
        var dd = Num(cur["due_day"]); if (!J.Truthy(dd)) dd = 5;
        cur["due_day"] = NumNode(Math.Min(Math.Max(Round(dd), 1), 28));
        db.Run("INSERT INTO settings (key, value) VALUES ('rooms', ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value", Stringify(cur));
        return cur;
    }

    // ---------- buildings ----------
    List<Row> ListBuildings() => db.All(@"SELECT b.*, (SELECT COUNT(*) FROM rooms r WHERE r.building_id = b.id AND r.active = 1) AS room_count
    FROM buildings b ORDER BY b.sort, b.id");

    Row? SaveBuilding(double id, JsonObject b)
    {
        var f = new Dictionary<string, object?>
        {
            ["name"] = Text(b["name"]), ["address"] = Text(b["address"]), ["water_rate"] = NumOrNull(b["water_rate"]), ["elec_rate"] = NumOrNull(b["elec_rate"]),
            ["sort"] = Or0(Num(G(b, "sort"))), ["note"] = Text(b["note"]),
        };
        if ((string)f["name"]! == "") throw new Exception("ต้องระบุชื่ออาคาร");
        var keys = f.Keys.ToList();
        if (J.Truthy(id)) db.Run($"UPDATE buildings SET {string.Join(", ", keys.Select(k => $"{k} = ?"))} WHERE id = ?", [.. keys.Select(k => f[k]), J.Num(id)]);
        else
        {
            if (b["sort"] is null || StrictStr(b["sort"]) == "") f["sort"] = J.NumOr0(db.Get("SELECT MAX(sort) AS m FROM buildings")!.Val("m")) + 1;
            id = db.Run($"INSERT INTO buildings ({string.Join(",", keys)}) VALUES ({Db.Marks(keys.Count)})", [.. keys.Select(k => f[k])]).LastInsertRowid;
        }
        return ListBuildings().FirstOrDefault(x => Eq(x.Val("id"), id));
    }

    // ---------- rooms ----------
    // effective rates: room -> building -> settings
    Row WithRates(Row r, JsonObject st)
    {
        var b = r.Truthy("building_id") ? db.Get("SELECT * FROM buildings WHERE id = ?", r.Val("building_id")) : null;
        var o = r.Clone();
        o["extras"] = J.ParseArray(r.Truthy("extras") ? r.Str("extras") : "[]");
        o["building_name"] = b is not null && b.Truthy("name") ? b.Val("name") : "";
        o["eff_water_rate"] = r.Val("water_rate") ?? b?.Val("water_rate") ?? P(st["water_rate"]);
        o["eff_elec_rate"] = r.Val("elec_rate") ?? b?.Val("elec_rate") ?? P(st["elec_rate"]);
        return o;
    }

    List<Row> ListRooms(bool all = false)
    {
        var st = GetSettings();
        var rows = db.All(@"SELECT r.* FROM rooms r JOIN buildings b ON b.id = r.building_id
      WHERE (? OR r.active = 1) AND (? IS NULL OR r.building_id = ?) ORDER BY b.sort, b.id, r.sort, r.name", all ? 1 : 0, null, null);
        var cust = customers.GetMany(rows.Select(r => r.LongN("customer_id")));
        return rows.Select(r =>
        {
            var o = WithRates(r, st);
            var c = r.Val("customer_id") is not null && cust.TryGetValue(r.Long("customer_id"), out var cr) ? cr : null;
            o["customer_name"] = c is not null && c.Truthy("name") ? c.Val("name") : "";
            o["customer_phone"] = c is not null && c.Truthy("phone") ? c.Val("phone") : "";
            return o;
        }).ToList();
    }

    Row? GetRoom(double id) => ListRooms(true).FirstOrDefault(r => Eq(r.Val("id"), id));

    Row? GetCustomer(double id) => id == Math.Floor(id) && Math.Abs(id) < 9e15 ? customers.Get((long)id) : null;

    Row? SaveRoom(double id, JsonObject b)
    {
        var hasId = J.Truthy(id);
        var prev = hasId ? db.Get("SELECT * FROM rooms WHERE id = ?", J.Num(id)) : null;
        if (hasId && prev is null) throw new Exception("ไม่พบห้อง");
        var conv = new (string key, Func<object?> fn)[]
        {
            ("building_id", () => { var n = Or0(Num(G(b, "building_id"))); return n == 0 ? null : J.Num(n); }),
            ("name", () => Text(b["name"])), ("floor", () => Text(b["floor"])),
            ("rent", () => NumOrNull(b["rent"])), ("daily_rate", () => NumOrNull(b["daily_rate"])), ("deposit", () => NumOrNull(b["deposit"])),
            ("water_rate", () => NumOrNull(b["water_rate"])), ("elec_rate", () => NumOrNull(b["elec_rate"])),
            ("extras", () =>
            {
                var list = new JsonArray();
                foreach (var x in b["extras"] as JsonArray ?? [])
                {
                    if (x is null) throw new Exception("Cannot read properties of null (reading 'label')");
                    var label = Text(G(x, "label"));
                    var amount = Or0(NumOrNull(G(x, "amount")) ?? 0);
                    if (label != "") list.Add(new JsonObject { ["label"] = label, ["amount"] = NumNode(amount) });
                }
                return Stringify(list);
            }),
            ("rent_type", () => StrictStr(b["rent_type"]) is { } t && RENT_TYPES.Contains(t) ? t : "รายเดือน"),
            ("move_in", () => IsDate(b["move_in"]) ? StrictStr(b["move_in"]) : ""), ("move_out", () => IsDate(b["move_out"]) ? StrictStr(b["move_out"]) : ""),
            ("active", () => P(b["active"]) switch { false => 0L, double d when d == 0 => 0L, "0" => 0L, _ => 1L }),
            ("sort", () => Or0(Num(G(b, "sort")))), ("note", () => Text(b["note"])),
        };
        var f = new Dictionary<string, object?>();
        foreach (var (k, fn) in conv) if (!hasId || b.ContainsKey(k)) f[k] = fn();
        if (f.TryGetValue("name", out var nm0) && (string)nm0! == "") throw new Exception("ต้องระบุชื่อห้อง");
        if (f.TryGetValue("building_id", out var bid) && db.Get("SELECT id FROM buildings WHERE id = ?", bid) is null) throw new Exception("เลือกอาคาร");

        // tenant: customer_id, or a typed name (find or create a core customer); '' clears (move out)
        if (b.ContainsKey("customer_id") || b.ContainsKey("customer_name"))
        {
            var cidN = Or0(Num(G(b, "customer_id")));
            double? cid = cidN == 0 ? null : cidN;
            var nm = Text(b["customer_name"]);
            if (cid is null && nm != "") cid = customers.FindOrCreateByName(nm)!.Long("id");
            if (cid is not null && GetCustomer(cid.Value) is null) throw new Exception("ไม่พบลูกค้า");
            f["customer_id"] = cid is null ? null : J.Num(cid.Value);
            if (cid is not null)
            {
                var c0 = (long)cid.Value;
                customers.AddGroup(c0, "rooms");
                var c = customers.Get(c0)!;
                if (!c.Truthy("rent_type"))
                {
                    var rt = f.TryGetValue("rent_type", out var frt) && J.Truthy(frt) ? frt
                        : prev is not null && prev.Truthy("rent_type") ? prev.Val("rent_type") : "รายเดือน";
                    customers.Update(c0, new Dictionary<string, object?> { ["rent_type"] = rt });
                }
                if (Truthy(b["customer_phone"])) customers.Update(c0, new Dictionary<string, object?> { ["phone"] = P(b["customer_phone"]) });
            }
        }
        var keys = f.Keys.ToList();
        if (hasId)
        {
            if (keys.Count > 0) db.Run($"UPDATE rooms SET {string.Join(", ", keys.Select(k => $"{k} = ?"))} WHERE id = ?", [.. keys.Select(k => f[k]), J.Num(id)]);
        }
        else
        {
            if (b["sort"] is null || StrictStr(b["sort"]) == "")
                f["sort"] = J.NumOr0(db.Get("SELECT MAX(sort) AS m FROM rooms WHERE building_id = ?", f["building_id"])!.Val("m")) + 1;
            var k2 = f.Keys.ToList();
            id = db.Run($"INSERT INTO rooms ({string.Join(",", k2)}) VALUES ({Db.Marks(k2.Count)})", [.. k2.Select(k => f[k])]).LastInsertRowid;
        }
        return GetRoom(id);
    }

    // ---------- meters ----------
    static (int, int) PrevYM(int y, int m) => m == 1 ? (y - 1, 12) : (y, m - 1);
    static object? Usage(object? p, object? c) => p is null || c is null ? null : Out(Round2(J.Number(c) - J.Number(p)));

    static Dictionary<long, Row> ByRoom(List<Row> rows)
    {
        var d = new Dictionary<long, Row>();
        foreach (var r in rows) d[r.Long("room_id")] = r;
        return d;
    }

    List<Row> MeterSheet(int y, int m)
    {
        var (py, pm) = PrevYM(y, m);
        var cur = ByRoom(db.All("SELECT * FROM meters WHERE year = ? AND month = ?", y, m));
        var prev = ByRoom(db.All("SELECT * FROM meters WHERE year = ? AND month = ?", py, pm));
        return ListRooms().Select(r =>
        {
            var c = cur.GetValueOrDefault(r.Long("id"));
            var p = prev.GetValueOrDefault(r.Long("id"));
            // previous reading defaults to last month's current reading
            var water_prev = c?.Val("water_prev") ?? p?.Val("water_curr");
            var elec_prev = c?.Val("elec_prev") ?? p?.Val("elec_curr");
            object? Or(string k) => c is not null && c.Truthy(k) ? c.Val(k) : "";
            return new Row
            {
                ["room_id"] = r.Val("id"), ["room"] = r.Val("name"), ["building_id"] = r.Val("building_id"), ["building"] = r.Val("building_name"),
                ["customer_name"] = r.Val("customer_name"), ["rent_type"] = r.Val("rent_type"),
                ["water_prev"] = water_prev, ["water_curr"] = c?.Val("water_curr"), ["elec_prev"] = elec_prev, ["elec_curr"] = c?.Val("elec_curr"),
                ["read_date"] = Or("read_date"),
                ["water_rate"] = r.Val("eff_water_rate"), ["elec_rate"] = r.Val("eff_elec_rate"), ["saved"] = c is not null,
                ["water_photo"] = Or("water_photo"), ["elec_photo"] = Or("elec_photo"), ["water_src"] = Or("water_src"), ["elec_src"] = Or("elec_src"),
                // last month's usage, to flag unusual readings
                ["water_last_units"] = p is not null ? Usage(p.Val("water_prev"), p.Val("water_curr")) : null,
                ["elec_last_units"] = p is not null ? Usage(p.Val("elec_prev"), p.Val("elec_curr")) : null,
            };
        }).ToList();
    }

    Row? SaveMeter(int y, int m, double roomId, JsonObject b)
    {
        if (db.Get("SELECT id FROM rooms WHERE id = ?", Arg(roomId)) is null) throw new Exception("ไม่พบห้อง");
        var old = db.Get("SELECT * FROM meters WHERE room_id = ? AND year = ? AND month = ?", Arg(roomId), y, m);
        var sheet = old is not null ? null : MeterSheet(y, m).FirstOrDefault(x => Eq(x.Val("room_id"), roomId));
        object? Pick(string k) => b.ContainsKey(k) ? NumOrNull(b[k]) : old is not null ? old.Val(k) : sheet?.Val(k);
        object? Keep(string k) => b.ContainsKey(k) ? (Truthy(b[k]) ? Str(b[k]) : "") : old is not null && old.Truthy(k) ? old.Val(k) : "";
        var row = new Dictionary<string, object?>
        {
            ["water_prev"] = Pick("water_prev"), ["water_curr"] = Pick("water_curr"), ["elec_prev"] = Pick("elec_prev"), ["elec_curr"] = Pick("elec_curr"),
            ["read_date"] = IsDate(b["read_date"]) ? StrictStr(b["read_date"]) : old is not null && old.Truthy("read_date") ? old.Val("read_date") : Today(),
            ["water_photo"] = Keep("water_photo"), ["elec_photo"] = Keep("elec_photo"),
            ["water_src"] = b.ContainsKey("water_curr") ? (StrictStr(b["water_src"]) == "ai" ? "ai" : "") : old is not null && old.Truthy("water_src") ? old.Val("water_src") : "",
            ["elec_src"] = b.ContainsKey("elec_curr") ? (StrictStr(b["elec_src"]) == "ai" ? "ai" : "") : old is not null && old.Truthy("elec_src") ? old.Val("elec_src") : "",
        };
        var keys = row.Keys.ToList();
        db.Run($@"INSERT INTO meters (room_id, year, month, {string.Join(", ", keys)}) VALUES (?, ?, ?, {string.Join(", ", keys.Select(_ => "?"))})
      ON CONFLICT(room_id, year, month) DO UPDATE SET {string.Join(", ", keys.Select(k => $"{k} = excluded.{k}"))}",
            [Arg(roomId), y, m, .. keys.Select(k => row[k])]);
        return MeterSheet(y, m).FirstOrDefault(x => Eq(x.Val("room_id"), roomId));
    }

    // ---------- bills ----------
    Row? Load(double id)
    {
        var r = db.Get("SELECT * FROM bills WHERE id = ?", Arg(id));
        if (r is null) return null;
        var o = r.Clone();
        o["items"] = J.ParseArray(r.Truthy("items") ? r.Str("items") : "[]");
        o["payment"] = J.ParseObject(r.Truthy("payment") ? r.Str("payment") : "{}");
        return o;
    }

    static double Total(IEnumerable<JsonNode?> items) => Round2(items.Sum(it => Round2(NumU(it, "qty") * NumU(it, "unit_price"))));

    string NextNo(string prefix, long y, long m, string col)
    {
        var st = GetSettings();
        var bas = prefix + y.ToString(System.Globalization.CultureInfo.InvariantCulture) + Pad2(m);
        double max = 0;
        foreach (var r in db.All($"SELECT {col} AS no FROM bills WHERE substr({col}, 1, ?) = ?", bas.Length, bas))
        {
            var s = r.Str("no");
            var n = J.Number(s.Length > bas.Length ? s[bas.Length..] : "");
            if (double.IsFinite(n)) max = Math.Max(max, n);
        }
        // padStart(run_digits): ToIntegerOrInfinity, NaN / negative -> no padding
        var digits = Num(st["run_digits"]);
        var width = double.IsNaN(digits) ? 0 : (int)Math.Min(Math.Max(Math.Floor(digits), 0), 10_000);
        return bas + J.NumToString(max + 1).PadLeft(width, '0');
    }

    static string DueDate(int y, int m, JsonObject st)
    {
        var (ny, nm) = m == 12 ? (y + 1, 1) : (y, m + 1);
        return F($"{ny}-{Pad2(nm)}-{Str(st["due_day"]).PadLeft(2, '0')}");
    }

    static JsonObject Item(JsonNode? description, JsonNode? qty, JsonNode? unitPrice) =>
        new() { ["description"] = description, ["qty"] = qty, ["unit_price"] = unitPrice };

    // the charges for one room in one month, from the room record + meter readings
    List<JsonObject> DraftItems(Row room, int y, int m, JsonObject st)
    {
        var items = new List<JsonObject>();
        var monthLabel = F($"{MONTHS[m - 1]} {y + 543}");
        string last = F($"{y}-{Pad2(m)}-{Pad2(DaysIn(y, m))}"), first = F($"{y}-{Pad2(m)}-01");
        var name = room.Str("name");
        if (room.Val("rent_type") is "รายวัน")
        {
            // nights inside this month: from max(move_in, 1st) up to min(move_out, last day + 1)
            var mi = room.Str("move_in"); var mo = room.Str("move_out");
            var from = room.Truthy("move_in") && Cmp(mi, first) > 0 ? mi : first;
            var endEx = room.Truthy("move_out") && Cmp(mo, last) <= 0 ? mo : Iso(new DateTime(y, m, 1).AddMonths(1));
            var nights = Math.Max(0, DaysBetween(endEx, from));
            if (J.Truthy(nights))
                items.Add(Item($"ค่าเช่าห้อง {name} รายวัน ({Short(from)} - {Short(endEx)}, {J.NumToString(nights)} คืน)", NumNode(nights),
                    room.Truthy("daily_rate") ? Node(room.Val("daily_rate")) : NumNode(0)));
        }
        else if (room.Truthy("rent"))
        {
            items.Add(Item($"ค่าเช่าห้อง {name} ประจำเดือน {monthLabel}", NumNode(1), Node(room.Val("rent"))));
        }
        var mt = db.Get("SELECT * FROM meters WHERE room_id = ? AND year = ? AND month = ?", room.Val("id"), y, m);
        void Util(string label, object? prev, object? curr, object? rate, JsonNode? min)
        {
            if (prev is null || curr is null) return;
            double p = J.Number(prev), c = J.Number(curr);
            var units = Round2(c - p);
            if (units < 0) throw new Exception($"มิเตอร์{label}ห้อง {name} เลขครั้งนี้น้อยกว่าครั้งก่อน");
            var amount = Round2(units * J.Number(rate));
            var minP = P(min);
            if (J.Truthy(minP) && amount < J.Number(minP))
                items.Add(Item($"ค่า{label} ({FmtNum(p)} - {FmtNum(c)} = {FmtNum(units)} หน่วย) คิดขั้นต่ำ", NumNode(1), min?.DeepClone()));
            else if (units > 0)
                items.Add(Item($"ค่า{label} ({FmtNum(p)} - {FmtNum(c)} = {FmtNum(units)} หน่วย)", NumNode(units), Node(rate)));
        }
        if (mt is not null)
        {
            Util("น้ำ", mt.Val("water_prev"), mt.Val("water_curr"), room.Val("eff_water_rate"), st["water_min"]);
            Util("ไฟ", mt.Val("elec_prev"), mt.Val("elec_curr"), room.Val("eff_elec_rate"), st["elec_min"]);
        }
        foreach (var x in room.Val("extras") as JsonArray ?? [])
        {
            if (x is null) throw new Exception("Cannot read properties of null (reading 'amount')");
            if (!Truthy(G(x, "amount"))) continue;
            var it = new JsonObject();
            if (x is JsonObject xo && xo.ContainsKey("label")) it["description"] = xo["label"]?.DeepClone(); // undefined label -> key omitted
            it["qty"] = NumNode(1);
            it["unit_price"] = G(x, "amount")!.DeepClone();
            items.Add(it);
        }
        return items;
    }

    sealed record Created(bool Skipped, string Reason, long Id);

    Created CreateBill(Row room, int y, int m, JsonObject opts)
    {
        if (!room.Truthy("customer_id")) return new(true, "ห้องว่าง", 0);
        if (db.Get("SELECT id FROM bills WHERE room_id = ? AND year = ? AND month = ? AND status <> 'void'", room.Val("id"), y, m) is not null) return new(true, "ออกแล้ว", 0);
        var st = GetSettings();
        var items = DraftItems(room, y, m, st);
        if (items.Count == 0) return new(true, "ไม่มีรายการ", 0);
        var c = customers.Get(room.Long("customer_id"));
        var issue = IsDate(opts["issue_date"]) ? StrictStr(opts["issue_date"]) : Today();
        string CStr(string k) => c is not null && c.Truthy(k) ? c.Str(k) : "";
        var payment = new JsonObject
        {
            ["paid"] = false, ["method"] = Truthy(st["pay_method"]) ? st["pay_method"]!.DeepClone() : "โอนเงิน",
            ["bank"] = Truthy(st["pay_bank"]) ? st["pay_bank"]!.DeepClone() : "", ["ref"] = "", ["date"] = "", ["amount"] = "",
        };
        var rec = new Dictionary<string, object?>
        {
            ["doc_no"] = NextNo(Str(st["inv_prefix"]), y, m, "doc_no"), ["year"] = y, ["month"] = m, ["room_id"] = room.Val("id"), ["building_id"] = room.Val("building_id"),
            ["room_label"] = $"{room.Str("building_name")} ห้อง {room.Str("name")}", ["customer_id"] = room.Val("customer_id"), ["customer_name"] = CStr("name"),
            ["customer_address"] = CStr("address"), ["customer_tax_id"] = CStr("id_card"), ["customer_phone"] = CStr("phone"), ["rent_type"] = room.Val("rent_type"),
            ["issue_date"] = issue, ["due_date"] = DueDate(y, m, st), ["items"] = Stringify(new JsonArray([.. items])), ["total"] = Total(items), ["note"] = "",
            ["payment"] = Stringify(payment), ["status"] = "issued",
        };
        var keys = rec.Keys.ToList();
        return new(false, "", db.Run($"INSERT INTO bills ({string.Join(",", keys)}) VALUES ({Db.Marks(keys.Count)})", [.. keys.Select(k => rec[k])]).LastInsertRowid);
    }

    static Row Summary(Row r)
    {
        var p = J.ParseObject(r.Truthy("payment") ? r.Str("payment") : "{}");
        var due = r.Str("due_date");
        var od = !Truthy(p["paid"]) && r.Val("status") is "issued" && r.Truthy("due_date") && Cmp(due, Today()) < 0 ? DaysBetween(Today(), due) : 0;
        return new Row
        {
            ["id"] = r.Val("id"), ["doc_no"] = r.Val("doc_no"), ["receipt_no"] = r.Val("receipt_no"), ["year"] = r.Val("year"), ["month"] = r.Val("month"),
            ["room_id"] = r.Val("room_id"), ["room_label"] = r.Val("room_label"),
            ["customer_id"] = r.Val("customer_id"), ["customer_name"] = r.Val("customer_name"), ["issue_date"] = r.Val("issue_date"), ["due_date"] = r.Val("due_date"),
            ["total"] = r.Val("total"), ["status"] = r.Val("status"),
            ["paid"] = Truthy(p["paid"]), ["paid_date"] = Truthy(p["date"]) ? P(p["date"]) : "", ["overdue_days"] = Out(od),
            ["line_sent_at"] = r.Val("line_sent_at"), ["reminded_at"] = r.Val("reminded_at"), ["remind_count"] = r.Val("remind_count"),
        };
    }

    object LineInfo() => new { configured = line.IsConfigured(), public_url = line.PublicUrl() ?? "" };

    /// <summary>line.linksOf(ids) — keyed by customer id; JS objects list integer keys in ascending order.</summary>
    SortedDictionary<long, Row> LinksOf(IEnumerable<long?> ids) => new(line.LinksOf(ids));

    Row Detail(Row x)
    {
        var o = x.Clone();
        o["line_link"] = x.Truthy("customer_id") ? line.LinkOf(x.Long("customer_id")) : null;
        o["share_url"] = x.Truthy("share_token") ? line.PublicUrl($"/m/rooms/bill-print.html?t={x.Str("share_token")}") : null;
        return o;
    }

    Row? UpdateBill(double id, JsonObject b)
    {
        var prev = Load(id) ?? throw new Exception("ไม่พบเอกสาร");
        JsonArray items;
        if (b["items"] is JsonArray arr)
        {
            items = [];
            foreach (var it in arr)
            {
                if (it is null) throw new Exception("Cannot read properties of null (reading 'description')");
                var dn = G(it, "description");
                var desc = dn is null ? "" : Str(dn);
                if (desc.Length > 500) desc = desc[..500];
                var qty = Or0(NumOrNull(G(it, "qty")) ?? 0);
                var price = Or0(NumOrNull(G(it, "unit_price")) ?? 0);
                if (desc.Trim() != "" || qty != 0 || price != 0) items.Add(Item(desc, NumNode(qty), NumNode(price)));
            }
        }
        else items = (JsonArray)((JsonArray)prev["items"]!).DeepClone();
        var p = (JsonObject)((JsonObject)prev["payment"]!).DeepClone();
        if (b["payment"] is JsonObject bp) foreach (var (k, v) in bp.ToList()) p[k] = v?.DeepClone();
        var amountP = P(p["amount"]);
        var payment = new JsonObject
        {
            ["paid"] = Truthy(p["paid"]), ["method"] = StrictStr(p["method"]) is { } mt && METHODS.Contains(mt) ? mt : "",
            ["bank"] = Text(p["bank"]), ["ref"] = Text(p["ref"]), ["date"] = IsDate(p["date"]) ? StrictStr(p["date"]) : "",
            ["amount"] = amountP is null or "" ? "" : NumNode(Or0(NumOrNullPlain(amountP) ?? 0)),
        };
        object? S(string k) => b[k] is not null ? Text(b[k]) : prev.Val(k);
        var docNo = S("doc_no");
        if (!J.Truthy(docNo)) throw new Exception("กรุณากรอกเลขที่");
        if (db.Get("SELECT id FROM bills WHERE doc_no = ? AND id <> ?", docNo, Arg(id)) is not null) throw new Exception($"เลขที่ {J.Str(docNo)} ถูกใช้แล้ว");
        object? receiptNo = b["receipt_no"] is not null ? (Text(b["receipt_no"]) is { Length: > 0 } rn ? rn : null) : prev.Val("receipt_no");
        // first time it is marked paid: give it a receipt number
        if (Truthy(payment["paid"]) && !J.Truthy(receiptNo)) receiptNo = NextNo(Str(GetSettings()["rc_prefix"]), prev.Long("year"), prev.Long("month"), "receipt_no");
        if (J.Truthy(receiptNo) && db.Get("SELECT id FROM bills WHERE receipt_no = ? AND id <> ?", receiptNo, Arg(id)) is not null)
            throw new Exception($"เลขที่ใบเสร็จ {J.Str(receiptNo)} ถูกใช้แล้ว");
        var row = new Dictionary<string, object?>
        {
            ["doc_no"] = docNo, ["receipt_no"] = receiptNo, ["customer_name"] = S("customer_name"), ["customer_address"] = S("customer_address"),
            ["customer_tax_id"] = S("customer_tax_id"), ["customer_phone"] = S("customer_phone"), ["room_label"] = S("room_label"),
            ["issue_date"] = IsDate(b["issue_date"]) ? StrictStr(b["issue_date"]) : prev.Val("issue_date"),
            ["due_date"] = IsDate(b["due_date"]) ? StrictStr(b["due_date"]) : prev.Val("due_date"),
            ["items"] = Stringify(items), ["total"] = Total(items), ["note"] = S("note"), ["payment"] = Stringify(payment),
            ["status"] = StrictStr(b["status"]) is "issued" or "void" ? StrictStr(b["status"]) : prev.Val("status"),
        };
        var keys = row.Keys.ToList();
        db.Run($"UPDATE bills SET {string.Join(", ", keys.Select(k => $"{k} = ?"))}, updated_at = datetime('now') WHERE id = ?", [.. keys.Select(k => row[k]), Arg(id)]);
        return Load(id);
    }

    // ---------- share link + LINE ----------
    string EnsureToken(Row x)
    {
        if (!x.Truthy("share_token"))
        {
            x["share_token"] = Base64Url(RandomNumberGenerator.GetBytes(18));
            db.Run("UPDATE bills SET share_token = ? WHERE id = ?", x.Val("share_token"), x.Val("id"));
        }
        return x.Str("share_token");
    }

    string ShareUrl(Row x)
    {
        var url = line.PublicUrl($"/m/rooms/bill-print.html?t={EnsureToken(x)}");
        if (string.IsNullOrEmpty(url) || !HttpsRx.IsMatch(url)) throw new Exception("ต้องตั้ง \"URL สาธารณะ\" แบบ https ในหน้า ตั้งค่าระบบ › LINE ก่อน");
        return url;
    }

    JsonObject Message(Row x, string kind, string url)
    {
        var st = GetSettings();
        var pay = x.Val("payment") as JsonObject;
        var paid = Truthy(pay?["paid"]);
        var reminder = kind == "reminder";
        var due = x.Str("due_date");
        var late = x.Truthy("due_date") && Cmp(due, Today()) < 0 ? DaysBetween(Today(), due) : 0;
        var title = reminder ? "แจ้งเตือนค้างชำระ" : paid ? "ใบเสร็จรับเงิน" : "ใบแจ้งหนี้";
        var color = reminder ? "#D93025" : paid ? "#1E8E3E" : "#1A73E8";
        var month = x.Long("month");
        var rows = new List<string?[]?>
        {
            new[] { "เลขที่", paid && !reminder && x.Truthy("receipt_no") ? x.Str("receipt_no") : x.Str("doc_no") },
            new[] { "ห้อง", x.Str("room_label") }, new[] { "ผู้เช่า", x.Str("customer_name") },
            new[] { "ประจำเดือน", F($"{At(MONTHS, month - 1)} {x.Long("year") + 543}") },
        };
        foreach (var it in (x.Val("items") as JsonArray ?? []).Take(6))
            rows.Add([DescTailRx.Replace(Str(G(it, "description")), "", 1), FmtNum(Round2(NumU(it, "qty") * NumU(it, "unit_price")))]);
        rows.Add(paid && !reminder ? ["ชำระเมื่อ", Thai(pay?["date"])] : ["ครบกำหนด", Thai(x.Val("due_date")), J.Truthy(late) ? "#D93025" : null]);
        rows.Add(reminder && J.Truthy(late) ? ["เกินกำหนด", $"{J.NumToString(late)} วัน", "#D93025"] : null);
        return Line.DocMessage(new DocOptions
        {
            Company = Str(st["company_name"]), Title = title, Color = color, Rows = rows,
            AmountLabel = paid && !reminder ? "ยอดชำระ" : "ยอดที่ต้องชำระ", Amount = x.Dbl("total"),
            Account = paid && !reminder ? null : (Str(st["pay_bank"]), Str(st["pay_account_no"]), Str(st["pay_account_name"])),
            Footnote = reminder ? "หากชำระแล้ว ขออภัยและขอบคุณค่ะ" : "",
            Button = ($"เปิดดู{(title == "แจ้งเตือนค้างชำระ" ? "ใบแจ้งหนี้" : title)} (PDF)", url),
            Alt = $"{title} {x.Str("room_label")} {At(MONTHS, month - 1)} ยอด {J.Money(x.Dbl("total"), 2, 3)} บาท",
        });
    }

    public void Map()
    {
        var router = ctx.Router;

        // ---------- settings ----------
        router.Get("/settings", _ => GetSettings());
        router.Put("/settings", req => SaveSettings(req.Body));

        // ---------- buildings ----------
        router.Get("/buildings", _ => ListBuildings());
        router.Post("/buildings", req => SaveBuilding(0, req.Body));
        router.Put("/buildings/{id}", req => SaveBuilding(req.ParamNum("id"), req.Body));
        router.Delete("/buildings/{id}", req =>
        {
            var id = Arg(req.ParamNum("id"));
            if (db.ScalarLong("SELECT COUNT(*) AS n FROM rooms WHERE building_id = ?", id) != 0) throw new Exception("อาคารนี้ยังมีห้องอยู่ ลบห้องก่อน");
            db.Run("DELETE FROM buildings WHERE id = ?", id);
            return null;
        });

        // ---------- rooms ----------
        router.Get("/rooms", req => ListRooms(req.Query("all") == "1"));
        router.Get("/rooms/{id}", req => GetRoom(req.ParamNum("id")) ?? throw new Exception("ไม่พบห้อง"));
        router.Post("/rooms", req => SaveRoom(0, req.Body));
        router.Put("/rooms/{id}", req => SaveRoom(req.ParamNum("id"), req.Body));
        router.Delete("/rooms/{id}", req =>
        {
            var id = Arg(req.ParamNum("id"));
            if (db.ScalarLong("SELECT COUNT(*) AS n FROM bills WHERE room_id = ?", id) != 0)
            {
                db.Run("UPDATE rooms SET active = 0 WHERE id = ?", id);
                return new { deactivated = true };
            }
            db.Run("DELETE FROM rooms WHERE id = ?", id);
            return new { deleted = true };
        });

        // ---------- meters ----------
        router.Get("/meters/{year}/{month}", req =>
        {
            var (y, m) = Ym(req);
            return new { year = y, month = m, rows = MeterSheet(y, m), ai = ctx.Core.Ai.IsConfigured() };
        });
        router.Put("/meters/{year}/{month}/{roomId}", req =>
        {
            var (y, m) = Ym(req);
            var b = (JsonObject)req.Body.DeepClone();
            b.Remove("water_photo"); b.Remove("elec_photo"); // photos only via the photo endpoint
            return SaveMeter(y, m, req.ParamNum("roomId"), b);
        });

        // upload a meter photo: stores it with the month's reading, then asks AI to read it (the value is NOT saved;
        // the page fills it in and the user confirms)
        router.Post("/meters/{year}/{month}/{roomId}/photo", async req =>
        {
            var (y, m) = Ym(req);
            var roomId = req.ParamNum("roomId");
            var body = req.Body;
            var kind = StrictStr(body["kind"]) == "elec" ? "elec" : "water";
            var img = PhotoUploadRx.Match(Truthy(body["image"]) ? Str(body["image"]) : "");
            if (!img.Success) throw new Exception("ไฟล์รูปไม่ถูกต้อง");
            var buf = Base64Loose(img.Groups[2].Value);
            if (buf.Length > 4_000_000) throw new Exception("รูปใหญ่เกินไป");
            Directory.CreateDirectory(PhotoDir);
            var ext = img.Groups[1].Value == "jpeg" ? "jpg" : img.Groups[1].Value;
            var file = F($"{y}{Pad2(m)}-r{J.NumToString(roomId)}-{kind}-{Base36(J.NowMs())}.{ext}");
            await File.WriteAllBytesAsync(Path.Combine(PhotoDir, file), buf);
            var row = SaveMeter(y, m, roomId, new JsonObject { [$"{kind}_photo"] = file });
            JsonObject? reading = null; var ai_error = "";
            if (P(body["read"]) is not false)
            {
                if (row is null) ai_error = $"Cannot read properties of undefined (reading '{kind}_prev')";
                else
                {
                    try { reading = await ctx.Core.Ai.ReadMeter(Str(body["image"]), kind, row.DblN($"{kind}_prev")); }
                    catch (Exception e) { ai_error = e.Message; }
                }
            }
            // JSON.stringify drops `row: undefined`
            return row is null ? new { reading, ai_error } : (object)new { row, reading, ai_error };
        });
        router.Get("/meter-photo/{file}", req =>
        {
            var f = req.Param("file");
            if (!PhotoFileRx.IsMatch(f)) return Results.NotFound();
            var p = Path.Combine(PhotoDir, f);
            if (!File.Exists(p)) return Results.NotFound();
            req.Http.Response.Headers.CacheControl = "private, max-age=86400";
            var type = Path.GetExtension(f) switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
            return Results.File(p, type, lastModified: File.GetLastWriteTimeUtc(p), enableRangeProcessing: true);
        });

        // ---------- bills ----------
        router.Get("/bills/month/{year}/{month}", req =>
        {
            var (y, m) = Ym(req);
            var st = GetSettings();
            var bills = db.All("SELECT * FROM bills WHERE year = ? AND month = ? ORDER BY doc_no", y, m).Select(Summary).ToList();
            var meters = ByRoom(db.All("SELECT * FROM meters WHERE year = ? AND month = ?", y, m));
            var rooms = ListRooms().Select(r =>
            {
                object? preview = null; var error = "";
                try { preview = r.Truthy("customer_id") ? Total(DraftItems(r, y, m, st)) : null; } catch (Exception e) { error = e.Message; }
                var mt = meters.GetValueOrDefault(r.Long("id"));
                return new Row
                {
                    ["id"] = r.Val("id"), ["name"] = r.Val("name"), ["building_id"] = r.Val("building_id"), ["building_name"] = r.Val("building_name"),
                    ["customer_id"] = r.Val("customer_id"), ["customer_name"] = r.Val("customer_name"),
                    ["rent_type"] = r.Val("rent_type"), ["rent"] = r.Val("rent"), ["daily_rate"] = r.Val("daily_rate"), ["preview"] = preview is double d ? Out(d) : null,
                    ["error"] = error,
                    ["meter_done"] = mt is not null && mt.Val("water_curr") is not null && mt.Val("elec_curr") is not null,
                    ["bills"] = bills.Where(b => Equals(b.Val("room_id"), r.Val("id"))).ToList(),
                };
            }).ToList();
            return new
            {
                year = y, month = m, rooms, bills, next_no = NextNo(Str(st["inv_prefix"]), y, m, "doc_no"),
                links = LinksOf(rooms.Select(r => r.LongN("customer_id"))), line = LineInfo(),
            };
        });
        router.Post("/bills/month/{year}/{month}/generate", req =>
        {
            var (y, m) = Ym(req);
            var b = req.Body;
            HashSet<double>? want = b["room_ids"] is JsonArray a && a.Count > 0 ? a.Select(n => Num(n)).ToHashSet() : null;
            return db.Tx(() =>
            {
                var created = new List<long>(); var skipped = new List<object>();
                foreach (var room in ListRooms())
                {
                    if (want is not null && !want.Contains(room.Dbl("id"))) continue;
                    var r = CreateBill(room, y, m, b);
                    if (r.Skipped) skipped.Add(new { room = room.Val("name"), reason = r.Reason }); else created.Add(r.Id);
                }
                return (object)new { created, skipped };
            });
        });
        router.Get("/bills/overdue", _ =>
        {
            var list = db.All("SELECT * FROM bills WHERE status = 'issued' AND due_date < ? ORDER BY due_date, doc_no", Today())
                .Select(Summary).Where(x => !(bool)x["paid"]!).ToList();
            return new { bills = list, links = LinksOf(list.Select(x => x.LongN("customer_id"))), line = LineInfo() };
        });
        router.Get("/bills", req =>
        {
            var ids = req.Query("ids").Split(',').Select(s => J.Number(s)).Where(d => J.Truthy(d));
            return ids.Select(Load).Where(x => x is not null).ToList();
        });
        router.Get("/bills/{id}", req => Detail(Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบเอกสาร")));
        router.Put("/bills/{id}", req => Detail(UpdateBill(req.ParamNum("id"), req.Body)!));
        // quick "money received" = issue the receipt
        router.Post("/bills/{id}/pay", req =>
        {
            var x = Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบเอกสาร");
            if (x.Val("status") is "void") throw new Exception("เอกสารถูกยกเลิก");
            var b = req.Body;
            var pay = (JsonObject)((JsonObject)x["payment"]!).DeepClone();
            pay["paid"] = true;
            pay["date"] = IsDate(b["date"]) ? StrictStr(b["date"]) : Today();
            pay["amount"] = Node(x.Val("total"));
            if (Truthy(b["method"])) pay["method"] = b["method"]!.DeepClone();
            if (b["ref"] is not null) pay["ref"] = b["ref"]!.DeepClone();
            return Detail(UpdateBill(x.Dbl("id"), new JsonObject { ["payment"] = pay })!);
        });
        router.Delete("/bills/{id}", req => { db.Run("DELETE FROM bills WHERE id = ?", Arg(req.ParamNum("id"))); return null; });

        // ---------- share link + LINE ----------
        router.Post("/bills/{id}/share", req =>
        {
            var x = Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบเอกสาร");
            return new { url = ShareUrl(x) };
        });
        router.Post("/bills/line", async req =>
        {
            var kind = StrictStr(req.Body["kind"]) == "reminder" ? "reminder" : "doc";
            var ids = (req.Body["ids"] as JsonArray ?? []).Select(n => Num(n)).Where(d => J.Truthy(d)).Take(200).ToList();
            var results = new List<(bool ok, object item)>();
            foreach (var id in ids)
            {
                var x = Load(id);
                try
                {
                    if (x is null) throw new Exception("ไม่พบเอกสาร");
                    if (x.Val("status") is "void") throw new Exception("เอกสารถูกยกเลิก");
                    if (kind == "reminder" && Truthy((x.Val("payment") as JsonObject)?["paid"])) throw new Exception("ชำระแล้ว");
                    if (kind == "reminder" && !(x.Truthy("due_date") && Cmp(x.Str("due_date"), Today()) < 0)) throw new Exception("ยังไม่ถึงกำหนดชำระ");
                    if (!x.Truthy("customer_id")) throw new Exception("ไม่มีผู้เช่า");
                    var msg = Message(x, kind, ShareUrl(x));
                    await line.Push(x.Long("customer_id"), [msg],
                        new PushMeta("rooms", x.Truthy("receipt_no") ? x.Str("receipt_no") : x.Str("doc_no"), kind == "reminder" ? "reminder" : "receipt",
                            $"{x.Str("room_label")} {x.Str("doc_no")} {x.Str("total")}", req.Username));
                    db.Run(kind == "reminder"
                        ? "UPDATE bills SET reminded_at = datetime('now', 'localtime'), remind_count = remind_count + 1 WHERE id = ?"
                        : "UPDATE bills SET line_sent_at = datetime('now', 'localtime') WHERE id = ?", Arg(id));
                    results.Add((true, new { id = Out(id), doc_no = x.Val("doc_no"), ok = true }));
                }
                catch (Exception e)
                {
                    // x?.doc_no is undefined when the bill is missing -> key omitted
                    results.Add((false, x is null ? new { id = Out(id), ok = false, error = e.Message } : new { id = Out(id), doc_no = x.Val("doc_no"), ok = false, error = e.Message }));
                }
            }
            return new { sent = results.Count(r => r.ok), failed = results.Count(r => !r.ok), results = results.Select(r => r.item).ToList() };
        });

        // public share link (no login): the token is the only key
        ctx.PublicRouter.Get("/bills/{token}", req =>
        {
            var t = req.Param("token");
            var row = TokenRx.IsMatch(t) ? db.Get("SELECT id FROM bills WHERE share_token = ?", t) : null;
            if (row is null) throw new HttpError(404, "ไม่พบเอกสาร");
            var x = Load(row.Dbl("id"))!;
            var st = GetSettings();
            req.Http.Response.Headers.CacheControl = "no-store";
            foreach (var k in new[] { "share_token", "customer_id", "room_id", "building_id" }) x.Remove(k);
            var settings = new JsonObject();
            foreach (var k in PUBLIC_SETTING_KEYS) if (st.ContainsKey(k)) settings[k] = st[k]?.DeepClone(); // undefined -> omitted
            return new { bill = x, settings };
        });

        // customers: usage + make sure current tenants carry the 'rooms' group
        customers.RegisterUsage(id =>
        [
            new CustomerUsage("rooms", "ห้องเช่า (ผู้เช่าปัจจุบัน)", db.ScalarLong("SELECT COUNT(*) AS n FROM rooms WHERE customer_id = ?", id)),
            new CustomerUsage("rooms", "บิลห้องเช่า", db.ScalarLong("SELECT COUNT(*) AS n FROM bills WHERE customer_id = ?", id)),
        ]);
        foreach (var r in db.All("SELECT customer_id AS id FROM rooms WHERE customer_id IS NOT NULL UNION SELECT customer_id FROM bills WHERE customer_id IS NOT NULL"))
            customers.AddGroup(r.LongN("id"), "rooms");
    }
}
