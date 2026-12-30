// VAT report (ภาษีซื้อ-ภาษีขาย) of the car rental, for the accountant.
// The lines follow the month sheet: one sale per income row, one purchase per expense cell. They are kept in vat_entries and
// brought up to date (Sync) whenever the report is opened, until the month is marked as sent; then they stay as they were.
//   - a sale with a paid tax invoice takes its number, date and VAT from the invoice
//   - a purchase has no VAT until staff enter it (month sheet or report); only complete tax invoices are claimed
// Lines without a source were typed in by hand.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;

namespace Ap4.Rental;

public sealed class VatReport
{
    public const string Migration = """
        CREATE TABLE vat_entries (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             kind NVARCHAR(MAX) NOT NULL CHECK (kind IN ('sale', 'purchase')),
             year BIGINT NOT NULL, month BIGINT NOT NULL,   -- tax month
             doc_date NVARCHAR(40) NOT NULL, doc_no NVARCHAR(200) NOT NULL DEFAULT '',
             party_name NVARCHAR(MAX) NOT NULL DEFAULT '', party_tax_id NVARCHAR(MAX) NOT NULL DEFAULT '', party_branch NVARCHAR(MAX) NOT NULL DEFAULT '',
             description NVARCHAR(MAX) NOT NULL DEFAULT '',
             mode NVARCHAR(20) NOT NULL,                              -- incl | excl | exempt (no VAT)
             rate FLOAT NOT NULL,
             base FLOAT NOT NULL, vat FLOAT NOT NULL, total FLOAT NOT NULL,
             claim BIGINT NOT NULL DEFAULT 0,                -- purchases: 1 = input VAT is claimed
             source NVARCHAR(200),                              -- income:<row> | expense:<row>:<day> | receipt:<id>; NULL = typed in
             sheet_row BIGINT, sheet_day BIGINT,            -- expense_rows.id + day, or income_rows.id
             source_amount FLOAT,                              -- sheet amount when the line was made or last edited
             invoice BIGINT NOT NULL DEFAULT 0,              -- sale fixed by a tax invoice of the system
             edited BIGINT NOT NULL DEFAULT 0,               -- staff filled in the details: Sync only follows the amount
             warn NVARCHAR(MAX) NOT NULL DEFAULT '',
             created_by NVARCHAR(MAX) NOT NULL DEFAULT '',
             created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSDATETIME(), 120))
           );
           CREATE UNIQUE INDEX vat_entries_source ON vat_entries(source) WHERE source IS NOT NULL;
           CREATE INDEX vat_entries_ym ON vat_entries(year, month);
           CREATE INDEX vat_entries_sheet ON vat_entries(sheet_row);
           CREATE TABLE vat_periods (
             year BIGINT NOT NULL, month BIGINT NOT NULL,
             carry_in FLOAT NOT NULL DEFAULT 0,                -- VAT credit brought forward
             sent_at NVARCHAR(40), sent_by NVARCHAR(MAX) NOT NULL DEFAULT '',  -- set = sent to the accountant, lines are locked
             PRIMARY KEY (year, month)
           );
           -- a deleted sheet row takes its lines along ; lines of a sent month stay, unlinked
           GO
           CREATE TRIGGER vat_income_gone ON income_rows AFTER DELETE AS
           BEGIN
             SET NOCOUNT ON;
             DELETE FROM vat_entries WHERE kind = 'sale' AND sheet_row IN (SELECT id FROM deleted)
               AND NOT EXISTS (SELECT 1 FROM vat_periods p WHERE p.year = vat_entries.year AND p.month = vat_entries.month AND p.sent_at IS NOT NULL);
             UPDATE vat_entries SET source = CONCAT('gone:', id), sheet_row = NULL WHERE kind = 'sale' AND sheet_row IN (SELECT id FROM deleted);
           END;
           GO
           CREATE TRIGGER vat_expense_gone ON expense_rows AFTER DELETE AS
           BEGIN
             SET NOCOUNT ON;
             DELETE FROM vat_entries WHERE kind = 'purchase' AND sheet_row IN (SELECT id FROM deleted)
               AND NOT EXISTS (SELECT 1 FROM vat_periods p WHERE p.year = vat_entries.year AND p.month = vat_entries.month AND p.sent_at IS NOT NULL);
             UPDATE vat_entries SET source = CONCAT('gone:', id), sheet_row = NULL WHERE kind = 'purchase' AND sheet_row IN (SELECT id FROM deleted);
           END;
        """;

