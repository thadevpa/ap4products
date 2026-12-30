// Room lease contracts (สัญญาเช่าห้อง). Form fields are kept as JSON in contracts.data; key columns are copied out for listing.
// A contract runs `term` months (รายเดือน) or days (รายวัน) from start_date, then each renewal in data.renewals
// [{start_date?, term, rent?, note?}] (start defaults to the day after the previous period, rent to the previous rent).
// While active, it sets the room's tenant, rent, deposit and move-in/out dates.
// Money owed comes from the room's invoices (bills) since the contract started: unpaid, and unpaid past their due date.
using System.Globalization;
using System.Text.Json.Nodes;
using Ap4.Core;

namespace Ap4.Rooms;

internal static class RoomContracts
{
    public const string Migration = """
        CREATE TABLE contracts (
          id BIGINT IDENTITY(1,1) PRIMARY KEY,
          contract_no NVARCHAR(MAX) NOT NULL DEFAULT '',
          room_id BIGINT,
          customer_id BIGINT,
          rent_type NVARCHAR(MAX) NOT NULL DEFAULT 'รายเดือน',
          start_date NVARCHAR(40), end_date NVARCHAR(40),           -- end_date: last day, renewals included
          rent FLOAT, deposit FLOAT,
          status NVARCHAR(20) NOT NULL DEFAULT 'draft',     -- draft | active | closed
          data NVARCHAR(MAX) NOT NULL DEFAULT '{}',
          created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120)),
          updated_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
        );
        CREATE INDEX contracts_room ON contracts(room_id);
        """;

    static readonly string[] Statuses = ["draft", "active", "closed"];
    static readonly string[] LessorKeys = ["lessor_name", "lessor_id_card", "lessor_address", "lessor_phone", "written_at", "pay_day", "late_fee", "notice_days", "rules"];

