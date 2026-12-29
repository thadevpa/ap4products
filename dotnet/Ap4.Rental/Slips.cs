// Transfer slips sent to the LINE bot (or uploaded by staff): save the picture, read it with AI, and add the amount to the
// car's income row on the transfer date. It is recorded without staff only when nothing is in doubt (see Doubts);
// everything else waits on the slips page. A slip is only a picture: this never proves the money reached the account.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;
using Microsoft.AspNetCore.Http;

namespace Ap4.Rental;

public static class Slips
{
    const string SettingsKey = "slip_settings";
    const int OldDays = 3; // an older slip may be one that staff already typed in, or a reused picture
    static readonly string[] Open = ["review", "error", "not_slip", "duplicate"]; // staff can still record these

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

        JsonObject Setting(string key) => J.ParseObject(db.Get("SELECT value FROM settings WHERE key = ?", key)?.Str("value"));
        (bool auto, bool reply, List<string> accounts) Settings()
        {
            var s = Setting(SettingsKey);
            var acc = J.Get(s, "accounts") is JsonArray a ? a.Select(x => J.Trim(x)).Where(x => x != "").ToList()
                : new[] { J.Trim(J.Get(Setting("receipt_settings"), "pay_account_no")) }.Where(x => x != "").ToList();
            return (!J.Has(s, "auto") || J.Truthy(s["auto"]), J.Truthy(J.Get(s, "reply")), acc);
        }
        object SettingsJson() { var (auto, reply, accounts) = Settings(); return new { auto, reply, accounts, ai = ai.IsConfigured(), line = line.IsConfigured() }; }

        Row Load(long id) => db.Get("SELECT * FROM slips WHERE id = ?", id) ?? throw new Exception("ไม่พบสลิป");
        void SetStatus(long id, string status, string reason) => db.Run("UPDATE slips SET status = ?, reason = ? WHERE id = ?", status, reason, id);

        // another slip for the same transfer: same reference, or (reference misread) same amount, date and time
        Row? Twin(Row s)
        {
            if (s.Str("ref").Length >= 6 && db.Get("SELECT * FROM slips WHERE id <> ? AND ref = ? AND status IN ('recorded','review','rejected') ORDER BY status = 'recorded' DESC, id LIMIT 1", s.Val("id"), s.Str("ref")) is { } r) return r;
            if (s.Str("pay_time") == "" || s.Str("pay_date") == "" || s.Val("amount") is null) return null;
            return db.Get("SELECT * FROM slips WHERE id <> ? AND amount = ? AND pay_date = ? AND pay_time = ? AND status IN ('recorded','review','rejected') ORDER BY status = 'recorded' DESC, id LIMIT 1",
                s.Val("id"), s.Val("amount"), s.Str("pay_date"), s.Str("pay_time"));
        }