    static readonly string[] CompanyKeys = ["company_name", "company_tax_id", "company_branch", "company_address"];
    static readonly string[] Months = ["มกราคม", "กุมภาพันธ์", "มีนาคม", "เมษายน", "พฤษภาคม", "มิถุนายน", "กรกฎาคม", "สิงหาคม", "กันยายน", "ตุลาคม", "พฤศจิกายน", "ธันวาคม"];
    static decimal R2(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero);
    static string Iso(int y, int m, long d) => $"{y:0000}-{m:00}-{Math.Min(d, DateTime.DaysInMonth(y, m)):00}";
    static string Digits13(string s) { var d = Regex.Replace(s, "[^0-9]", ""); return d.Length == 13 ? d : ""; }
    static bool Differs(double a, double b) => Math.Abs(a - b) > 0.004;

    /// <summary>One line as the sheet (and the tax invoice, if any) gives it. Invoice = fixed by a tax invoice.</summary>
    sealed record Doc(string Source, string Kind, long? Row, long? Day, string Date, string No, string Party, string TaxId, string Branch, string Desc,
        double Amount, string Mode, double? VatAmount = null, bool Invoice = false, string Warn = "");
    sealed record Summary(decimal sales, decimal sales_exempt, decimal sales_taxable, decimal output_vat, decimal purchases, decimal input_vat, decimal unclaimed_vat, decimal carry_in, decimal payable, decimal credit);

    readonly Db db;
    readonly Customers customers;
    VatReport(ModuleContext ctx) { db = ctx.Db; customers = ctx.Core.Customers; }

    string Setting(string key) => db.Get("SELECT value FROM settings WHERE [key] = ?", key)?.Str("value") ?? "";
    JsonObject Company()
    {
        var st = J.ParseObject(Setting("receipt_settings"));
        var o = new JsonObject();
        foreach (var k in CompanyKeys) o[k] = J.Trim(J.Get(st, k));
        return o;
    }
    /// <summary>How sheet income without a tax invoice treats VAT: incl | excl.</summary>
    string IncomeMode() => (Setting("vat_income_mode") is { Length: > 0 } s ? s : J.Str(J.Get(J.ParseObject(Setting("receipt_settings")), "vat_mode"))) == "excl" ? "excl" : "incl";

    List<Row> Entries(int y, int m) => db.All("SELECT * FROM vat_entries WHERE year = ? AND month = ? ORDER BY kind, doc_date, doc_no, id", y, m);
    Row? Period(int y, int m) => db.Get("SELECT * FROM vat_periods WHERE year = ? AND month = ?", y, m);
    bool Sent(int y, int m) => Period(y, m)?.Truthy("sent_at") == true;
    void CheckOpen(int y, int m)
    {
        if (Sent(y, m)) throw new Exception($"เดือน {Months[m - 1]} {y + 543} ทำเครื่องหมายส่งบัญชีแล้ว ต้องกด \"เปิดแก้ไขอีกครั้ง\" ในหน้าภาษี VAT ก่อน");
    }

