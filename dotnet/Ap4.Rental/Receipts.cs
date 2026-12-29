// Monthly invoices/receipts (ใบแจ้งหนี้/ใบเสร็จรับเงิน) generated from a month's income rows.
// One receipt per income row; items are an editable JSON list. Numbering: prefix + YYYY + MM + running number.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ap4.Core;

namespace Ap4.Rental;

public static class Receipts
{
    const string SettingsKey = "receipt_settings";
    static readonly string[] SettingKeys = ["company_name", "company_address", "company_phone", "company_tax_id", "company_branch", "seller",
        "prefix", "run_digits", "pay_method", "pay_bank", "customer_branch", "logo", "stamp",
        "vat_mode", "default_paid", "due_days", "pay_account_name", "pay_account_no"];
    static readonly string[] Methods = ["เงินสด", "เช็ค", "โอนเงิน", "บัตรเครดิต"];
    static readonly string[] Abbr = ["ม.ค.", "ก.พ.", "มี.ค.", "เม.ย.", "พ.ค.", "มิ.ย.", "ก.ค.", "ส.ค.", "ก.ย.", "ต.ค.", "พ.ย.", "ธ.ค."];
    static readonly string[] PublicKeys = ["company_name", "company_address", "company_phone", "company_tax_id", "company_branch", "seller", "logo", "stamp"];
    const string Defaults = """{"prefix":"INV","run_digits":3,"pay_method":"โอนเงิน","customer_branch":"สำนักงานใหญ่","vat_mode":"","default_paid":false,"due_days":0}""";

    static readonly Regex ImageRx = new(@"^data:image/(png|jpe?g|gif|webp);base64,");
    static readonly Regex PrefixRx = new(@"^[A-Za-z0-9\-_/]*\z");
    static readonly Regex TokenRx = new(@"^[A-Za-z0-9_-]{20,}\z");

    static double Round2(double n) => J.Round2(n);

