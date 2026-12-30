// Transfer slips sent to the LINE bot (or uploaded by staff): save the picture, read it with AI, and add the amount to the
// car's income row on the transfer date. It is recorded without staff only when nothing is in doubt (see Doubts);
// everything else waits on the slips page. When the same amount is already in the month sheet, the slip is matched to that cell
// instead (Match) and the sheet stays as it is. A slip is only a picture: this never proves the money reached the account.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;
using Microsoft.AspNetCore.Http;

namespace Ap4.Rental;

public static class Slips
{
    const string SettingsKey = "slip_settings";
    const int MatchDays = 3;   // matched without staff only this close to the transfer date
    const int SearchDays = 31; // offered to staff
    const int OldDays = 3; // an older slip may be one that staff already typed in, or a reused picture
    static readonly string[] Open = ["review", "error", "not_slip", "duplicate"]; // staff can still record or match these
    static readonly string[] Done = ["recorded", "matched"];

    /// <summary>An amount in the month sheet that no slip belongs to yet. Named: the renter looks like the sender.</summary>
    sealed record Item(string Kind, long RowId, int Day, DateOnly Date, double Amount, string Car, string Label, long? CustomerId, bool Named, int Diff);

    static string FirstName(string s) => Regex.Replace(s.Trim(), @"^(นางสาว|น\.ส\.|นาย|นาง|mr\.?|mrs\.?|miss|ms\.?)\s*", "", RegexOptions.IgnoreCase).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? "";

    static DateOnly? Date(string s) => DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    static string NormRef(string s) => Regex.Replace(s, "[^A-Za-z0-9]", "").ToUpperInvariant();

    /// <summary>Does the (partly hidden) account on the slip, e.g. xxx-x-x1234-x, fit one of our account numbers?</summary>
    public static bool AccountMatches(string onSlip, string ours)
    {
        var own = Regex.Replace(ours, "[^0-9]", "");
        var seen = Regex.Replace(Regex.Replace(onSlip, "[xX*•●]", "x"), "[^0-9x]", "");
        var visible = seen.Count(char.IsDigit);
        if (own.Length < 6 || visible < 3) return false;
        if (seen.Length == own.Length) return seen.Zip(own).All(p => p.First == 'x' || p.First == p.Second);
        // the number of hidden digits is easy to misread: fall back to the visible groups in the same order
        return visible >= 4 && Regex.IsMatch(own, string.Join("[0-9]*", seen.Split('x', StringSplitOptions.RemoveEmptyEntries)));
    }

    static string? MimeOf(byte[] b) =>
        b.Length > 12 && b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg"
        : b.Length > 12 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' ? "image/png"
        : b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[8] == 'W' && b[9] == 'E' ? "image/webp"
        : null;