    static DateOnly? Date(object? v) => DateOnly.TryParseExact(J.Str(v is JsonNode n ? J.ToPlain(n) : v), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    static long? PosInt(JsonObject d, string k) { var n = J.NumNoComma(J.Get(d, k)); return J.IsNum(n) && n >= 1 ? (long)Math.Floor(n) : null; }
    static double? PosMoney(JsonObject d, string k) { var n = J.NumNoComma(J.Get(d, k)); return J.IsNum(n) && n > 0 ? n : null; }
    static JsonNode? Nv(double v) => J.ToNode(J.Num(J.Round2(v)));
    static bool Daily(JsonObject d) => J.Str(J.Get(d, "rent_type")) == "รายวัน";

    // months: the day before the same date `term` months later; when that month is too short (start 31 Jan + 1), its last day
    static DateOnly PeriodEnd(DateOnly start, long term, bool daily)
    {
        if (daily) return start.AddDays((int)term - 1);
        var target = start.AddMonths((int)term);
        return target.Day < start.Day ? target : target.AddDays(-1); // AddMonths clamps to the month's last day
    }

    public static List<(DateOnly Start, DateOnly End, double Rent, long Term)> Periods(JsonObject d)
    {
        var list = new List<(DateOnly, DateOnly, double, long)>();
        if (Date(J.Get(d, "start_date")) is not DateOnly start || PosInt(d, "term") is not long term) return list;
        var daily = Daily(d);
        var rent = PosMoney(d, "rent") ?? 0;
        list.Add((start, PeriodEnd(start, term, daily), rent, term));
        foreach (var rn in J.Get(d, "renewals") as JsonArray ?? [])
        {
            if (rn is not JsonObject r || PosInt(r, "term") is not long t) continue;
            var s = Date(J.Get(r, "start_date")) ?? list[^1].Item2.AddDays(1);
            list.Add((s, PeriodEnd(s, t, daily), PosMoney(r, "rent") ?? list[^1].Item3, t));
        }
        return list;
    }

    public static void Map(ModuleContext ctx)
    {
        var db = ctx.Db;
        var customers = ctx.Core.Customers;
        string SettingKey = "contract_defaults";

        Row? Load(double id)
        {
            var r = db.Get(@"SELECT c.*, r.name AS room_name, b.name AS building_name FROM contracts c
                LEFT JOIN rooms r ON r.id = c.room_id LEFT JOIN buildings b ON b.id = r.building_id WHERE c.id = ?", J.Num(id));
            if (r is null) return null;
            return r.Clone().With("data", J.ParseObject(r.Str("data")));
        }

        JsonObject Balance(Row c)
        {
            var d = c.Val("data") as JsonObject ?? new JsonObject();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var o = new JsonObject { ["rent_type"] = Daily(d) ? "รายวัน" : "รายเดือน" };
            var periods = Periods(d);
            var missing = new List<string>();
            if (c.LongN("room_id") is null) missing.Add("ห้อง");
            if (periods.Count == 0) missing.Add("วันเริ่มเช่าและระยะเวลาเช่า");
            if (missing.Count > 0) { o["missing"] = string.Join(", ", missing); return o; }
            var start = periods[0].Start; var last = periods[^1].End;
            var current = periods.LastOrDefault(p => p.Start <= today, periods[0]);
            o["start_date"] = Iso(start);
            o["last_date"] = Iso(last);
            o["periods"] = periods.Count;
            o["rent"] = Nv(current.Rent);
            o["days_left"] = Math.Max(0, last.DayNumber - today.DayNumber);
            o["ended"] = last < today;
            o["started"] = start <= today;
            o["expiring"] = last >= today && last.DayNumber - today.DayNumber <= 30;

            // invoices of the room from the contract's first month (only the tenant's when some are theirs)
            var bills = db.All("SELECT * FROM bills WHERE room_id = ? AND status = 'issued' AND (year * 100 + month) >= ? ORDER BY year, month, id",
                c.LongN("room_id"), start.Year * 100 + start.Month);
            var tenant = c.LongN("customer_id");
            if (tenant is not null && bills.Any(b => b.LongN("customer_id") == tenant)) bills = bills.Where(b => b.LongN("customer_id") == tenant).ToList();
            double billed = 0, paid = 0, unpaid = 0, overdue = 0; long maxLate = 0;
            var unpaidList = new JsonArray();
            var billedMonths = new HashSet<int>();
            var todayIso = Iso(today);
            foreach (var b in bills)
            {
                var total = b.Dbl("total");
                billed += total;
                billedMonths.Add((int)(b.Long("year") * 100 + b.Long("month")));
                var pay = J.ParseObject(b.Truthy("payment") ? b.Str("payment") : "{}");
                if (J.Truthy(J.Get(pay, "paid"))) { paid += total; continue; }
                unpaid += total;
                var due = b.Str("due_date");
                long late = Date(due) is DateOnly dd && dd < today ? today.DayNumber - dd.DayNumber : 0;
                if (late > 0) { overdue += total; maxLate = Math.Max(maxLate, late); }
                unpaidList.Add(new JsonObject
                {
                    ["id"] = b.Long("id"), ["doc_no"] = b.Str("doc_no"), ["year"] = b.Long("year"), ["month"] = b.Long("month"),
                    ["total"] = Nv(total), ["due_date"] = due, ["overdue_days"] = late,
                });
            }
            o["billed"] = Nv(billed);
            o["paid"] = Nv(paid);
            o["unpaid"] = Nv(unpaid);
            o["overdue"] = Nv(overdue);
            o["overdue_days"] = maxLate;
            o["unpaid_bills"] = unpaidList;
            // monthly leases: earlier months of the contract that have no invoice yet
            if (!Daily(d))
            {
                var missingMonths = new JsonArray();
                var endYm = Math.Min(last.Year * 100 + last.Month, today.Year * 100 + today.Month);
                for (var m = new DateOnly(start.Year, start.Month, 1); m.Year * 100 + m.Month < endYm; m = m.AddMonths(1))
                    if (!billedMonths.Contains(m.Year * 100 + m.Month)) missingMonths.Add($"{m.Year}-{m.Month:00}");
                o["unbilled_months"] = missingMonths;
            }
            return o;
        }

        // put the tenant, rent and dates of an active contract on its room
        void SyncRoom(long roomId, long? customerId, JsonObject d, List<(DateOnly Start, DateOnly End, double Rent, long Term)> periods)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var f = new Dictionary<string, object?> { ["customer_id"] = customerId, ["rent_type"] = Daily(d) ? "รายวัน" : "รายเดือน" };
            if (periods.Count > 0)
            {
                f["move_in"] = Iso(periods[0].Start);
                f["move_out"] = Iso(periods[^1].End);
                var rent = periods.LastOrDefault(p => p.Start <= today, periods[0]).Rent;
                if (rent > 0) f[Daily(d) ? "daily_rate" : "rent"] = J.Num(rent);
            }
            if (PosMoney(d, "deposit") is double dep) f["deposit"] = J.Num(dep);
            db.Run($"UPDATE rooms SET {string.Join(", ", f.Keys.Select(k => $"{k} = ?"))} WHERE id = ?", [.. f.Values, roomId]);
            if (customerId is long cid)
            {
                customers.AddGroup(cid, "rooms");
                customers.Update(cid, new Dictionary<string, object?> { ["rent_type"] = f["rent_type"] });
            }
        }

        Row? Save(double id, JsonObject body)
        {
            var d = J.Get(body, "data") as JsonObject ?? new JsonObject();
            var prev = id > 0 ? Load(id) : null;
            if (id > 0 && prev is null) throw new Exception("ไม่พบสัญญา");
            var roomN = J.Number(J.ToPlain(J.Get(body, "room_id")));
            long? roomId = J.IsNum(roomN) && roomN > 0 ? (long)roomN : null;
            if (roomId is not null && db.Get("SELECT id FROM rooms WHERE id = ?", roomId) is null) throw new Exception("ไม่พบห้อง");
            var name = J.Trim(J.Get(d, "tenant_name"));
            long? customerId = null;
            if (name != "")
            {
                var c = prev?.LongN("customer_id") is long pc ? customers.Get(pc) : null;
                if (c is null || c.Str("name") != name) c = customers.FindOrCreateByName(name)!;
                customerId = c.Long("id");
                customers.Update(customerId.Value, new Dictionary<string, object?>
                {
                    ["id_card"] = J.Get(d, "tenant_id_card"), ["phone"] = J.Get(d, "tenant_phone"), ["address"] = J.Get(d, "tenant_address"),
                });
                customers.AddGroup(customerId.Value, "rooms");
            }
            var status = J.ToPlain(J.Get(body, "status")) is string s && Statuses.Contains(s) ? s : prev?.Str("status") ?? "draft";
            if (status == "active" && roomId is not null)
            {
                var clash = db.Get("SELECT id, contract_no FROM contracts WHERE room_id = ? AND status = 'active' AND id <> ?", roomId, (long)id);
                if (clash is not null) throw new Exception($"ห้องนี้มีสัญญาที่มีผลอยู่แล้ว (สัญญา {(clash.Truthy("contract_no") ? clash.Str("contract_no") : "#" + clash.Long("id"))}) — ปิดสัญญาเดิมก่อน");
            }
            var periods = Periods(d);
            var row = new Dictionary<string, object?>
            {
                ["contract_no"] = J.Trim(J.Get(d, "contract_no")),
                ["room_id"] = roomId, ["customer_id"] = customerId,
                ["rent_type"] = Daily(d) ? "รายวัน" : "รายเดือน",
                ["start_date"] = periods.Count > 0 ? Iso(periods[0].Start) : Date(J.Get(d, "start_date")) is DateOnly sd ? Iso(sd) : null,
                ["end_date"] = periods.Count > 0 ? Iso(periods[^1].End) : null,
                ["rent"] = PosMoney(d, "rent") is double r ? J.Num(r) : null,
                ["deposit"] = PosMoney(d, "deposit") is double dp ? J.Num(dp) : null,
                ["status"] = status,
                ["data"] = d.ToJsonString(J.Options),
            };
            return db.Tx(() =>
            {
                var keys = row.Keys.ToList();
                if (id > 0) db.Run($"UPDATE contracts SET {string.Join(", ", keys.Select(k => $"{k} = ?"))}, updated_at = @utcnow WHERE id = ?", [.. row.Values, (long)id]);
                else id = db.Run($"INSERT INTO contracts ({string.Join(",", keys)}) VALUES ({Db.Marks(keys.Count)})", [.. row.Values]).LastInsertRowid;
                if (status == "active" && roomId is long rid) SyncRoom(rid, customerId, d, periods);
                // closing the contract of the room's current tenant moves them out
                if (status == "closed" && prev?.Str("status") == "active" && roomId is long rid2)
                    db.Run("UPDATE rooms SET customer_id = NULL, move_out = ? WHERE id = ? AND (customer_id = ? OR (customer_id IS NULL AND ? IS NULL))", row["end_date"] ?? "", rid2, customerId, customerId);
                return Load(id);
            });
        }

        var r = ctx.Router.Sub("/contracts");
        r.Get("/", req =>
        {
            var roomN = J.Number(req.Query("room_id"));
            var rows = req.Query("room_id") != "" && J.IsNum(roomN)
                ? db.All("SELECT id FROM contracts WHERE room_id = ? ORDER BY id DESC", J.Num(roomN))
                : db.All("SELECT id FROM contracts ORDER BY CASE WHEN status = 'active' THEN 0 ELSE 1 END, id DESC");
            return rows.Select(x =>
            {
                var c = Load(x.Dbl("id"))!;
                var d = (JsonObject)c.Val("data")!;
                return new JsonObject
                {
                    ["id"] = c.Long("id"), ["contract_no"] = c.Str("contract_no"), ["status"] = c.Str("status"),
                    ["room_id"] = c.LongN("room_id"), ["room_name"] = c.Val("room_name") as string, ["building_name"] = c.Val("building_name") as string,
                    ["customer_id"] = c.LongN("customer_id"), ["tenant_name"] = J.Str(J.Get(d, "tenant_name")),
                    ["rent_type"] = c.Str("rent_type"), ["rent"] = J.ToNode(c.Val("rent")), ["start_date"] = c.Val("start_date") as string, ["end_date"] = c.Val("end_date") as string,
                    ["balance"] = c.Str("status") == "draft" ? null : Balance(c),
                };
            }).ToList();
        });
        r.Get("/defaults", _ =>
        {
            var s = db.Get("SELECT value FROM settings WHERE [key] = ?", SettingKey);
            return s is null ? new JsonObject() : J.ParseObject(s.Str("value"));
        });
        r.Put("/defaults", req =>
        {
            var o = new JsonObject();
            foreach (var k in LessorKeys) if (J.Has(req.Body, k)) o[k] = req.Body[k]?.DeepClone();
            db.PutSetting(SettingKey, o.ToJsonString(J.Options));
            return o;
        });
        r.Get("/{id}", req =>
        {
            var c = Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบสัญญา");
            return c.With("balance", Balance(c));
        });
        r.Post("/", req => Save(0, req.Body));
        r.Put("/{id}", req => Save(req.ParamNum("id"), req.Body));
        r.Delete("/{id}", req => { db.Run("DELETE FROM contracts WHERE id = ?", J.Num(req.ParamNum("id"))); return (object?)null; });

        customers.RegisterUsage(id => [new CustomerUsage("rooms", "สัญญาเช่าห้อง", db.ScalarLong("SELECT COUNT(*) FROM contracts WHERE customer_id = ?", id))]);
    }
}