        // Adds the amount to the cell of the transfer date. Call inside Tx.
        void Record(Row s, Row row, int day, double amount, string user)
        {
            var id = s.Long("id");
            var cell = db.Get("SELECT amount, mark FROM income_cells WHERE row_id = ? AND day = ?", row.Val("id"), day);
            var total = J.Round2((cell?.DblN("amount") ?? 0) + amount);
            db.Run(@"INSERT INTO income_cells (row_id, day, amount, mark) VALUES (?, ?, ?, NULL)
                     ON CONFLICT(row_id, day) DO UPDATE SET amount = excluded.amount, mark = NULL", row.Val("id"), day, J.Num(total));
            db.Run(@"UPDATE slips SET status = 'recorded', reason = '', row_id = ?, day = ?, recorded_amount = ?, prev_mark = ?, recorded_by = ?,
                     recorded_at = datetime('now', 'localtime') WHERE id = ?", row.Val("id"), day, J.Num(amount), cell?.Val("mark"), user, id);
        }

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
                db.Run(@"UPDATE slips SET amount = ?, pay_date = ?, pay_time = ?, ref = ?, sender_name = ?, sender_bank = ?, receiver_name = ?, receiver_bank = ?,
                         receiver_account = ?, confidence = ?, ai_note = ? WHERE id = ?",
                    J.ToPlain(J.Get(o, "amount")) is double a ? J.Num(J.Round2(a)) : null, date, time, NormRef(T("ref")), T("sender_name"), T("sender_bank"),
                    T("receiver_name"), T("receiver_bank"), T("receiver_account"), T("confidence"), T("note"), id);
                if (!J.Truthy(J.Get(o, "is_slip"))) { SetStatus(id, "not_slip", ""); return; }
                db.Tx(() =>
                {
                    s = Load(id);
                    if (Twin(s) is { } twin)
                    {
                        var same = twin.Str("ref") == s.Str("ref") && s.Str("ref") != "" && twin.Str("status") != "rejected";
                        SetStatus(id, same ? "duplicate" : "review", same ? $"สลิปเดียวกับ #{twin.Long("id")}" : $"อาจซ้ำกับสลิป #{twin.Long("id")}");
                        return;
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
            var ins = db.Run("INSERT OR IGNORE INTO slips (message_id, line_user_id, line_name, in_group) VALUES (?, ?, ?, ?)", img.MessageId, img.UserId, img.DisplayName, img.InGroup);
            if (ins.Changes == 0) return null;
            var id = ins.LastInsertRowid;
            await Process(id);
            if (!Settings().reply) return null;
            var s = Load(id);
            return s.Str("status") switch
            {
                "recorded" => $"ได้รับสลิปยอด {Line.Baht(s.Dbl("recorded_amount"))} บาทแล้ว ขอบคุณค่ะ",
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
            if (Open.Contains(s.Str("status")) && Twin(s) is { } t) o["twin"] = new { id = t.Val("id"), status = t.Val("status") };
            return o;
        }

        var rt = ctx.Router.Sub("", _ => Task.FromResult<IResult?>(ctx.FeatureOn("slips") ? null
            : ApiRouter.Json(new { error = "ฟีเจอร์อ่านสลิปปิดอยู่ (เปิดได้ที่ ตั้งค่าระบบ › โมดูล)" }, 404)));
        rt.Get("/slips", req =>
        {
            var st = req.Query("status");
            var where = st == "" ? "" : st == "open" ? "WHERE status IN ('review','error','reading')" : "WHERE status = ?";
            object?[] args = st is "" or "open" ? [] : [st];
            return new
            {
                slips = db.All($"SELECT * FROM slips {where} ORDER BY id DESC LIMIT 200", args).Select(View).ToList(),
                counts = db.All("SELECT status, COUNT(*) AS n FROM slips GROUP BY status").ToDictionary(r => r.Str("status"), r => r.Long("n")),
                settings = SettingsJson(),
            };
        });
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
            db.Run("INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value", SettingsKey, Js.Stringify(o));
            return SettingsJson();
        });
        rt.Post("/slips/upload", async Task<object?> (Req req) =>
        {
            var m = Regex.Match(J.Str(J.Get(req.Body, "image")), "^data:image/[a-z]+;base64,([A-Za-z0-9+/=]+)$");
            if (!m.Success) throw new Exception("ไฟล์รูปไม่ถูกต้อง");
            var bytes = Convert.FromBase64String(m.Groups[1].Value);
            if (MimeOf(bytes) is null) throw new Exception("ไฟล์รูปไม่ถูกต้อง (ใช้ JPG, PNG หรือ WebP)");
            var id = db.Run("INSERT INTO slips (line_name) VALUES (?)", $"อัปโหลดโดย {req.Username}").LastInsertRowid;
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
                if (!Open.Contains(s.Str("status"))) throw new Exception(s.Str("status") == "recorded" ? "สลิปนี้บันทึกไปแล้ว" : "สลิปนี้บันทึกไม่ได้ในสถานะนี้");
                var amount = J.NumNoComma(J.Get(b, "amount"));
                if (!J.IsNum(amount) || amount <= 0 || amount > 10_000_000) throw new Exception("ยอดเงินไม่ถูกต้อง");
                var date = Date(J.Str(J.Get(b, "date"))) ?? throw new Exception("วันที่โอนไม่ถูกต้อง");
                var row = db.Get("SELECT * FROM income_rows WHERE id = ?", Js.Bind(J.NumOr0(J.Get(b, "row_id")))) ?? throw new Exception("เลือกรถ/ผู้เช่าก่อน");
                if (row.Long("year") != date.Year || row.Long("month") != date.Month) throw new Exception("แถวที่เลือกไม่ใช่เดือนเดียวกับวันที่โอน");
                if (Twin(s) is { } t && t.Str("status") == "recorded" && !J.Truthy(J.Get(b, "force"))) throw new Exception($"น่าจะเป็นสลิปเดียวกับ #{t.Long("id")} ที่บันทึกไปแล้ว");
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
                return View(Load(id));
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