    public static void Setup(ModuleContext ctx)
    {
        var db = ctx.Db;
        var line = ctx.Core.Line;
        var ai = ctx.Core.Ai;
        var customers = ctx.Core.Customers;
        var dir = Path.Combine(ctx.DataDir, "slips");

        // the server stopped while reading these
        db.Run("UPDATE slips SET status = 'error', reason = 'ระบบหยุดทำงานระหว่างอ่าน กด อ่านใหม่' WHERE status = 'reading'");

        JsonObject Setting(string key) => J.ParseObject(db.Get("SELECT value FROM settings WHERE [key] = ?", key)?.Str("value"));
        (bool auto, bool reply, List<string> accounts) Settings()
        {
            var s = Setting(SettingsKey);
            var acc = J.Get(s, "accounts") is JsonArray a ? a.Select(x => J.Trim(x)).Where(x => x != "").ToList()
                : new[] { J.Trim(J.Get(Setting("receipt_settings"), "pay_account_no")) }.Where(x => x != "").ToList();
            return (!J.Has(s, "auto") || J.Truthy(s["auto"]), J.Truthy(J.Get(s, "reply")), acc);
        }
        object SettingsJson() { var (auto, reply, accounts) = Settings(); return new { auto, reply, accounts, ai = ai.IsConfigured(), line = line.IsConfigured(), from_line = ctx.FeatureOn("slips") }; }

        Row Load(long id) => db.Get("SELECT * FROM slips WHERE id = ?", id) ?? throw new Exception("ไม่พบสลิป");
        void SetStatus(long id, string status, string reason) => db.Run("UPDATE slips SET status = ?, reason = ? WHERE id = ?", status, reason, id);

        // another slip for the same transfer: same reference, or (reference misread) same amount, date and time
        Row? Twin(Row s)
        {
            if (s.Str("ref").Length >= 6 && db.Get("SELECT TOP 1 * FROM slips WHERE id <> ? AND ref = ? AND status IN ('recorded','matched','review','rejected') ORDER BY CASE WHEN status IN ('recorded','matched') THEN 0 ELSE 1 END, id", s.Val("id"), s.Str("ref")) is { } r) return r;
            if (s.Str("pay_time") == "" || s.Str("pay_date") == "" || s.Val("amount") is null) return null;
            return db.Get("SELECT TOP 1 * FROM slips WHERE id <> ? AND amount = ? AND pay_date = ? AND pay_time = ? AND status IN ('recorded','matched','review','rejected') ORDER BY CASE WHEN status IN ('recorded','matched') THEN 0 ELSE 1 END, id",
                s.Val("id"), s.Val("amount"), s.Str("pay_date"), s.Str("pay_time"));
        }

        // Adds the amount to the cell of the transfer date. Call inside Tx.
        void Record(Row s, Row row, int day, double amount, string user)
        {
            var id = s.Long("id");
            var cell = db.Get("SELECT amount, mark FROM income_cells WHERE row_id = ? AND day = ?", row.Val("id"), day);
            var total = J.Round2((cell?.DblN("amount") ?? 0) + amount);
            db.Upsert("income_cells", [("row_id", row.Val("id")), ("day", day)], ("amount", J.Num(total)), ("mark", null));
            db.Run(@"UPDATE slips SET status = 'recorded', reason = '', kind = 'income', row_id = ?, day = ?, recorded_amount = ?, prev_mark = ?, recorded_by = ?,
                     recorded_at = @localnow WHERE id = ?", row.Val("id"), day, J.Num(amount), cell?.Val("mark"), user, id);
        }

        // amounts in the month sheet equal to the slip's, up to `days` days from the transfer; the likeliest first
        List<Item> Candidates(Row s, DateOnly date, double amount, int days)
        {
            DateOnly from = date.AddDays(-days), to = date.AddDays(days);
            var linked = line.CustomersOf(s.Str("line_user_id")).Select(c => c.Long("id")).ToHashSet();
            var sender = FirstName(s.Str("sender_name"));
            var found = new List<Item>();
            foreach (var kind in new[] { "income", "expense" })
            {
                var who = kind == "income" ? "r.customer_id, r.renter_name AS label" : "r.description AS label";
                var rows = db.All($@"SELECT r.id, r.year, r.month, x.day, x.amount, c.name AS car_name, {who} FROM {kind}_cells x JOIN {kind}_rows r ON r.id = x.row_id LEFT JOIN cars c ON c.id = r.car_id
                    WHERE ABS(x.amount - ?) < 0.005 AND r.year * 12 + r.month BETWEEN ? AND ?
                    AND NOT EXISTS (SELECT 1 FROM slips m WHERE m.id <> ? AND m.match_kind = ? AND m.match_row = r.id AND m.match_day = x.day){(kind == "income"
                        ? " AND NOT EXISTS (SELECT 1 FROM slips m WHERE m.status = 'recorded' AND m.row_id = r.id AND m.day = x.day)" : "")}",
                    J.Num(amount), from.Year * 12 + from.Month, to.Year * 12 + to.Month, s.Val("id"), kind);
                var names = customers.GetMany(rows.Where(r => r.LongN("customer_id") is not null).Select(r => r.Long("customer_id")).Distinct());
                foreach (var r in rows)
                {
                    int y = (int)r.Long("year"), m = (int)r.Long("month"), d = (int)r.Long("day");
                    if (d > DateTime.DaysInMonth(y, m)) continue;
                    var on = new DateOnly(y, m, d);
                    if (on < from || on > to) continue;
                    var cust = r.LongN("customer_id");
                    var label = cust is long cid && names.TryGetValue(cid, out var c) ? c.Str("name") : r.Str("label");
                    var named = kind == "income" && (linked.Count > 0 ? cust is long id && linked.Contains(id) : sender.Length >= 2 && FirstName(label) == sender);
                    found.Add(new(kind, r.Long("id"), d, on, r.Dbl("amount"), r.Str("car_name"), label, cust, named, on.DayNumber - date.DayNumber));
                }
            }
            return [.. found.OrderByDescending(x => x.Named).ThenBy(x => Math.Abs(x.Diff)).ThenBy(x => x.Kind == "income" ? 0 : 1).ThenBy(x => x.RowId)];
        }
        object ItemJson(Item x) => new { kind = x.Kind, row_id = x.RowId, day = x.Day, date = x.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), amount = J.Num(x.Amount), car_name = x.Car, label = x.Label, named = x.Named, diff = x.Diff };

        // Money in or out: what staff chose, else a renter's slip from LINE and money into our account are income, money out of it an expense. "" = not known
        string KindOf(Row s)
        {
            if (s.Str("kind_by") != "") return s.Str("kind");
            if (s.Str("line_user_id") != "") return "income";
            var accounts = Settings().accounts;
            bool Ours(string col) => accounts.Any(a => AccountMatches(s.Str(col), a));
            bool from = Ours("sender_account"), to = Ours("receiver_account");
            if (from || to) return from && to ? "" : to ? "income" : "expense";
            return accounts.Count > 0 && s.Str("receiver_account").Count(char.IsDigit) >= 3 ? "expense" : "";
        }
        // Works the kind out again for a slip that is not used yet
        Row Sort(Row s)
        {
            var kind = KindOf(s);
            if (kind != s.Str("kind")) db.Run("UPDATE slips SET kind = ? WHERE id = ?", kind, s.Val("id"));
            return s.With("kind", kind);
        }

        // The one item this slip belongs to, or why staff must choose.
        (Item? item, string why) FindMatch(Row s)
        {
            var fromLine = s.Str("line_user_id") != "";
            if (s.DblN("amount") is not { } amount || amount <= 0) return (null, "อ่านยอดเงินไม่ได้");
            if (Date(s.Str("pay_date")) is not { } date) return (null, "อ่านวันที่โอนไม่ได้");
            var kind = KindOf(s);
            // a customer's slip pays rent. A slip from LINE is matched on the same day only: another day's rent of the same size is another payment
            var equal = Candidates(s, date, amount, fromLine ? 0 : MatchDays);
            var all = equal.Where(x => kind == "" || x.Kind == kind).ToList();
            var linked = line.CustomersOf(s.Str("line_user_id")).Count > 0;
            var list = linked || all.Any(x => x.Named) ? all.Where(x => x.Named).ToList() : all;
            if (all.Count == 0 && equal.Count > 0) return (null, kind == "income" ? "ยอดตรงกับรายจ่าย แต่สลิปนี้เป็นรายรับ ถ้าประเภทไม่ถูกให้เปลี่ยนก่อน" : "ยอดตรงกับรายรับ แต่สลิปนี้เป็นรายจ่าย ถ้าประเภทไม่ถูกให้เปลี่ยนก่อน");
            // unknown although our accounts are set: do not guess that money came in
            if (kind == "" && Settings().accounts.Count > 0 && all.Count > 0) return (null, "พบรายการที่ยอดตรงกัน แต่ไม่แน่ใจว่าเป็นรายรับหรือรายจ่าย ต้องเลือกเอง");
            if (list.Count == 0) return (null, $"ไม่พบ{(kind == "" ? "รายการ" : kind == "income" ? "รายรับ" : "รายจ่าย")}ยอด {Line.Baht(amount)} บาทที่ยังไม่มีสลิป ในช่วง {MatchDays} วันจากวันที่โอน");
            var same = list.Where(x => x.Diff == 0).ToList();
            var hit = same.Count == 1 ? same[0] : same.Count == 0 && list.Count == 1 ? list[0] : null;
            if (hit is null) return (null, $"พบ {list.Count} รายการที่ยอดตรงกัน ต้องเลือก");
            return s.Str("confidence") == "low" ? (null, "พบรายการที่ยอดตรงกัน แต่รูปไม่ชัด กรุณายืนยัน") : (hit, "");
        }
        // Call inside Tx.
        void Match(long id, string kind, long rowId, int day, string user) =>
            db.Run("UPDATE slips SET status = 'matched', reason = '', kind = ?, match_kind = ?, match_row = ?, match_day = ?, matched_by = ?, matched_at = @localnow WHERE id = ?", kind, kind, rowId, day, user, id);

        // The row to record in, or the reasons why staff must decide.
        (Row? row, List<string> why) Doubts(Row s)
        {
            var (auto, _, accounts) = Settings();
            var why = new List<string>();
            if (!auto) why.Add("ปิดการบันทึกอัตโนมัติไว้");
            var amount = s.DblN("amount") ?? 0;
            if (amount <= 0) why.Add("อ่านยอดเงินไม่ได้");
            if (s.Str("confidence") != "high") why.Add("รูปไม่ชัด AI ไม่มั่นใจ");
            if (s.Str("ai_note") != "") why.Add("AI มีข้อสังเกต");
            if (s.Str("ref").Length < 6) why.Add("อ่านเลขอ้างอิงไม่ได้");
            if (accounts.Count == 0) why.Add("ยังไม่ได้ตั้งเลขบัญชีรับโอน");
            else if (!accounts.Any(a => AccountMatches(s.Str("receiver_account"), a))) why.Add("บัญชีผู้รับไม่ตรงกับบัญชีของร้าน");

            var today = DateOnly.FromDateTime(DateTime.Now);
            var date = Date(s.Str("pay_date"));
            if (date is null) why.Add("อ่านวันที่โอนไม่ได้");
            else if (date > today) why.Add("วันที่โอนเป็นวันในอนาคต");
            else if (date < today.AddDays(-OldDays)) why.Add($"สลิปเก่ากว่า {OldDays} วัน");

            var linked = line.CustomersOf(s.Str("line_user_id"));
            if (linked.Count == 0) { why.Add(s.Str("line_user_id") == "" ? "อัปโหลดเอง ต้องเลือกรถ" : "ไลน์นี้ยังไม่ได้ผูกกับลูกค้า"); return (null, why); }
            if (date is not { } d) return (null, why);
            var rows = db.All($"SELECT * FROM income_rows WHERE year = ? AND month = ? AND car_id IS NOT NULL AND customer_id IN ({Db.Marks(linked.Count)})",
                [d.Year, d.Month, .. linked.Select(c => c.Val("id"))]);
            if (rows.Count == 0) { why.Add("ลูกค้าคนนี้ไม่มีรถในหน้าบันทึกของเดือนที่โอน"); return (null, why); }
            if (rows.Count > 1) { why.Add("ลูกค้าคนนี้เช่ารถหลายแถว ต้องเลือก"); return (null, why); }
            var row = rows[0];
            if (row.DblN("rate") is > 0 and var rate && amount > rate * 31) why.Add("ยอดสูงกว่าค่าเช่าทั้งเดือน");
            if (db.Get("SELECT 1 FROM income_cells WHERE row_id = ? AND day = ?", row.Val("id"), d.Day) is not null) why.Add("ช่องของวันนั้นมีข้อมูลอยู่แล้ว");
            return (row, why);
        }

        string DataUrl(string file)
        {
            var bytes = File.ReadAllBytes(Path.Combine(dir, file));
            return $"data:{MimeOf(bytes)};base64,{Convert.ToBase64String(bytes)}";
        }
        void SaveImage(long id, byte[] bytes)
        {
            var mime = MimeOf(bytes) ?? throw new Exception("ไฟล์รูปไม่ถูกต้อง (ใช้ JPG, PNG หรือ WebP)");
            Directory.CreateDirectory(dir);
            var name = $"{id}.{mime[6..]}";
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
            db.Run("UPDATE slips SET image = ? WHERE id = ?", name, id);
        }

        // Reads a slip in status 'reading' and records it or leaves it for staff. Errors end up on the slip, not as exceptions.
        async Task Process(long id)
        {
            try
            {
                var s = Load(id);
                if (s.Str("image") == "") { SaveImage(id, await line.Content(s.Str("message_id"))); s = Load(id); }
                var o = await ai.ReadSlip(DataUrl(s.Str("image")));
                string T(string k) { var v = J.Trim(J.Get(o, k)); return v.Length > 200 ? v[..200] : v; }
                var date = Date(T("date")) is not null ? T("date") : "";
                var time = Regex.IsMatch(T("time"), @"^\d{1,2}:\d{2}") ? T("time")[..T("time").IndexOf(':')].PadLeft(2, '0') + T("time").Substring(T("time").IndexOf(':'), 3) : "";
                db.Run(@"UPDATE slips SET amount = ?, pay_date = ?, pay_time = ?, ref = ?, sender_name = ?, sender_bank = ?, sender_account = ?, receiver_name = ?, receiver_bank = ?,
                         receiver_account = ?, confidence = ?, ai_note = ? WHERE id = ?",
                    J.ToPlain(J.Get(o, "amount")) is double a ? J.Num(J.Round2(a)) : null, date, time, NormRef(T("ref")), T("sender_name"), T("sender_bank"), T("sender_account"),
                    T("receiver_name"), T("receiver_bank"), T("receiver_account"), T("confidence"), T("note"), id);
                if (!J.Truthy(J.Get(o, "is_slip"))) { SetStatus(id, "not_slip", ""); return; }
                db.Tx(() =>
                {
                    s = Sort(Load(id));
                    if (Twin(s) is { } twin)
                    {
                        var same = twin.Str("ref") == s.Str("ref") && s.Str("ref") != "" && twin.Str("status") != "rejected";
                        SetStatus(id, same ? "duplicate" : "review", same ? $"สลิปเดียวกับ #{twin.Long("id")}" : $"อาจซ้ำกับสลิป #{twin.Long("id")}");
                        return;
                    }
                    // uploaded: always look for the amount in the sheet. From LINE: unless recording without staff is switched off
                    var uploaded = s.Str("line_user_id") == "" && s.Val("message_id") is null;
                    if (uploaded || Settings().auto)
                    {
                        var (item, no) = FindMatch(s);
                        if (item is not null) { Match(id, item.Kind, item.RowId, item.Day, "อัตโนมัติ"); return; }
                        if (uploaded) { SetStatus(id, "review", no); return; }
                    }
                    var (row, why) = Doubts(s);
                    if (row is not null && why.Count == 0) Record(s, row, Date(s.Str("pay_date"))!.Value.Day, s.Dbl("amount"), "อัตโนมัติ");
                    else SetStatus(id, "review", string.Join(" · ", why));
                });
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[slips] #{id}: {e.Message}");
                SetStatus(id, "error", e.Message);
            }
        }

        line.OnImage(async img =>
        {
            if (!ctx.IsEnabled() || !ctx.FeatureOn("slips") || img.MessageId == "") return null;
            // LINE may deliver the same event twice: the message id is unique
            var ins = db.InsertIgnore("slips", ("message_id", img.MessageId), ("line_user_id", img.UserId), ("line_name", img.DisplayName), ("in_group", img.InGroup), ("kind", "income"), ("created_at", Db.LocalNow()));
            if (ins.Changes == 0) return null;
            var id = ins.LastInsertRowid;
            await Process(id);
            if (!Settings().reply) return null;
            var s = Load(id);
            return s.Str("status") switch
            {
                "recorded" => $"ได้รับสลิปยอด {Line.Baht(s.Dbl("recorded_amount"))} บาทแล้ว ขอบคุณค่ะ",
                "matched" => $"ได้รับสลิปยอด {Line.Baht(s.Dbl("amount"))} บาทแล้ว ขอบคุณค่ะ",
                "review" => "ได้รับสลิปแล้ว เจ้าหน้าที่จะตรวจสอบและบันทึกให้ค่ะ",
                "duplicate" => "สลิปนี้เคยส่งมาแล้วค่ะ",
                _ => null, // not a slip, or it could not be read: staff see it on the slips page
            };
        });

        // ---------- routes ----------
        object View(Row s)
        {
            var o = s.Clone();
            o.Remove("message_id"); o.Remove("line_user_id");
            o["from_line"] = s.Str("line_user_id") != "";
            o["linked"] = line.CustomersOf(s.Str("line_user_id"));
            if (s.Val("row_id") is not null && db.Get(@"SELECT r.year, r.month, r.customer_id, r.renter_name, c.name AS car_name FROM income_rows r
                LEFT JOIN cars c ON c.id = r.car_id WHERE r.id = ?", s.Val("row_id")) is { } r)
                o["recorded_in"] = r.With("customer_name", r.LongN("customer_id") is long cid ? customers.Get(cid)?.Str("name") ?? r.Str("renter_name") : r.Str("renter_name"));
            if (s.Str("status") == "matched")
            {
                var k = s.Str("match_kind") == "expense" ? "expense" : "income";
                var it = db.Get($@"SELECT r.year, r.month, {(k == "income" ? "r.customer_id, r.renter_name" : "r.description")} AS label, c.name AS car_name, x.amount FROM {k}_rows r
                    LEFT JOIN cars c ON c.id = r.car_id LEFT JOIN {k}_cells x ON x.row_id = r.id AND x.day = ? WHERE r.id = ?", s.Val("match_day"), s.Val("match_row"));
                if (it?.LongN("customer_id") is long cu && customers.Get(cu) is { } who) it["label"] = who.Val("name");
                it?.Remove("customer_id");
                // the sheet can be edited afterwards
                o["matched_in"] = it?.With("same", it.DblN("amount") is double now && s.DblN("amount") is double paid && Math.Abs(now - paid) < 0.005);
            }
            if (Open.Contains(s.Str("status")) && Twin(s) is { } t) o["twin"] = new { id = t.Val("id"), status = t.Val("status") };
            return o;
        }

        var rt = ctx.Router; // the feature switch covers pictures from LINE only
        rt.Get("/slips", req =>
        {
            var st = req.Query("status");
            var where = st == "" ? "WHERE 1 = 1" : st == "open" ? "WHERE status IN ('review','error','reading')" : "WHERE status = ?";
            object?[] args = st is "" or "open" ? [] : [st];
            var kind = req.Query("kind") switch { "income" => "income", "expense" => "expense", "none" => "", _ => null };
            return new
            {
                slips = db.All($"SELECT TOP 200 * FROM slips {where}{(kind is null ? "" : " AND kind = ?")} ORDER BY id DESC", kind is null ? args : [.. args, kind]).Select(View).ToList(),
                counts = db.All("SELECT status, COUNT(*) AS n FROM slips GROUP BY status").ToDictionary(r => r.Str("status"), r => r.Long("n")),
                // of the chosen status
                kinds = db.All($"SELECT kind, COUNT(*) AS n FROM slips {where} GROUP BY kind", args).ToDictionary(r => r.Str("kind") is { Length: > 0 } k ? k : "none", r => r.Long("n")),
                settings = SettingsJson(),
            };
        });
        // slips behind the amounts of a month, for the links in the month sheet
        rt.Get("/slips/month/{y}/{m}", req => db.All(@"SELECT s.id, 'income' AS kind, s.row_id, s.day FROM slips s JOIN income_rows r ON r.id = s.row_id WHERE s.status = 'recorded' AND r.year = ? AND r.month = ?
            UNION ALL SELECT s.id, s.match_kind, s.match_row, s.match_day FROM slips s JOIN income_rows r ON r.id = s.match_row WHERE s.match_kind = 'income' AND r.year = ? AND r.month = ?
            UNION ALL SELECT s.id, s.match_kind, s.match_row, s.match_day FROM slips s JOIN expense_rows r ON r.id = s.match_row WHERE s.match_kind = 'expense' AND r.year = ? AND r.month = ? ORDER BY id",
            req.ParamLong("y"), req.ParamLong("m"), req.ParamLong("y"), req.ParamLong("m"), req.ParamLong("y"), req.ParamLong("m")));
        // ?date=&amount= as typed by staff
        rt.Get("/slips/{id}/candidates", req =>
        {
            var amount = J.NumNoComma(req.Query("amount"));
            if (Date(req.Query("date")) is not { } date || !J.IsNum(amount) || amount <= 0) return Array.Empty<object>();
            var s = Load(req.ParamLong("id"));
            return Candidates(s, date, J.Round2(amount), SearchDays).Where(x => s.Str("kind") == "" || x.Kind == s.Str("kind")).Take(30).Select(ItemJson).ToList();
        });
        // { kind }: income, expense, or "" to work it out from the accounts again
        rt.Post("/slips/{id}/kind", req =>
        {
            var kind = J.Str(J.Get(req.Body, "kind"));
            if (kind is not ("" or "income" or "expense")) throw new Exception("ประเภทสลิปไม่ถูกต้อง");
            return db.Tx(() =>
            {
                var s = Load(req.ParamLong("id"));
                if (!Open.Contains(s.Str("status"))) throw new Exception(Done.Contains(s.Str("status")) ? "สลิปนี้ใช้ไปแล้ว ต้องยกเลิกการจับคู่หรือการบันทึกก่อน" : "เปลี่ยนประเภทไม่ได้ในสถานะนี้");
                db.Run("UPDATE slips SET kind = ?, kind_by = ? WHERE id = ?", kind, kind == "" ? "" : req.Username, s.Val("id"));
                s = Sort(Load(s.Long("id")));
                if (s.Str("status") == "review" && Twin(s) is null) SetStatus(s.Long("id"), "review", FindMatch(s).why); // the former reason may be about the other kind
                return View(Load(s.Long("id")));
            });
        });
        // { kind, row_id, day, date, amount, force? }
        rt.Post("/slips/{id}/match", req =>
        {
            var id = req.ParamLong("id");
            var b = req.Body;
            return db.Tx(() =>
            {
                var s = Load(id);
                if (!Open.Contains(s.Str("status"))) throw new Exception("สลิปนี้จับคู่ไม่ได้ในสถานะนี้");
                var amount = J.NumNoComma(J.Get(b, "amount"));
                if (!J.IsNum(amount) || amount <= 0) throw new Exception("ยอดเงินไม่ถูกต้อง");
                var date = Date(J.Str(J.Get(b, "date"))) ?? throw new Exception("วันที่โอนไม่ถูกต้อง");
                if (Twin(s) is { } t && Done.Contains(t.Str("status")) && !J.Truthy(J.Get(b, "force"))) throw new Exception($"น่าจะเป็นสลิปเดียวกับ #{t.Long("id")} ที่ใช้ไปแล้ว");
                var item = Candidates(s, date, J.Round2(amount), SearchDays).FirstOrDefault(x => x.Kind == J.Str(J.Get(b, "kind")) && x.RowId == J.NumOr0(J.Get(b, "row_id")) && x.Day == J.NumOr0(J.Get(b, "day")))
                    ?? throw new Exception("รายการนี้เปลี่ยนไปแล้ว หรือมีสลิปใบอื่นแล้ว กรุณาเลือกใหม่");
                db.Run("UPDATE slips SET amount = ?, pay_date = ? WHERE id = ?", J.Num(J.Round2(amount)), J.Str(J.Get(b, "date")), id);
                Match(id, item.Kind, item.RowId, item.Day, req.Username);
                return View(Load(id));
            });
        });
        rt.Post("/slips/{id}/unmatch", req =>
        {
            var id = req.ParamLong("id");
            if (db.Run(@"UPDATE slips SET status = 'review', reason = ?, match_kind = NULL, match_row = NULL, match_day = NULL, matched_by = '', matched_at = NULL WHERE id = ? AND status = 'matched'",
                $"ยกเลิกการจับคู่โดย {req.Username}", id).Changes == 0) throw new Exception("สลิปนี้ยังไม่ได้จับคู่");
            return View(Sort(Load(id)));
        });
        // again for every waiting slip, after amounts were typed into the sheet
        rt.Post("/slips/match-all", _ => db.Tx(() =>
        {
            var n = 0;
            foreach (var row in db.All("SELECT * FROM slips WHERE status = 'review' ORDER BY pay_date, id"))
            {
                var s = Sort(row); // the accounts may have been set since
                if (Twin(s) is not null) continue;
                var (item, why) = FindMatch(s);
                if (item is not null) { Match(s.Long("id"), item.Kind, item.RowId, item.Day, "อัตโนมัติ"); n++; }
                else if (s.Str("line_user_id") == "" && s.Val("message_id") is null) SetStatus(s.Long("id"), "review", why);
            }
            return new { matched = n };
        }));
        rt.Get("/slips/{id}/image", req =>
        {
            var s = Load(req.ParamLong("id"));
            var file = Path.Combine(dir, s.Str("image"));
            if (s.Str("image") == "" || !File.Exists(file)) throw new HttpError(404, "ไม่มีรูป");
            var bytes = File.ReadAllBytes(file);
            req.Http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            req.Http.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.File(bytes, MimeOf(bytes) ?? "application/octet-stream");
        });
        rt.Put("/slips/settings", ctx.RequireAdmin, req =>
        {
            var acc = new JsonArray();
            foreach (var x in J.Get(req.Body, "accounts") as JsonArray ?? [])
            {
                var v = J.Trim(x);
                if (v == "") continue;
                if (Regex.Replace(v, "[^0-9]", "").Length < 6) throw new Exception($"เลขบัญชีไม่ถูกต้อง: {v}");
                acc.Add(v);
            }
            var o = new JsonObject { ["auto"] = J.Truthy(J.Get(req.Body, "auto")), ["reply"] = J.Truthy(J.Get(req.Body, "reply")), ["accounts"] = acc };
            db.PutSetting(SettingsKey, Js.Stringify(o));
            return SettingsJson();
        });
        rt.Post("/slips/upload", async Task<object?> (Req req) =>
        {
            var m = Regex.Match(J.Str(J.Get(req.Body, "image")), "^data:image/[a-z]+;base64,([A-Za-z0-9+/=]+)$");
            if (!m.Success) throw new Exception("ไฟล์รูปไม่ถูกต้อง");
            var bytes = Convert.FromBase64String(m.Groups[1].Value);
            if (MimeOf(bytes) is null) throw new Exception("ไฟล์รูปไม่ถูกต้อง (ใช้ JPG, PNG หรือ WebP)");
            var kind = J.Str(J.Get(req.Body, "kind"));
            if (kind is not ("" or "income" or "expense")) throw new Exception("ประเภทสลิปไม่ถูกต้อง");
            var id = db.Run("INSERT INTO slips (line_name, kind, kind_by, created_at) VALUES (?, ?, ?, @localnow)", $"อัปโหลดโดย {req.Username}", kind, kind == "" ? "" : req.Username).LastInsertRowid;
            SaveImage(id, bytes);
            await Process(id);
            return View(Load(id));
        });
        rt.Post("/slips/{id}/read", async Task<object?> (Req req) =>
        {
            var id = req.ParamLong("id");
            // claiming the slip here keeps two clicks from reading (and recording) it twice
            if (db.Run("UPDATE slips SET status = 'reading', reason = '' WHERE id = ? AND status IN ('review','error','not_slip')", id).Changes == 0) throw new Exception("สลิปนี้อ่านใหม่ไม่ได้");
            await Process(id);
            return View(Load(id));
        });
        // { row_id, date, amount, force?, link? }
        rt.Post("/slips/{id}/record", req =>
        {
            var id = req.ParamLong("id");
            var b = req.Body;
            return db.Tx(() =>
            {
                var s = Load(id);
                if (!Open.Contains(s.Str("status"))) throw new Exception(Done.Contains(s.Str("status")) ? "สลิปนี้ใช้ไปแล้ว" : "สลิปนี้บันทึกไม่ได้ในสถานะนี้");
                if (s.Str("kind") == "expense") throw new Exception("สลิปนี้เป็นรายจ่าย ถ้าเป็นรายรับให้เปลี่ยนประเภทก่อน");
                var amount = J.NumNoComma(J.Get(b, "amount"));
                if (!J.IsNum(amount) || amount <= 0 || amount > 10_000_000) throw new Exception("ยอดเงินไม่ถูกต้อง");
                var date = Date(J.Str(J.Get(b, "date"))) ?? throw new Exception("วันที่โอนไม่ถูกต้อง");
                var row = db.Get("SELECT * FROM income_rows WHERE id = ?", Js.Bind(J.NumOr0(J.Get(b, "row_id")))) ?? throw new Exception("เลือกรถ/ผู้เช่าก่อน");
                if (row.Long("year") != date.Year || row.Long("month") != date.Month) throw new Exception("แถวที่เลือกไม่ใช่เดือนเดียวกับวันที่โอน");
                if (Twin(s) is { } t && Done.Contains(t.Str("status")) && !J.Truthy(J.Get(b, "force"))) throw new Exception($"น่าจะเป็นสลิปเดียวกับ #{t.Long("id")} ที่ใช้ไปแล้ว");
                db.Run("UPDATE slips SET pay_date = ? WHERE id = ?", J.Str(J.Get(b, "date")), id);
                Record(s, row, date.Day, J.Round2(amount), req.Username);
                // staff said this LINE account is the renter's: the next slip can be recorded automatically
                if (J.Truthy(J.Get(b, "link")) && s.Str("line_user_id") != "" && !s.Truthy("in_group") && row.LongN("customer_id") is long cid)
                    line.LinkByStaff(cid, s.Str("line_user_id"), s.Str("line_name"), req.Username);
                return View(Load(id));
            });
        });
        rt.Post("/slips/{id}/undo", req =>
        {
            var id = req.ParamLong("id");
            return db.Tx(() =>
            {
                var s = Load(id);
                if (s.Str("status") != "recorded") throw new Exception("สลิปนี้ยังไม่ได้บันทึก");
                if (db.Get("SELECT 1 FROM income_rows WHERE id = ?", s.Val("row_id")) is not null)
                {
                    var cell = db.Get("SELECT amount FROM income_cells WHERE row_id = ? AND day = ?", s.Val("row_id"), s.Val("day"));
                    var left = J.Round2((cell?.DblN("amount") ?? 0) - s.Dbl("recorded_amount"));
                    if (left < 0) throw new Exception("ช่องนี้ถูกแก้ยอดในหน้าบันทึกรายเดือนแล้ว จึงหักยอดสลิปออกให้ไม่ได้ กรุณาแก้ยอดที่หน้านั้นแทน");
                    if (left > 0) db.Run("UPDATE income_cells SET amount = ? WHERE row_id = ? AND day = ?", J.Num(left), s.Val("row_id"), s.Val("day"));
                    else if (s.Truthy("prev_mark")) db.Run("UPDATE income_cells SET amount = NULL, mark = ? WHERE row_id = ? AND day = ?", s.Val("prev_mark"), s.Val("row_id"), s.Val("day"));
                    else db.Run("DELETE FROM income_cells WHERE row_id = ? AND day = ?", s.Val("row_id"), s.Val("day"));
                }
                db.Run("UPDATE slips SET status = 'review', reason = ?, row_id = NULL, day = NULL, recorded_amount = NULL, prev_mark = NULL, recorded_by = '', recorded_at = NULL WHERE id = ?",
                    $"ยกเลิกการบันทึกโดย {req.Username}", id);
                return View(Sort(Load(id)));
            });
        });
        rt.Post("/slips/{id}/reject", req =>
        {
            if (db.Run("UPDATE slips SET status = 'rejected', reason = ? WHERE id = ? AND status IN ('review','error','not_slip','duplicate')", $"ไม่ใช้ โดย {req.Username}", req.ParamLong("id")).Changes == 0) throw new Exception("เปลี่ยนสถานะไม่ได้");
            return null;
        });
        rt.Post("/slips/{id}/restore", req =>
        {
            if (db.Run("UPDATE slips SET status = 'review', reason = 'นำกลับมาตรวจ' WHERE id = ? AND status IN ('rejected','not_slip','duplicate')", req.ParamLong("id")).Changes == 0) throw new Exception("เปลี่ยนสถานะไม่ได้");
            return null;
        });
    }
}