    // new Date(y, m - 1, d + n) as YYYY-MM-DD
    static string AddDays(string s, object? n)
    {
        var p = s.Split('-').Select(x => J.Number(x)).ToArray();
        var add = J.NumOr0(n);
        var t = new DateTime((int)p[0], 1, 1).AddMonths((int)p[1] - 1).AddDays(Math.Truncate(p[2] + add) - 1);
        return t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>Date printed on a tax invoice: rent is a service, so VAT is due when the money is received.</summary>
    internal const string TaxDateSql = "COALESCE(NULLIF(json_extract(payment, '$.date'), ''), issue_date)";

    static string VatMode(JsonNode? v) => J.Str(v) is "incl" or "excl" ? J.Str(v) : "";
    static (double vat, double total) WithVat(double sum, string mode) { var (_, v, t) = Vat.Split((decimal)sum, mode); return ((double)v, (double)t); }

    sealed record Item(string description, double qty, double unit_price);

    static double Total(IEnumerable<(double qty, double price)> items) => Round2(items.Aggregate(0.0, (s, it) => s + Round2(it.qty * it.price)));
    static double Total(JsonNode? items) => Total((items as JsonArray ?? []).Select(it => (Js.NumProp(it, "qty"), Js.NumProp(it, "unit_price"))));

    public static void Setup(ModuleContext ctx)
    {
        var db = ctx.Db;
        var customers = ctx.Core.Customers;
        var line = ctx.Core.Line;

        JsonObject GetSettings()
        {
            var o = (JsonObject)JsonNode.Parse(Defaults)!;
            var r = db.Get("SELECT value FROM settings WHERE key = ?", SettingsKey);
            if (r is not null && Js.Parse(r.Str("value")) is JsonObject saved)
                foreach (var (k, v) in saved.ToList()) o[k] = v?.DeepClone();
            return o;
        }
        // what the law requires of the seller on a full tax invoice
        void CheckSeller(JsonObject st)
        {
            var miss = new[] { ("company_name", "ชื่อกิจการ"), ("company_address", "ที่อยู่"), ("company_branch", "สาขา") }.Where(x => J.Trim(st[x.Item1]) == "").Select(x => x.Item2).ToList();
            if (J.Str(st["company_tax_id"]).Count(char.IsAsciiDigit) != 13) miss.Add("เลขผู้เสียภาษี 13 หลัก");
            if (miss.Count > 0) throw new Exception($"ออกใบกำกับภาษีต้องกรอกใน \"ตั้งค่าหัวเอกสาร\" ให้ครบ: {string.Join(", ", miss)}");
        }
        JsonObject SaveSettings(JsonObject body)
        {
            var cur = GetSettings();
            foreach (var k in SettingKeys) if (J.Has(body, k)) cur[k] = body[k]?.DeepClone();
            foreach (var k in new[] { "logo", "stamp" })
            {
                var v = cur[k];
                if (J.Truthy(v) && !ImageRx.IsMatch(J.Str(v))) throw new Exception("ไฟล์รูปไม่ถูกต้อง");
                var len = J.ToPlain(v) is string s ? s.Length : v is JsonArray a ? a.Count : 0;
                if (J.Truthy(v) && len > 1_500_000) throw new Exception("รูปใหญ่เกินไป (ไม่เกิน ~1MB)");
            }
            var prefix = J.Trim(cur["prefix"]);
            cur["prefix"] = prefix;
            if (!PrefixRx.IsMatch(prefix)) throw new Exception("คำนำหน้าเลขที่ใช้ได้เฉพาะ A-Z 0-9 - _ /");
            var rd = J.Number(cur["run_digits"]);
            cur["run_digits"] = Js.NumNode(Math.Min(Math.Max(Js.Truthy(rd) ? rd : 3, 1), 6));
            var dp = J.ToPlain(cur["default_paid"]);
            cur["default_paid"] = dp is true or "true" or 1d;
            var dd = J.Number(cur["due_days"]);
            cur["due_days"] = Js.NumNode(Math.Min(Math.Max(J.JsRound(Js.Truthy(dd) ? dd : 0), 0), 90));
            cur["vat_mode"] = VatMode(cur["vat_mode"]);
            if (J.Truthy(cur["vat_mode"])) CheckSeller(cur);
            db.Run("INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value", SettingsKey, Js.Stringify(cur));
            return cur;
        }

        Row? Load(double id)
        {
            var r = db.Get("SELECT * FROM receipts WHERE id = ?", Js.Bind(id));
            if (r is null) return null;
            return r.Clone()
                .With("items", Js.Parse(J.Truthy(r.Val("items")) ? r.Str("items") : "[]"))
                .With("payment", Js.Parse(J.Truthy(r.Val("payment")) ? r.Str("payment") : "{}"));
        }

        string EnsureToken(Row rec)
        {
            if (rec.Truthy("share_token")) return rec.Str("share_token");
            var t = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            db.Run("UPDATE receipts SET share_token = ? WHERE id = ?", t, rec.Val("id"));
            rec["share_token"] = t;
            return t;
        }
        string ShareUrl(Row rec)
        {
            var url = line.PublicUrl($"/m/rental/receipt-print.html?t={EnsureToken(rec)}");
            if (string.IsNullOrEmpty(url) || !url.StartsWith("https://", StringComparison.Ordinal)) throw new Exception("ต้องตั้ง \"URL สาธารณะ\" แบบ https ในหน้า ตั้งค่าระบบ › LINE ก่อน");
            return url;
        }
        object LineInfo() => new { configured = line.IsConfigured(), public_url = line.PublicUrl() is { Length: > 0 } u ? u : "" };

        // list view of a receipt: paid flag, overdue days
        Dictionary<string, object?> Summary(Row r)
        {
            var p = J.ParseObject(J.Truthy(r.Val("payment")) ? r.Str("payment") : "{}");
            var today = Js.Today();
            var due = r.Val("due_date");
            object? od = 0L;
            if (!J.Truthy(p["paid"]) && r.Val("status") is "issued" && J.Truthy(due) && string.CompareOrdinal(J.Str(due), today) < 0)
                od = DateTime.TryParseExact(J.Str(due), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dd) && Js.IsoRx.IsMatch(J.Str(due))
                    ? (long)(DateTime.ParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture) - dd).TotalDays
                    : null; // new Date(invalid) -> NaN -> null
            var pd = p["date"];
            return new Dictionary<string, object?>
            {
                ["id"] = r.Val("id"), ["doc_no"] = r.Val("doc_no"), ["year"] = r.Val("year"), ["month"] = r.Val("month"), ["income_row_id"] = r.Val("income_row_id"),
                ["customer_id"] = r.Val("customer_id"), ["customer_name"] = r.Val("customer_name"), ["issue_date"] = r.Val("issue_date"), ["due_date"] = r.Val("due_date"),
                ["total"] = r.Val("total"), ["vat"] = r.Val("vat"), ["vat_mode"] = r.Val("vat_mode"), ["status"] = r.Val("status"),
                ["no_address"] = r.Truthy("vat_mode") && (r.Str("customer_name").Trim() == "" || r.Str("customer_address").Trim() == ""), // not a full tax invoice
                ["paid"] = J.Truthy(p["paid"]), ["paid_date"] = J.Truthy(pd) ? pd!.DeepClone() : "", ["overdue_days"] = od,
                ["line_sent_at"] = r.Val("line_sent_at"), ["reminded_at"] = r.Val("reminded_at"), ["remind_count"] = r.Val("remind_count"),
            };
        }

        // Document number: <prefix><YYYY><MM><running>, e.g. INV202611001. YYYY/MM = the rental month billed;
        // the running number restarts every month.
        string NextNumber(object? year, object? month)
        {
            var st = GetSettings();
            var bas = J.Str(st["prefix"]) + J.Str(year) + Js.PadStart(J.Str(month), 2);
            var re = new Regex("^" + Regex.Escape(bas) + "([0-9]+)\\z");
            double max = 0;
            foreach (var row in db.All("SELECT doc_no FROM receipts WHERE substr(doc_no, 1, ?) = ?", bas.Length, bas))
            {
                var m = re.Match(row.Str("doc_no"));
                if (m.Success) max = Math.Max(max, double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            }
            return bas + Js.PadStart(J.NumToString(max + 1), J.Number(st["run_digits"]));
        }

        // Build draft line items from an income row: days charged at the row's rate, plus other amounts grouped by value.
        List<Item> DraftItems(Row row, string carName)
        {
            var cells = db.All("SELECT day, amount FROM income_cells WHERE row_id = ? AND amount IS NOT NULL AND amount <> 0 ORDER BY day", row.Val("id"));
            var year = row.Dbl("year"); var month = row.Dbl("month");
            var yy = Js.PadStart(J.NumToString((year + 543) % 100), 2);
            var mi = (int)month - 1;
            var ab = mi >= 0 && mi < 12 ? Abbr[mi] : "undefined";
            var period = $"1 {ab} {yy} - {Js.DaysIn(year, month)} {ab} {yy}";
            var order = new List<double>();
            var groups = new Dictionary<double, List<string>>();
            foreach (var c in cells)
            {
                var amt = c.Dbl("amount");
                if (!groups.TryGetValue(amt, out var list)) { groups[amt] = list = []; order.Add(amt); }
                list.Add(c.Str("day"));
            }
            double? rate = row.Val("rate") is null ? null : row.Dbl("rate");
            var amounts = order.OrderBy(a => rate is double rt && a == rt ? 0 : 1).ThenBy(a => -groups[a].Count).ToList(); // stable, like Array.sort
            return amounts.Select((amt, i) =>
            {
                var days = groups[amt];
                return new Item(i == 0 ? $"{carName}\n{period}" : $"{carName} (วันที่ {string.Join(", ", days)})", days.Count, amt);
            }).ToList();
        }

        static JsonArray ItemsJson(IEnumerable<Item> items) => new([.. items.Select(it => (JsonNode)new JsonObject
        {
            ["description"] = it.description, ["qty"] = Js.NumNode(it.qty), ["unit_price"] = Js.NumNode(it.unit_price),
        })]);

        List<Item> CleanItems(JsonNode? items)
        {
            if (items is not JsonArray arr) throw new Exception("รายการไม่ถูกต้อง");
            return arr.Select(it =>
            {
                if (it is null) throw new Exception("Cannot read properties of null (reading 'description')");
                var o = it as JsonObject;
                var desc = J.Str(o?["description"]);
                if (desc.Length > 500) desc = desc[..500];
                var qty = Js.NumProp(o, "qty");
                var up = J.NumNoComma(o?["unit_price"]);
                return new Item(desc, Js.Truthy(qty) ? qty : 0, Js.Truthy(up) ? up : 0);
            }).Where(it => it.description.Trim() != "" || it.qty != 0 || it.unit_price != 0).ToList();
        }

        (bool skipped, long? id) CreateFromRow(double rowId, JsonObject opts)
        {
            var row = db.Get("SELECT r.*, c.name AS car_name FROM income_rows r LEFT JOIN cars c ON c.id = r.car_id WHERE r.id = ?", Js.Bind(rowId))
                ?? throw new Exception("ไม่พบแถวรายได้");
            var exists = db.Get("SELECT id FROM receipts WHERE income_row_id = ? AND status <> 'void'", row.Val("id"));
            if (exists is not null) return (true, exists.Long("id"));
            var items = DraftItems(row, row.Truthy("car_name") ? row.Str("car_name") : "ค่าเช่ารถ");
            if (items.Count == 0) return (true, null);
            var st = GetSettings();
            var cust = row.Truthy("customer_id") ? customers.Get(row.Long("customer_id")) : null;
            string Or(Row? c, string k) => c is not null && c.Truthy(k) ? c.Str(k) : "";
            var issue = Js.IsDateStr(J.Get(opts, "issue_date")) ? J.Str(J.Get(opts, "issue_date")) : Js.Today();
            var vatMode = VatMode(st["vat_mode"]);
            var (vat, sum) = WithVat(Total(items.Select(it => (it.qty, it.unit_price))), vatMode);
            object? StOr(string k, string dflt) => J.Truthy(st[k]) ? (st[k] is JsonValue ? J.ToPlain(st[k]) : Js.Stringify(st[k])) : dflt;
            JsonNode? StNode(string k, string dflt) => J.Truthy(st[k]) ? st[k]!.DeepClone() : JsonValue.Create(dflt);
            var payment = J.Truthy(st["default_paid"])
                ? new JsonObject { ["paid"] = true, ["method"] = StNode("pay_method", "โอนเงิน"), ["bank"] = StNode("pay_bank", ""), ["ref"] = "", ["date"] = issue, ["amount"] = Js.NumNode(sum) }
                : new JsonObject { ["paid"] = false, ["method"] = StNode("pay_method", "โอนเงิน"), ["bank"] = StNode("pay_bank", ""), ["ref"] = "", ["date"] = "", ["amount"] = "" };
            var rec = new Dictionary<string, object?>
            {
                ["doc_no"] = NextNumber(row.Val("year"), row.Val("month")), ["year"] = row.Val("year"), ["month"] = row.Val("month"), ["income_row_id"] = row.Val("id"), ["car_id"] = row.Val("car_id"),
                ["customer_id"] = row.Val("customer_id"),
                ["customer_name"] = Or(cust, "name") is { Length: > 0 } cn ? cn : row.Truthy("renter_name") ? row.Str("renter_name") : "",
                ["customer_address"] = Or(cust, "address"), ["customer_tax_id"] = Or(cust, "id_card"), ["customer_phone"] = Or(cust, "phone"),
                ["customer_branch"] = StOr("customer_branch", ""),
                ["issue_date"] = issue, ["due_date"] = AddDays(issue, J.ToPlain(st["due_days"])), ["items"] = Js.Stringify(ItemsJson(items)), ["total"] = J.Num(sum), ["vat_mode"] = vatMode, ["vat"] = vat, ["note"] = "",
                // unpaid by default = an invoice; staff tick "รับเงินแล้ว" when the money arrives (setting default_paid flips this)
                ["payment"] = Js.Stringify(payment),
                ["status"] = "issued",
            };
            var keys = rec.Keys.ToList();
            var r = db.Run($"INSERT INTO receipts ({string.Join(",", keys)}) VALUES ({Db.Marks(keys.Count)})", [.. keys.Select(k => rec[k])]);
            return (false, r.LastInsertRowid);
        }

        Row? Update(double id, JsonObject body)
        {
            var prev = Load(id) ?? throw new Exception("ไม่พบใบเสร็จ");
            var bodyItems = J.Get(body, "items");
            List<Item>? cleaned = J.Truthy(bodyItems) ? CleanItems(bodyItems) : null;
            var p = prev.Val("payment") is JsonObject pp ? (JsonObject)pp.DeepClone() : new JsonObject();
            if (J.Get(body, "payment") is JsonObject bp) foreach (var (k, v) in bp.ToList()) p[k] = v?.DeepClone();
            var method = J.ToPlain(p["method"]);
            var amount = J.ToPlain(p["amount"]);
            var amt = J.NumNoComma(p["amount"]);
            var payment = new JsonObject
            {
                ["paid"] = J.Truthy(p["paid"]),
                ["method"] = method is string ms && Methods.Contains(ms) ? ms : "",
                ["bank"] = J.Truthy(p["bank"]) ? J.Str(p["bank"]) : "",
                ["ref"] = J.Truthy(p["ref"]) ? J.Str(p["ref"]) : "",
                ["date"] = Js.IsDateStr(p["date"]) ? J.Str(p["date"]) : "",
                ["amount"] = amount is null or "" ? "" : Js.NumNode(Js.Truthy(amt) ? amt : 0),
            };
            var dn = J.Get(body, "doc_no");
            var docNo = dn is not null ? J.Trim(dn) : prev.Str("doc_no");
            if (docNo == "") throw new Exception("กรุณากรอกเลขที่");
            if (db.Get("SELECT id FROM receipts WHERE doc_no = ? AND id <> ?", docNo, Js.Bind(id)) is not null) throw new Exception($"เลขที่ {docNo} ถูกใช้แล้ว");
            object? Str(string k) => J.Get(body, k) is { } v ? J.Trim(v) : prev.Val(k);
            var status = J.ToPlain(J.Get(body, "status"));
            var vatMode = J.Has(body, "vat_mode") ? VatMode(J.Get(body, "vat_mode")) : prev.Str("vat_mode");
            if (vatMode != "" && vatMode != prev.Str("vat_mode")) CheckSeller(GetSettings());
            var (vat, total) = WithVat(cleaned is not null ? Total(cleaned.Select(it => (it.qty, it.unit_price))) : Total(prev.Val("items") as JsonNode), vatMode);
            var row = new Dictionary<string, object?>
            {
                ["doc_no"] = docNo, ["customer_name"] = Str("customer_name"), ["customer_address"] = Str("customer_address"), ["customer_tax_id"] = Str("customer_tax_id"),
                ["customer_phone"] = Str("customer_phone"), ["customer_branch"] = Str("customer_branch"),
                ["issue_date"] = Js.IsDateStr(J.Get(body, "issue_date")) ? J.Str(J.Get(body, "issue_date")) : prev.Val("issue_date"),
                ["due_date"] = Js.IsDateStr(J.Get(body, "due_date")) ? J.Str(J.Get(body, "due_date")) : prev.Val("due_date"),
                ["items"] = cleaned is not null ? Js.Stringify(ItemsJson(cleaned)) : Js.Stringify(prev.Val("items") as JsonNode),
                ["total"] = Js.Bind(total), ["vat_mode"] = vatMode, ["vat"] = vat,
                ["note"] = Str("note"), ["payment"] = Js.Stringify(payment),
                ["status"] = status is "issued" or "void" ? status : prev.Val("status"),
            };
            var keys = row.Keys.ToList();
            db.Run($"UPDATE receipts SET {string.Join(", ", keys.Select(k => $"{k} = ?"))}, updated_at = datetime('now') WHERE id = ?", [.. keys.Select(k => row[k]), Js.Bind(id)]);
            return Load(id);
        }

        (double y, double m) Ym(Req req)
        {
            double y = req.ParamNum("year"), m = req.ParamNum("month");
            if (!(y >= 2000 && y <= 2200) || !(m >= 1 && m <= 12)) throw new Exception("ปี/เดือนไม่ถูกต้อง");
            return (y, m);
        }

        var r = ctx.Router.Sub("/receipts");
        r.Get("/settings", _ => GetSettings());
        r.Put("/settings", req => SaveSettings(req.Body));

        // Month overview: every income row with its income total and its receipt (if any)
        r.Get("/month/{year}/{month}", req =>
        {
            var (y, m) = Ym(req);
            var rows = db.All(@"SELECT r.id, r.renter_name, r.customer_id, r.rate, r.car_id, c.name AS car_name,
        (SELECT COALESCE(SUM(amount), 0) FROM income_cells WHERE row_id = r.id) AS income,
        (SELECT COUNT(*) FROM income_cells WHERE row_id = r.id AND amount IS NOT NULL AND amount <> 0) AS days
      FROM income_rows r LEFT JOIN cars c ON c.id = r.car_id WHERE r.year = ? AND r.month = ? ORDER BY r.sort, r.id", Js.Bind(y), Js.Bind(m));
            var cust = customers.GetMany(rows.Select(x => x.LongN("customer_id")));
            var recs = db.All("SELECT * FROM receipts WHERE year = ? AND month = ? ORDER BY doc_no", Js.Bind(y), Js.Bind(m)).Select(Summary).ToList();
            foreach (var x in rows)
            {
                var name = x.LongN("customer_id") is long cid && cust.TryGetValue(cid, out var c) ? c.Str("name") : "";
                x["customer_name"] = name != "" ? name : x.Val("renter_name");
                x["receipts"] = recs.Where(rc => rc["income_row_id"] is long rid && x.Val("id") is long xid && rid == xid).ToList();
            }
            return new
            {
                year = Js.Out(y), month = Js.Out(m), rows, receipts = recs, next_no = NextNumber(Js.Out(y), Js.Out(m)), line = LineInfo(),
                links = new SortedDictionary<long, Row>(line.LinksOf(rows.Select(x => x.LongN("customer_id")))),
            };
        });

        // Generate receipts. body: { row_ids?: [..], issue_date? } — without row_ids, every row with income and no receipt.
        r.Post("/month/{year}/{month}/generate", req =>
        {
            var (y, m) = Ym(req);
            var body = req.Body;
            var ids = J.Get(body, "row_ids") is JsonArray ra && ra.Count > 0
                ? ra.Select(J.Number).ToList()
                : db.All("SELECT id FROM income_rows WHERE year = ? AND month = ? ORDER BY sort, id", Js.Bind(y), Js.Bind(m)).Select(x => x.Dbl("id")).ToList();
            return db.Tx(() =>
            {
                var created = new List<long>();
                long skipped = 0;
                foreach (var id in ids)
                {
                    var res = CreateFromRow(id, body);
                    if (res.skipped) skipped++; else created.Add(res.id!.Value);
                }
                return (object?)new { created, skipped };
            });
        });

        // overdue = issued, not paid, past its due date (across all months)
        r.Get("/overdue", _ =>
        {
            var list = db.All("SELECT * FROM receipts WHERE status = 'issued' AND due_date < ? ORDER BY due_date, doc_no", Js.Today())
                .Select(Summary).Where(x => !(bool)x["paid"]!).ToList();
            return new { receipts = list, links = new SortedDictionary<long, Row>(line.LinksOf(list.Select(x => x["customer_id"] is long l ? l : (long?)null))), line = LineInfo() };
        });

        // quick "money received" from the list: paid today (or body.date) for the full amount
        r.Post("/{id}/paid", req =>
        {
            var rec = Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบใบเสร็จ");
            var date = Js.IsDateStr(J.Get(req.Body, "date")) ? J.Str(J.Get(req.Body, "date")) : Js.Today();
            var pay = rec.Val("payment") is JsonObject po ? (JsonObject)po.DeepClone() : new JsonObject();
            pay["paid"] = true; pay["date"] = date; pay["amount"] = rec.Val("total") is null ? null : Js.NumNode(rec.Dbl("total"));
            var body = (JsonObject)Js.Node(new JsonObject { ["payment"] = pay })!;
            return Update(rec.Dbl("id"), body);
        });

        // send by LINE. body: { ids: [...], kind: 'receipt' | 'reminder' }
        r.Post("/line", async req =>
        {
            var kind = J.ToPlain(J.Get(req.Body, "kind")) is "reminder" ? "reminder" : "receipt";
            var ids = (J.Get(req.Body, "ids") is JsonArray a ? a.Select(J.Number) : []).Where(Js.Truthy).Take(200).ToList();
            var results = new List<Dictionary<string, object?>>();
            foreach (var id in ids)
            {
                var rec = Load(id);
                try
                {
                    if (rec is null) throw new Exception("ไม่พบใบเสร็จ");
                    if (rec.Val("status") is "void") throw new Exception("ใบนี้ถูกยกเลิก");
                    if (kind == "reminder" && J.Truthy((rec.Val("payment") as JsonObject)?["paid"])) throw new Exception("ชำระแล้ว");
                    if (!rec.Truthy("customer_id")) throw new Exception("ใบนี้ไม่ได้ผูกกับลูกค้า");
                    var url = ShareUrl(rec);
                    await line.Push(rec.Long("customer_id"), new JsonArray(ReceiptLine.Message(rec, GetSettings(), kind, url)),
                        new PushMeta("rental", rec.Str("doc_no"), kind, $"{(kind == "reminder" ? "แจ้งค้างชำระ" : "ส่งเอกสาร")} {rec.Str("doc_no")} {rec.Str("total")}", req.Username));
                    if (kind == "reminder") db.Run("UPDATE receipts SET reminded_at = datetime('now', 'localtime'), remind_count = remind_count + 1 WHERE id = ?", Js.Bind(id));
                    else db.Run("UPDATE receipts SET line_sent_at = datetime('now', 'localtime') WHERE id = ?", Js.Bind(id));
                    results.Add(new() { ["id"] = J.Num(id), ["doc_no"] = rec.Val("doc_no"), ["ok"] = true });
                }
                catch (Exception e)
                {
                    var res = new Dictionary<string, object?> { ["id"] = J.Num(id) };
                    if (rec is not null) res["doc_no"] = rec.Val("doc_no"); // undefined -> key left out
                    res["ok"] = false; res["error"] = e.Message;
                    results.Add(res);
                }
            }
            return (object?)new { sent = results.Count(x => (bool)x["ok"]!), failed = results.Count(x => !(bool)x["ok"]!), results };
        });

        r.Get("/", req =>
        {
            var q = req.Query("ids");
            var ids = q.Split(',').Select(s => J.Number(s)).Where(Js.Truthy).ToList();
            if (ids.Count > 0) return (object?)ids.Select(Load).Where(x => x is not null).ToList();
            return db.All("SELECT id, doc_no, year, month, customer_name, issue_date, total, status FROM receipts ORDER BY id DESC LIMIT 500");
        });
        // full receipt + its share link and the customer's LINE link (for the edit page)
        Row Detail(Row x) => x.Clone()
            .With("share_url", x.Truthy("share_token") ? line.PublicUrl($"/m/rental/receipt-print.html?t={x.Str("share_token")}") : null)
            .With("line_link", x.Truthy("customer_id") ? line.LinkOf(x.Long("customer_id")) : null);
        r.Get("/{id}", req => Detail(Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบใบเสร็จ")));
        // create (or keep) the secret share link without sending anything
        r.Post("/{id}/share", req => { var x = Load(req.ParamNum("id")) ?? throw new Exception("ไม่พบใบเสร็จ"); return new { url = ShareUrl(x) }; });
        r.Put("/{id}", req => Detail(Update(req.ParamNum("id"), req.Body)!));
        r.Delete("/{id}", req =>
        {
            var x = Load(req.ParamNum("id"));
            if (x is not null && x.Truthy("vat_mode") && J.Truthy((x.Val("payment") as JsonObject)?["paid"]))
                throw new Exception("ใบกำกับภาษีที่ออกแล้วลบไม่ได้ ให้ใช้ \"ยกเลิกใบนี้\" เพื่อเก็บเลขที่ไว้");
            db.Run("DELETE FROM receipts WHERE id = ?", Js.Bind(req.ParamNum("id")));
            return (object?)null;
        });

        // public: the customer opens the receipt from the LINE link without logging in; the token is the only key
        ctx.PublicRouter.Get("/receipts/{token}", req =>
        {
            var t = req.Param("token");
            var found = TokenRx.IsMatch(t) ? db.Get("SELECT id FROM receipts WHERE share_token = ?", t) : null;
            if (found is null) throw new HttpError(404, "ไม่พบเอกสาร");
            var x = Load(found.Dbl("id"))!;
            var st = GetSettings();
            var pub = new Dictionary<string, object?>();
            foreach (var k in PublicKeys) if (st.ContainsKey(k)) pub[k] = st[k]?.DeepClone(); // undefined keys are left out by JSON
            foreach (var k in new[] { "share_token", "income_row_id", "car_id", "customer_id" }) x.Remove(k);
            req.Http.Response.Headers.CacheControl = "no-store";
            return new { receipt = x, settings = pub };
        });

        customers.RegisterUsage(id => [new CustomerUsage("rental", "ใบเสร็จ",
            db.ScalarLong("SELECT COUNT(*) AS n FROM receipts WHERE customer_id = ?", id))]);
    }
}