    List<Doc> SheetDocs(int y, int m)
    {
        var list = new List<Doc>();
        var receipts = db.All($"SELECT *, {Receipts.TaxDateSql} AS tax_date, CASE WHEN COALESCE(JSON_VALUE(payment, '$.paid'), '') IN ('', 'false', '0') THEN 0 ELSE 1 END AS paid FROM receipts WHERE year = ? AND month = ? AND status = 'issued' ORDER BY id", y, m);
        var rows = db.All(@"SELECT r.id, r.customer_id, r.renter_name, c.name AS car_name, SUM(x.amount) AS t, MAX(CASE WHEN x.amount <> 0 THEN x.day END) AS last
            FROM income_rows r JOIN income_cells x ON x.row_id = r.id LEFT JOIN cars c ON c.id = r.car_id WHERE r.year = ? AND r.month = ? GROUP BY r.id, r.customer_id, r.renter_name, c.name, r.sort HAVING SUM(x.amount) <> 0 ORDER BY r.sort, r.id", y, m);
        var cust = customers.GetMany(rows.Select(r => r.LongN("customer_id")));
        var mode = IncomeMode();
        Doc FromInvoice(Row rc, long? row, string desc, string warn) => new(row is null ? $"receipt:{rc.Long("id")}" : $"income:{row}", "sale", row, null, rc.Str("tax_date"), rc.Str("doc_no"), rc.Str("customer_name"),
            Digits13(rc.Str("customer_tax_id")), rc.Str("customer_branch"), desc, rc.Dbl("total"), "incl", rc.Dbl("vat"), true,
            // VAT on rent is due in the month of payment: the sheet month is kept, but staff must know
            string.Join(" · ", new[] { warn, rc.Str("tax_date").StartsWith($"{y:0000}-{m:00}") ? "" : "ใบกำกับลงวันที่คนละเดือนกับตารางนี้ ตรวจเดือนที่ต้องยื่นกับผู้ทำบัญชี" }.Where(w => w != "")));
        var used = new HashSet<long>();
        foreach (var r in rows)
        {
            long id = r.Long("id");
            var sum = J.Round2(r.Dbl("t"));
            var mine = receipts.Where(x => x.Long("income_row_id") == id).ToList();
            var rc = mine.LastOrDefault(x => x.Truthy("vat_mode") && x.Truthy("paid")) ?? mine.LastOrDefault();
            var desc = $"ค่าเช่ารถ {r.Str("car_name")}".Trim();
            if (rc is not null && rc.Truthy("vat_mode") && rc.Truthy("paid"))
            {
                used.Add(rc.Long("id"));
                var net = J.Round2(rc.Dbl("total") - (rc.Str("vat_mode") == "excl" ? rc.Dbl("vat") : 0));
                list.Add(FromInvoice(rc, id, desc, Differs(net, sum) ? $"ยอดในใบกำกับ {J.Money(net)} ไม่ตรงกับรายได้ในตาราง {J.Money(sum)}" : ""));
                continue;
            }
            var c = r.LongN("customer_id") is long cid && cust.TryGetValue(cid, out var cr) ? cr : null;
            var plain = rc is not null && !rc.Truthy("vat_mode");
            list.Add(new($"income:{id}", "sale", id, null, plain && rc!.Str("issue_date").StartsWith($"{y:0000}-{m:00}") ? rc.Str("issue_date") : Iso(y, m, r.Long("last")), plain ? rc!.Str("doc_no") : "", c?.Str("name") ?? r.Str("renter_name"), Digits13(c?.Str("id_card") ?? ""), "", desc, sum, mode,
                Warn: rc is null ? "ยังไม่ออกใบกำกับภาษี" : plain ? "ใบเสร็จไม่ได้แยก VAT" : $"ใบ {rc.Str("doc_no")} ยังไม่กดรับเงิน จึงยังไม่เป็นใบกำกับภาษี"));
        }
        // a tax invoice still counts when its sheet row is gone or empty
        foreach (var rc in receipts.Where(x => x.Truthy("vat_mode") && x.Truthy("paid") && !used.Contains(x.Long("id")) && x.Dbl("total") > 0))
            list.Add(FromInvoice(rc, null, "ค่าเช่ารถ", "ไม่พบรายได้ของใบนี้ในตาราง หรือมีใบกำกับภาษีมากกว่า 1 ใบในแถวเดียวกัน"));

        foreach (var e in db.All(@"SELECT x.row_id, x.day, x.amount, r.description, r.note, c.name AS car_name, COALESCE(mt.garage, i.company, '') AS party
            FROM expense_cells x JOIN expense_rows r ON r.id = x.row_id LEFT JOIN cars c ON c.id = r.car_id
            LEFT JOIN car_maintenance mt ON r.source = CONCAT('maintenance:', mt.id) LEFT JOIN car_insurances i ON r.source = CONCAT('insurances:', i.id)
            WHERE r.year = ? AND r.month = ? AND x.amount <> 0 ORDER BY x.day, r.sort, r.id", y, m))
            list.Add(new($"expense:{e.Long("row_id")}:{e.Long("day")}", "purchase", e.Long("row_id"), e.Long("day"), Iso(y, m, e.Long("day")), "", e.Str("party"), "", "",
                string.Join(" · ", new[] { $"{e.Str("description")} {e.Str("car_name")}".Trim(), e.Str("note") }.Where(s => s != "")), J.Round2(e.Dbl("amount")), "exempt"));
        return list;
    }

    /// <summary>An expense whose VAT was entered may have moved to another day (or, for car history, month): keep the details with it.</summary>
    void FollowMoved()
    {
        foreach (var e in db.All(@"SELECT e.* FROM vat_entries e WHERE e.kind = 'purchase' AND e.edited = 1 AND e.sheet_row IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM expense_cells x JOIN expense_rows r ON r.id = x.row_id WHERE x.row_id = e.sheet_row AND x.day = e.sheet_day AND x.amount <> 0 AND r.year = e.year AND r.month = e.month)
            AND NOT EXISTS (SELECT 1 FROM vat_periods p WHERE p.year = e.year AND p.month = e.month AND p.sent_at IS NOT NULL)"))
        {
            var to = db.Get(@"SELECT x.day, r.year, r.month FROM expense_cells x JOIN expense_rows r ON r.id = x.row_id WHERE x.row_id = ? AND ABS(x.amount - ?) < 0.004
                AND NOT EXISTS (SELECT 1 FROM vat_entries v WHERE v.source = CONCAT('expense:', x.row_id, ':', x.day) AND v.edited = 1 AND v.id <> ?) ORDER BY x.day", e.Val("sheet_row"), e.Dbl("source_amount"), e.Val("id"));
            if (to is null || Sent((int)to.Long("year"), (int)to.Long("month"))) continue;
            var src = $"expense:{e.Long("sheet_row")}:{to.Long("day")}";
            db.Run("DELETE FROM vat_entries WHERE source = ? AND id <> ?", src, e.Val("id"));
            db.Run("UPDATE vat_entries SET source = ?, sheet_day = ?, year = ?, month = ? WHERE id = ?", src, to.Val("day"), to.Val("year"), to.Val("month"), e.Val("id"));
        }
    }

    /// <summary>Make the lines of an open month match the month sheet.</summary>
    void Sync(int y, int m) => db.Tx(() =>
    {
        FollowMoved();
        if (Sent(y, m)) return;
        var have = db.All("SELECT * FROM vat_entries WHERE source IS NOT NULL AND year = ? AND month = ?", y, m).ToDictionary(e => e.Str("source"));
        foreach (var d in SheetDocs(y, m))
        {
            have.Remove(d.Source, out var old);
            var keep = old is not null && old.Truthy("edited") && !d.Invoice;
            Dictionary<string, object?> c;
            if (keep)
            {
                var (_, max, _) = Vat.Split((decimal)d.Amount, old!.Str("mode"));
                decimal v = d.Kind == "purchase" || !Differs(old.Dbl("source_amount"), d.Amount) ? Math.Min((decimal)old.Dbl("vat"), max + 1) : max;
                var (b, vat, t) = Vat.Split((decimal)d.Amount, old.Str("mode"), v, true);
                c = new() { ["base"] = b, ["vat"] = vat, ["total"] = t, ["warn"] = Differs(old.Dbl("source_amount"), d.Amount) ? $"ยอดในตารางเปลี่ยนจาก {J.Money(old.Dbl("source_amount"))} เป็น {J.Money(d.Amount)} หลังกรอกข้อมูล ตรวจ VAT อีกครั้ง" : "" };
            }
            else
            {
                var (b, vat, t) = Vat.Split((decimal)d.Amount, d.Mode, (decimal?)d.VatAmount, true);
                c = new()
                {
                    ["doc_date"] = d.Date, ["doc_no"] = d.No, ["party_name"] = d.Party, ["party_tax_id"] = d.TaxId, ["party_branch"] = d.Branch, ["description"] = d.Desc,
                    ["mode"] = d.Mode, ["rate"] = Vat.Rate, ["base"] = b, ["vat"] = vat, ["total"] = t, ["claim"] = 0L, ["edited"] = 0L, ["invoice"] = d.Invoice ? 1L : 0L, ["warn"] = d.Warn, ["source_amount"] = d.Amount,
                };
            }
            if (old is null)
            {
                foreach (var (k, v) in new (string, object?)[] { ("kind", d.Kind), ("year", y), ("month", m), ("source", d.Source), ("sheet_row", d.Row), ("sheet_day", d.Day) }) c[k] = v;
                db.InsertIgnore("vat_entries", [.. c.Select(kv => (kv.Key, kv.Value)), ("created_at", Db.LocalNow())]);
            }
            else
            {
                var diff = c.Where(kv => kv.Value is decimal n ? Differs((double)n, old.Dbl(kv.Key)) : J.Str(kv.Value) != old.Str(kv.Key)).ToList();
                if (diff.Count > 0) db.Run($"UPDATE vat_entries SET {string.Join(", ", diff.Select(kv => kv.Key + " = ?"))} WHERE id = ?", [.. diff.Select(kv => kv.Value), old.Val("id")]);
            }
        }
        foreach (var e in have.Values) db.Run("DELETE FROM vat_entries WHERE id = ?", e.Val("id")); // no longer in the sheet
    });

    Summary Sum(int y, int m)
    {
        decimal ex = 0, tb = 0, ov = 0, pb = 0, iv = 0, un = 0;
        foreach (var e in Entries(y, m))
        {
            decimal b = R2((decimal)e.Dbl("base")), v = R2((decimal)e.Dbl("vat"));
            if (e.Str("kind") == "sale") { if (e.Str("mode") == "exempt") ex += b; else { tb += b; ov += v; } }
            else if (e.Truthy("claim")) { pb += b; iv += v; }
            else un += v;
        }
        var carry = R2((decimal)(Period(y, m)?.Dbl("carry_in") ?? 0));
        var net = ov - iv - carry;
        return new(ex + tb, ex, tb, ov, pb, iv, un, carry, Math.Max(net, 0), Math.Max(-net, 0));
    }

    /// <summary>Checks the form and returns the columns. A bill can mix items with and without VAT, so purchase VAT may be lower than 7%.</summary>
    Dictionary<string, object?> Clean(JsonObject b, string kind, int y, int m, double? id)
    {
        string T(string k, int max) { var s = Regex.Replace(J.Trim(J.Get(b, k)), @"\s+", " "); return s.Length > max ? s[..max] : s; }
        var date = T("doc_date", 10);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) throw new Exception("กรุณาเลือกวันที่ในเอกสาร");
        var mode = T("mode", 10);
        if (mode is not ("incl" or "excl" or "exempt")) throw new Exception("ประเภท VAT ไม่ถูกต้อง");
        var amt = J.NumNoComma(J.Get(b, "amount"));
        if (!J.IsNum(amt) || amt <= 0 || amt > 1e10) throw new Exception("จำนวนเงินต้องมากกว่า 0");
        decimal? vatTyped = null;
        if (T("vat", 20) != "")
        {
            var v = J.NumNoComma(J.Get(b, "vat"));
            if (!J.IsNum(v) || v < 0 || v > 1e10) throw new Exception("จำนวน VAT ไม่ถูกต้อง");
            vatTyped = (decimal)v;
        }
        var (bas, vat, total) = Vat.Split((decimal)amt, mode, vatTyped, kind == "purchase");
        string no = T("doc_no", 60), name = T("party_name", 200), taxId = Regex.Replace(T("party_tax_id", 30), "[^0-9]", "");
        if (taxId != "" && taxId.Length != 13) throw new Exception("เลขประจำตัวผู้เสียภาษีต้องมี 13 หลัก");
        var claim = kind == "purchase" && vat > 0 && J.Truthy(J.Get(b, "claim"));
        if (kind == "sale" && no == "") throw new Exception("กรุณากรอกเลขที่เอกสาร");
        if (claim)
        {
            var months = (y - d.Year) * 12 + (m - d.Month);
            if (months < 0) throw new Exception("ใบกำกับภาษีลงวันที่หลังเดือนภาษีนี้ จึงใช้เครดิตในเดือนนี้ไม่ได้");
            if (no == "" || name == "" || taxId == "") throw new Exception("ภาษีซื้อที่ใช้เครดิต ต้องมีเลขที่ใบกำกับภาษี ชื่อผู้ขาย และเลขประจำตัวผู้เสียภาษี (ถ้าไม่มีใบกำกับภาษี ให้เอาเครื่องหมาย \"ใช้เครดิตภาษีซื้อ\" ออก)");
            if (months > 6) throw new Exception("ใบกำกับภาษีเกิน 6 เดือนแล้ว ใช้เครดิตภาษีซื้อไม่ได้");
        }
        // one supplier invoice can cover several expenses, but not be claimed again in another month
        if (no != "" && db.Get(kind == "sale" ? "SELECT year, month FROM vat_entries WHERE kind = 'sale' AND doc_no = ? AND id <> ?"
                : "SELECT year, month FROM vat_entries WHERE kind = 'purchase' AND doc_no = ? AND id <> ? AND party_tax_id = ? AND (source IS NULL OR year <> ? OR month <> ?)",
                kind == "sale" ? [no, id ?? -1] : [no, id ?? -1, taxId, y, m]) is { } dup)
            throw new Exception($"เลขที่ {no} บันทึกไว้แล้วในเดือน {Months[dup.Long("month") - 1]} {dup.Long("year") + 543}");
        return new()
        {
            ["doc_date"] = date, ["doc_no"] = no, ["party_name"] = name, ["party_tax_id"] = taxId, ["party_branch"] = T("party_branch", 60), ["description"] = T("description", 300),
            ["mode"] = mode, ["rate"] = Vat.Rate, ["base"] = bas, ["vat"] = vat, ["total"] = total, ["claim"] = claim,
        };
    }
    void Write(object? id, Dictionary<string, object?> c)
    {
        var keys = c.Keys.ToList();
        db.Run($"UPDATE vat_entries SET {string.Join(", ", keys.Select(k => k + " = ?"))} WHERE id = ?", [.. keys.Select(k => c[k]), id]);
    }

    /// <summary>VAT of one expense cell. { vat, doc_no, doc_date, party_name, party_tax_id, party_branch, claim? }: everything empty clears it.
    /// It is claimed once the tax invoice details are complete (unless claim is false).</summary>
    public void SetExpenseVat(double rowId, double day, JsonObject b) => db.Tx(() =>
    {
        var row = db.Get("SELECT r.year, r.month, x.amount FROM expense_rows r JOIN expense_cells x ON x.row_id = r.id WHERE r.id = ? AND x.day = ?", Js.Bind(rowId), Js.Bind(day));
        if (row is null || !(row.Dbl("amount") > 0)) throw new Exception("ช่องนี้ยังไม่มียอดเงิน จึงกรอก VAT ไม่ได้");
        int y = (int)row.Long("year"), m = (int)row.Long("month");
        CheckOpen(y, m);
        Sync(y, m);
        var e = db.Get("SELECT * FROM vat_entries WHERE source = ?", $"expense:{J.NumToString(rowId)}:{J.NumToString(day)}") ?? throw new Exception("ไม่พบรายจ่ายนี้");
        string V(string k) => J.Trim(J.Get(b, k));
        if (J.NumNoComma(J.Get(b, "vat")) == 0 && V("doc_no") == "" && V("party_tax_id") == "")
        {
            db.Run("UPDATE vat_entries SET edited = 0 WHERE id = ?", e.Val("id"));
            Sync(y, m);
            return;
        }
        var body = new JsonObject { ["mode"] = "incl", ["amount"] = row.Dbl("amount"), ["vat"] = V("vat") == "" ? "0" : V("vat") };
        foreach (var k in new[] { "doc_no", "party_name", "party_tax_id", "party_branch" }) body[k] = V(k);
        body["description"] = V("description") is { Length: > 0 } ds ? ds : e.Str("description");
        body["doc_date"] = V("doc_date") is { Length: > 0 } dd ? dd : e.Str("doc_date");
        body["claim"] = V("doc_no") != "" && V("party_name") != "" && V("party_tax_id") != "" && !(J.Has(b, "claim") && !J.Truthy(b["claim"]));
        var c = Clean(body, "purchase", y, m, e.Dbl("id"));
        c["edited"] = 1; c["source_amount"] = row.Dbl("amount"); c["warn"] = "";
        Write(e.Val("id"), c);
    });

    /// <summary>VAT typed with a new expense (month sheet popup): body.vat plus the invoice fields.</summary>
    public void AddWithExpense(double rowId, double day, JsonObject b)
    {
        if (J.Trim(J.Get(b, "vat")) != "" || J.Trim(J.Get(b, "doc_no")) != "") SetExpenseVat(rowId, day, b);
    }

    public static VatReport Setup(ModuleContext ctx) { var v = new VatReport(ctx); v.Map(ctx.Router.Sub("/vat")); return v; }

    void Map(ApiRouter r)
    {
        static (int y, int m) YmOf(Req req)
        {
            double y = req.ParamNum("year"), m = req.ParamNum("month");
            return y >= 2000 && y <= 2200 && m >= 1 && m <= 12 && y == Math.Floor(y) && m == Math.Floor(m) ? ((int)y, (int)m) : throw new Exception("ปี/เดือนไม่ถูกต้อง");
        }

        r.Get("/month/{year}/{month}", req =>
        {
            var (y, m) = YmOf(req);
            var (py, pm) = m == 1 ? (y - 1, 12) : (y, m - 1);
            Sync(py, pm);
            Sync(y, m);
            var rows = Entries(y, m);
            var p = Period(y, m);
            var now = SheetDocs(y, m);
            double Sheet(string kind) => J.Round2(now.Where(d => d.Kind == kind).Sum(d => d.Amount));
            var changed = false;
            if (p?.Truthy("sent_at") == true) // the month is frozen: say so when the sheet has moved on
                foreach (var kind in new[] { "sale", "purchase" })
                    changed |= Differs(Sheet(kind), J.Round2(rows.Where(e => e.Str("kind") == kind && e.Truthy("source")).Sum(e => e.Dbl("source_amount"))));
            return new
            {
                year = y, month = m, entries = rows, summary = Sum(y, m), prev_credit = Sum(py, pm).credit, company = Company(), income_mode = IncomeMode(),
                sent_at = p?.Val("sent_at"), sent_by = p?.Str("sent_by") ?? "", changed_after_sent = changed,
            };
        });
        // entered VAT per expense cell, for the month sheet
        r.Get("/cells/{year}/{month}", req =>
        {
            var (y, m) = YmOf(req);
            Sync(y, m);
            return db.All(@"SELECT sheet_row AS row_id, sheet_day AS day, vat, claim, warn, doc_no, doc_date, party_name, party_tax_id, party_branch FROM vat_entries
                WHERE year = ? AND month = ? AND kind = 'purchase' AND edited = 1 AND sheet_row IS NOT NULL", y, m);
        });
        r.Post("/expense", req =>
        {
            var b = req.Body;
            SetExpenseVat(J.NumOr0(J.Get(b, "row_id")), J.NumOr0(J.Get(b, "day")), b);
            return null;
        });

        r.Post("/month/{year}/{month}/entries", req =>
        {
            var (y, m) = YmOf(req);
            CheckOpen(y, m);
            var kind = J.Str(J.Get(req.Body, "kind"));
            if (kind is not ("sale" or "purchase")) throw new Exception("ประเภทไม่ถูกต้อง");
            var c = Clean(req.Body, kind, y, m, null);
            c["kind"] = kind; c["year"] = y; c["month"] = m; c["created_by"] = req.Username; c["edited"] = 1;
            var keys = c.Keys.ToList();
            return new { id = db.Run($"INSERT INTO vat_entries ({string.Join(",", keys)}) VALUES ({Db.Marks(keys.Count)})", [.. keys.Select(k => c[k])]).LastInsertRowid };
        });
        Row Load(Req req)
        {
            var e = db.Get("SELECT * FROM vat_entries WHERE id = ?", req.ParamLong("id")) ?? throw new HttpError(404, "ไม่พบรายการ");
            CheckOpen((int)e.Long("year"), (int)e.Long("month"));
            return e;
        }
        r.Put("/entries/{id}", req =>
        {
            var e = Load(req);
            if (e.Truthy("source") && e.Str("kind") == "purchase") { SetExpenseVat(e.Dbl("sheet_row"), e.Dbl("sheet_day"), req.Body); return null; }
            if (e.Truthy("invoice")) throw new Exception("รายการนี้มาจากใบกำกับภาษี ให้แก้ที่ใบเสร็จ");
            var b = (JsonObject)req.Body.DeepClone();
            if (e.Truthy("source"))
                b["amount"] = SheetDocs((int)e.Long("year"), (int)e.Long("month")).FirstOrDefault(d => d.Source == e.Str("source"))?.Amount ?? throw new Exception("ไม่พบรายได้นี้ในตารางแล้ว"); // the amount belongs to the sheet
            var c = Clean(b, e.Str("kind"), (int)e.Long("year"), (int)e.Long("month"), e.Dbl("id"));
            c["edited"] = 1; c["warn"] = "";
            if (e.Truthy("source")) c["source_amount"] = J.Number(b["amount"]);
            Write(e.Val("id"), c);
            return null;
        });
        // a typed line is deleted; a line from the sheet only loses what was filled in
        r.Delete("/entries/{id}", req =>
        {
            var e = Load(req);
            if (e.Truthy("source")) db.Run("UPDATE vat_entries SET edited = 0 WHERE id = ?", e.Val("id")); else db.Run("DELETE FROM vat_entries WHERE id = ?", e.Val("id"));
            return (object?)null;
        });

        r.Put("/income-mode", req =>
        {
            var mode = J.Str(J.Get(req.Body, "mode"));
            if (mode is not ("incl" or "excl")) throw new Exception("ค่าไม่ถูกต้อง");
            db.PutSetting("vat_income_mode", mode);
            return null;
        });
        r.Put("/month/{year}/{month}/carry", req =>
        {
            var (y, m) = YmOf(req);
            CheckOpen(y, m);
            var v = J.NumNoComma(J.Get(req.Body, "carry_in"));
            if (!J.IsNum(v) || v < 0 || v > 1e10) throw new Exception("ยอดยกมาไม่ถูกต้อง");
            db.Upsert("vat_periods", [("year", y), ("month", m)], ("carry_in", R2((decimal)v)));
            return null;
        });
        r.Put("/month/{year}/{month}/sent", req =>
        {
            var (y, m) = YmOf(req);
            var on = J.Truthy(J.Get(req.Body, "sent"));
            if (on) Sync(y, m);
            db.Upsert("vat_periods", [("year", y), ("month", m)], ("sent_at", on ? DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : null), ("sent_by", on ? req.Username : ""));
            return null;
        });
        r.Get("/month/{year}/{month}/excel", req =>
        {
            var (y, m) = YmOf(req);
            Sync(y, m);
            return Results.File(Excel(Company(), Entries(y, m), Sum(y, m), y, m), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"VAT-{y}-{m:00}.xlsx");
        });
    }

    static byte[] Excel(JsonObject co, List<Row> entries, Summary s, int y, int m)
    {
        using var wb = new XLWorkbook();
        wb.Style.Font.FontName = "TH Sarabun New";
        wb.Style.Font.FontSize = 14;
        var period = $"เดือนภาษี {Months[m - 1]} {y + 543}";
        int Head(IXLWorksheet ws, string title)
        {
            ws.Cell(1, 1).Value = title;
            ws.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(18);
            ws.Cell(2, 1).Value = period;
            ws.Cell(3, 1).Value = $"ชื่อผู้ประกอบการ {J.Str(co["company_name"])}";
            ws.Cell(4, 1).Value = $"เลขประจำตัวผู้เสียภาษี {J.Str(co["company_tax_id"])}   สถานประกอบการ {J.Str(co["company_branch"])}";
            ws.Cell(5, 1).Value = $"ที่อยู่ {J.Str(co["company_address"])}";
            ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
            ws.PageSetup.FitToPages(1, 0);
            return 7;
        }

        var sum = wb.AddWorksheet("สรุป VAT");
        var r = Head(sum, "สรุปภาษีมูลค่าเพิ่ม");
        foreach (var (label, v, bold) in new (string, decimal, bool)[]
        {
            ("ยอดขายทั้งหมด (ก่อน VAT)", s.sales, false), ("หัก ยอดขายที่ได้รับยกเว้น VAT", s.sales_exempt, false), ("ยอดขายที่ต้องเสียภาษี", s.sales_taxable, false), ("ภาษีขาย", s.output_vat, true),
            ("ยอดซื้อที่มีสิทธินำภาษีซื้อมาหัก", s.purchases, false), ("ภาษีซื้อ", s.input_vat, true), ("ภาษีที่ชำระเกินยกมา", s.carry_in, false),
            ("ภาษีที่ต้องชำระ", s.payable, true), ("ภาษีที่ชำระเกิน", s.credit, true), ("(ข้อมูล) VAT ซื้อที่ไม่ใช้เครดิต", s.unclaimed_vat, false),
        })
        {
            sum.Cell(r, 1).Value = label; sum.Cell(r, 2).Value = v; sum.Cell(r, 2).Style.NumberFormat.Format = "#,##0.00";
            if (bold) sum.Range(r, 1, r, 2).Style.Font.SetBold();
            r++;
        }
        sum.Column(1).Width = 48; sum.Column(2).Width = 20;

        void Sheet(string name, string title, List<Row> rows, bool sale, string partyLabel)
        {
            var ws = wb.AddWorksheet(name);
            ws.PageSetup.PageOrientation = XLPageOrientation.Landscape;
            var top = Head(ws, title);
            string[] heads = ["ลำดับ", "วันที่", "เลขที่ใบกำกับภาษี", partyLabel, "เลขประจำตัวผู้เสียภาษี", "สถานประกอบการ", "รายการ", .. sale ? new[] { "ยอดยกเว้น VAT" } : [], "มูลค่าก่อน VAT", "VAT 7%", "รวมเงิน", "หมายเหตุ"];
            var money = heads.Length - 1; // last money column
            for (var i = 0; i < heads.Length; i++) ws.Cell(top, i + 1).Value = heads[i];
            ws.Range(top, 1, top, heads.Length).Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#E8F0FE")).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
            var row = top;
            foreach (var e in rows)
            {
                row++;
                var ex = e.Str("mode") == "exempt";
                var d = DateOnly.ParseExact(e.Str("doc_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                List<XLCellValue> v = [row - top, $"{d.Day:00}/{d.Month:00}/{d.Year + 543}", e.Str("doc_no"), e.Str("party_name"), e.Str("party_tax_id"), e.Str("party_branch"), e.Str("description")];
                if (sale) v.Add(ex ? e.Dbl("base") : 0d);
                v.Add(sale && ex ? 0d : e.Dbl("base")); v.Add(e.Dbl("vat")); v.Add(e.Dbl("total")); v.Add(e.Str("warn"));
                for (var i = 0; i < v.Count; i++) ws.Cell(row, i + 1).Value = v[i];
            }
            var last = row++;
            ws.Cell(row, 7).Value = "รวม";
            for (var c = 8; c <= money; c++)
            {
                if (last > top) ws.Cell(row, c).FormulaA1 = $"SUM({ws.Cell(top + 1, c).Address}:{ws.Cell(last, c).Address})"; else ws.Cell(row, c).Value = 0;
                ws.Range(top + 1, c, row, c).Style.NumberFormat.Format = "#,##0.00";
                ws.Column(c).Width = 15;
            }
            ws.Range(row, 1, row, heads.Length).Style.Font.SetBold();
            ws.Range(top, 1, row, heads.Length).Style.Border.SetInsideBorder(XLBorderStyleValues.Thin).Border.SetOutsideBorder(XLBorderStyleValues.Thin);
            double[] w = [7, 13, 20, 34, 21, 17, 38];
            for (var i = 0; i < w.Length; i++) ws.Column(i + 1).Width = w[i];
            ws.Column(heads.Length).Width = 40;
            ws.SheetView.FreezeRows(top);
        }
        Sheet("ภาษีขาย", "รายงานภาษีขาย", [.. entries.Where(e => e.Str("kind") == "sale")], true, "ชื่อผู้ซื้อสินค้า/ผู้รับบริการ");
        Sheet("ภาษีซื้อ", "รายงานภาษีซื้อ", [.. entries.Where(e => e.Str("kind") == "purchase" && e.Truthy("claim"))], false, "ชื่อผู้ขายสินค้า/ผู้ให้บริการ");
        var rest = entries.Where(e => e.Str("kind") == "purchase" && !e.Truthy("claim")).ToList();
        if (rest.Count > 0) Sheet("รายจ่ายไม่ใช้เครดิต", "รายจ่ายที่ไม่ใช้เครดิตภาษีซื้อ", rest, false, "ชื่อผู้ขายสินค้า/ผู้ให้บริการ");
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
