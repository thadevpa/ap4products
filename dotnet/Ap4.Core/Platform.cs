// Selling the system as a subscription. The owner (AP4) sets which modules are sold and at what price, businesses sign
// up at /register.html, the owner approves them, and each one then works in its own TenantHost (own databases).
//   data/platform.db     price settings, businesses, bills
//   data/tenants/<id>/   the data of one business (never deleted by the system)
// Paid by bank transfer: the business uploads the slip, the owner confirms, and the subscription is extended.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Ap4.Core;

public sealed class Platform
{
    internal static readonly string[] Migrations =
    [
        """
        CREATE TABLE settings ([key] NVARCHAR(200) NOT NULL PRIMARY KEY, value NVARCHAR(MAX) NOT NULL);
        CREATE TABLE tenants (
          id BIGINT IDENTITY(1,1) PRIMARY KEY,       -- folder data/tenants/<id>: never reused
          code NVARCHAR(100) COLLATE Latin1_General_100_CI_AS NOT NULL UNIQUE,   -- typed at login, used in public links /t/<code>/
          name NVARCHAR(MAX) NOT NULL,
          contact NVARCHAR(MAX) NOT NULL DEFAULT '',
          phone NVARCHAR(MAX) NOT NULL DEFAULT '',
          email NVARCHAR(MAX) NOT NULL DEFAULT '',
          note NVARCHAR(MAX) NOT NULL DEFAULT '',              -- written by the applicant
          username NVARCHAR(200) NOT NULL,                     -- first admin account
          password_hash NVARCHAR(MAX) NOT NULL DEFAULT '',     -- cleared once the account exists
          status NVARCHAR(20) NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','active','suspended','rejected')),
          reason NVARCHAR(MAX) NOT NULL DEFAULT '',            -- why rejected / suspended
          modules NVARCHAR(MAX) NOT NULL DEFAULT '[]',
          cycle NVARCHAR(20) NOT NULL DEFAULT 'month' CHECK (cycle IN ('month','year')),
          custom_price FLOAT,                          -- special price per month instead of the price list
          req_modules NVARCHAR(MAX) NOT NULL DEFAULT '',       -- change asked for by the business, waiting for the owner
          req_cycle NVARCHAR(20) NOT NULL DEFAULT '',
          paid_until NVARCHAR(MAX) NOT NULL DEFAULT '',        -- last day covered (trial included)
          trial BIGINT NOT NULL DEFAULT 0,           -- 1 until the first bill is paid
          created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120)),
          approved_at NVARCHAR(40) NOT NULL DEFAULT ''
        );
        CREATE TABLE bills (
          id BIGINT IDENTITY(1,1) PRIMARY KEY,
          tenant_id BIGINT NOT NULL REFERENCES tenants(id),
          no NVARCHAR(MAX) NOT NULL DEFAULT '',
          cycle NVARCHAR(20) NOT NULL,
          period_start NVARCHAR(MAX) NOT NULL, period_end NVARCHAR(MAX) NOT NULL,
          lines NVARCHAR(MAX) NOT NULL DEFAULT '[]',
          amount FLOAT NOT NULL, vat FLOAT NOT NULL, total FLOAT NOT NULL,
          status NVARCHAR(20) NOT NULL DEFAULT 'unpaid' CHECK (status IN ('unpaid','review','paid','void')),
          slip VARBINARY(MAX), slip_mime NVARCHAR(MAX) NOT NULL DEFAULT '', slip_at NVARCHAR(40) NOT NULL DEFAULT '',
          refused NVARCHAR(MAX) NOT NULL DEFAULT '',           -- why the last slip was refused
          paid_at NVARCHAR(40) NOT NULL DEFAULT '', confirmed_by NVARCHAR(MAX) NOT NULL DEFAULT '',
          created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
        );
        CREATE INDEX bills_tenant ON bills(tenant_id, status);
        CREATE UNIQUE INDEX bills_open ON bills(tenant_id) WHERE status IN ('unpaid','review');  -- one open bill per business
        """,
    ];
    const string BillCols = "id, tenant_id, no, cycle, period_start, period_end, lines, amount, vat, total, status, CASE WHEN slip IS NULL THEN 0 ELSE 1 END AS has_slip, slip_at, refused, paid_at, confirmed_by, created_at";
    const int MaxPending = 200;

    private readonly Db _db;
    private readonly DbServer _server;
    private readonly string _dataDir;
    private readonly IServiceProvider _services;
    private readonly IReadOnlyList<Type> _moduleTypes;
    private readonly ConcurrentDictionary<long, TenantHost> _hosts = new();
    private readonly object _hostLock = new();
    private readonly ConcurrentDictionary<string, (int count, long until)> _tries = new();
    public TenantHost Owner { get; }

    public Platform(IServiceProvider services, DbServer server, string dataDir, IReadOnlyList<Type> moduleTypes)
    {
        _services = services; _server = server; _dataDir = dataDir; _moduleTypes = moduleTypes;
        _db = server.Open("platform");
        _db.Migrate(Migrations);
        Owner = new TenantHost(services, server, 0, dataDir, moduleTypes, mapExtra: (e, h) => { MapPublic(e); MapOwner(e); });
        Owner.Auth.Account = u => u.Str("role") != "admin" ? null : new
        {
            owner = true,
            todo = _db.ScalarLong("SELECT (SELECT COUNT(*) FROM tenants WHERE status = 'pending' OR req_modules <> '') + (SELECT COUNT(*) FROM bills WHERE status = 'review')"),
        };
        // started now, not at the first visit: modules may have background work (GPS)
        foreach (var t in _db.All("SELECT id FROM tenants WHERE status IN ('active','suspended')"))
            try { Host(t.Long("id")); } catch (Exception e) { Console.Error.WriteLine($"[tenant {t.Long("id")}] {e}"); }
        if (BackgroundJobs.Enabled) _ = Task.Run(BillLoop);
    }

    // ---------- dates (Thailand) ----------
    static DateTime Today => DateTime.UtcNow.AddHours(7).Date;
    static string Iso(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    static DateTime Date(string s) => DateTime.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---------- price settings ----------
    const string Defaults = """
        {"open":false,"trial_days":14,"base_monthly":0,"included_users":0,"user_monthly":0,"month_on":true,"year_on":true,"year_discount":0,
         "vat":"","grace_days":7,"bill_days":7,"modules":{},"bank":"","account_no":"","account_name":"","promptpay":"","contact":""}
        """;
    JsonObject Settings()
    {
        var o = (JsonObject)JsonNode.Parse(Defaults)!;
        foreach (var (k, v) in J.ParseObject(_db.Get("SELECT value FROM settings WHERE [key] = 'sales'")?.Str("value"))) o[k] = v?.DeepClone();
        return o;
    }
    static decimal Dec(JsonNode? n) => (decimal)J.Round2(J.NumOr0(n));
    static int Int(JsonNode? n) => (int)J.NumOr0(n);

    static (bool sell, decimal monthly) ModulePrice(JsonObject s, string id)
    {
        var m = s["modules"]?[id] as JsonObject;
        return (J.Truthy(m?["sell"]), Dec(m?["monthly"]));
    }

    object SaveSettings(JsonObject b)
    {
        var s = Settings();
        double Num(string k, double max, bool whole)
        {
            var n = J.Has(b, k) ? J.NumNoComma(b[k]) : J.NumOr0(s[k]);
            if (!J.IsNum(n) || n < 0 || n > max || (whole && n != Math.Floor(n))) throw new Exception($"ตัวเลขไม่ถูกต้อง: {J.Str(b[k])}");
            return whole ? n : J.Round2(n);
        }
        foreach (var (k, max, whole) in new[] { ("trial_days", 365d, true), ("base_monthly", 1e7, false), ("included_users", 1000, true), ("user_monthly", 1e6, false),
                                                ("year_discount", 100, false), ("grace_days", 90, true), ("bill_days", 60, true) })
            s[k] = Num(k, max, whole);
        foreach (var k in new[] { "open", "month_on", "year_on" }) if (J.Has(b, k)) s[k] = J.Truthy(b[k]);
        foreach (var k in new[] { "bank", "account_no", "account_name", "promptpay", "contact" }) if (J.Has(b, k)) s[k] = Cut(b[k], 200);
        if (J.Has(b, "vat")) s["vat"] = J.Str(b["vat"]) is "incl" or "excl" ? J.Str(b["vat"]) : "";
        if (J.Has(b, "qr"))
        {
            var qr = J.Str(b["qr"]);
            if (qr != "") ReadImage(qr, 1_000_000);
            Put("sales_qr", qr);
        }
        if (b["modules"] is JsonObject mods)
        {
            var o = new JsonObject();
            foreach (var m in Owner.Modules.All)
            {
                var price = J.NumNoComma(mods[m.Id]?["monthly"]);
                if (!J.IsNum(price)) price = 0;
                if (price is < 0 or > 1e7) throw new Exception($"ราคาโมดูล{m.Name}ไม่ถูกต้อง");
                o[m.Id] = new JsonObject { ["sell"] = J.Truthy(mods[m.Id]?["sell"]), ["monthly"] = J.Round2(price) };
            }
            s["modules"] = o;
        }
        if (!J.Truthy(s["month_on"]) && !J.Truthy(s["year_on"])) throw new Exception("เลือกรอบการชำระอย่างน้อย 1 แบบ");
        if (J.Truthy(s["open"]) && !Owner.Modules.All.Any(m => ModulePrice(s, m.Id).sell)) throw new Exception("เลือกโมดูลที่จะขายอย่างน้อย 1 โมดูลก่อนเปิดรับสมัคร");
        Put("sales", s.ToJsonString());
        return s;
    }
    void Put(string key, string value) => _db.PutSetting(key, value);
    string Qr() => _db.Get("SELECT value FROM settings WHERE [key] = 'sales_qr'")?.Str("value") ?? ""; // apart: the price settings are read on every request

    static string Cut(object? v, int max) { var s = J.Trim(v); return s.Length > max ? s[..max] : s; }

    static (byte[] bytes, string mime) ReadImage(string dataUrl, int max)
    {
        var m = Regex.Match(dataUrl, @"^data:image/(?:png|jpeg|webp);base64,([A-Za-z0-9+/=]+)$");
        byte[] b;
        try { b = m.Success ? Convert.FromBase64String(m.Groups[1].Value) : []; } catch { b = []; }
        // the type comes from the content, never from what the browser says
        var mime = b.Length < 13 ? "" : b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg" : b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' ? "image/png"
            : b[0] == 'R' && b[1] == 'I' && b[8] == 'W' && b[9] == 'E' ? "image/webp" : "";
        if (mime == "") throw new Exception("ไฟล์รูปไม่ถูกต้อง (ใช้ JPG, PNG หรือ WebP)");
        if (b.Length > max) throw new Exception($"รูปใหญ่เกินไป (ไม่เกิน {max / 1_000_000} MB)");
        return (b, mime);
    }

    // ---------- price ----------
    public sealed record Line(string label, decimal amount);
    public sealed record Quote(List<Line> lines, decimal amount, decimal vat, decimal total, decimal monthly);

    /// <summary>Price of one period: (base + modules + extra users) x months, less the yearly discount, plus VAT.
    /// A special price replaces the monthly sum.</summary>
    Quote Price(JsonObject s, IReadOnlyCollection<string> modules, string cycle, double? custom, long users)
    {
        var lines = new List<Line>();
        var months = cycle == "year" ? 12 : 1;
        decimal monthly = 0;
        void Add(string label, decimal perMonth) { monthly += perMonth; lines.Add(new(label, perMonth * months)); }
        if (custom is double c) Add("ค่าบริการ (ราคาพิเศษ)", (decimal)J.Round2(c));
        else
        {
            if (Dec(s["base_monthly"]) is > 0 and var b) Add("ค่าบริการพื้นฐาน", b);
            foreach (var m in Owner.Modules.All.Where(m => modules.Contains(m.Id))) Add($"โมดูล{m.Name}", ModulePrice(s, m.Id).monthly);
            var extra = users - Int(s["included_users"]);
            if (extra > 0 && Dec(s["user_monthly"]) is > 0 and var u) Add($"ผู้ใช้เพิ่ม {extra} คน", u * extra);
        }
        if (cycle == "year" && Dec(s["year_discount"]) is > 0 and var d && custom is null)
            lines.Add(new($"ส่วนลดรายปี {d:0.##}%", -Math.Round(monthly * 12 * d / 100, 2, MidpointRounding.AwayFromZero)));
        var sum = lines.Sum(l => l.amount);
        var v = Vat.Split(sum, J.Str(s["vat"]));
        return new(lines, v.Base, v.Vat, v.Total, monthly);
    }

    long Users(long tenantId) => _hosts.TryGetValue(tenantId, out var h) ? h.CoreDb.ScalarLong("SELECT COUNT(*) FROM users WHERE active = 1") : 1;
    static List<string> Mods(string json) => J.ParseArray(json).Select(x => J.Str(x)).ToList();
    Quote PriceOf(Row t, JsonObject s) => Price(s, Mods(t.Str("modules")), t.Str("cycle"), t.DblN("custom_price"), Users(t.Long("id")));

    // ---------- businesses ----------
    Row Tenant(long id) => _db.Get("SELECT * FROM tenants WHERE id = ?", id) ?? throw new HttpError(404, "ไม่พบกิจการ");
    Row? ByCode(string code) => _db.Get("SELECT * FROM tenants WHERE code = ?", code);

    /// <summary>Why the business cannot work right now: "" = it can.</summary>
    string Locked(Row t, JsonObject s) => t.Str("status") != "active" ? "suspended"
        : Date(t.Str("paid_until")).AddDays(Int(s["grace_days"])) < Today ? "expired" : "";

    bool Allowed(long id, string module)
    {
        var t = Tenant(id);
        return Locked(t, Settings()) == "" && Mods(t.Str("modules")).Contains(module);
    }

    TenantHost Host(long id)
    {
        if (_hosts.TryGetValue(id, out var h)) return h;
        lock (_hostLock)
        {
            if (_hosts.TryGetValue(id, out h)) return h;
            var t = Tenant(id);
            h = new TenantHost(_services, _server, id, Path.Combine(_dataDir, "tenants", id.ToString(CultureInfo.InvariantCulture)), _moduleTypes,
                m => Allowed(id, m), $"/t/{t.Str("code")}", () => Owner.PublicUrl(), (e, host) => MapSubscriber(e, id));
            h.Auth.Account = u => Account(id, u);
            return _hosts[id] = h;
        }
    }

    object Account(long id, Row user)
    {
        var t = Tenant(id); var s = Settings();
        var open = _db.Get("SELECT status, total FROM bills WHERE tenant_id = ? AND status IN ('unpaid','review')", id);
        return new
        {
            owner = false, code = t.Str("code"), name = t.Str("name"), locked = Locked(t, s), trial = t.Truthy("trial"), paid_until = t.Str("paid_until"),
            days_left = (Date(t.Str("paid_until")) - Today).Days, grace_days = Int(s["grace_days"]), bill = open?.Str("status") ?? "",
        };
    }

    List<string> CheckModules(JsonNode? n, JsonObject s, IEnumerable<string>? alsoOk = null)
    {
        var want = (n as JsonArray ?? []).Select(x => J.Str(x)).Distinct().ToList();
        var ok = Owner.Modules.All.Select(m => m.Id).Where(id => ModulePrice(s, id).sell || (alsoOk?.Contains(id) ?? false)).ToHashSet();
        if (want.Count == 0) throw new Exception("เลือกโมดูลอย่างน้อย 1 โมดูล");
        if (want.Any(m => !ok.Contains(m))) throw new Exception("มีโมดูลที่ไม่ได้เปิดขาย");
        return want;
    }
    static string CheckCycle(JsonNode? n, JsonObject s)
    {
        var c = J.Str(n) == "year" ? "year" : "month";
        return J.Truthy(s[c + "_on"]) ? c : throw new Exception("รอบการชำระนี้ไม่ได้เปิดให้เลือก");
    }
    static string Arr(IEnumerable<string> l) => new JsonArray([.. l.Select(x => (JsonNode)x)]).ToJsonString();

    // ---------- bills ----------
    static DateTime PeriodEnd(DateTime start, string cycle) => (cycle == "year" ? start.AddYears(1) : start.AddMonths(1)).AddDays(-1);

    /// <summary>First day of the next period: the day after the covered time, or today when the business was locked out meanwhile.</summary>
    static DateTime NextStart(Row t, JsonObject s)
    {
        var until = Date(t.Str("paid_until"));
        return until.AddDays(Int(s["grace_days"])) < Today ? Today : until.AddDays(1);
    }

    /// <summary>Create the next bill when it is time. Free of charge (total 0): just extend.</summary>
    void EnsureBill(long id)
    {
        var users = Users(id); // reads another database: before the transaction
        _db.Tx(() =>
        {
            var t = Tenant(id); var s = Settings();
            if (t.Str("status") != "active" || (Date(t.Str("paid_until")) - Today).Days > Int(s["bill_days"])) return;
            if (_db.Get("SELECT id FROM bills WHERE tenant_id = ? AND status IN ('unpaid','review')", id) is not null) return;
            var cycle = t.Str("cycle");
            var q = Price(s, Mods(t.Str("modules")), cycle, t.DblN("custom_price"), users);
            var start = NextStart(t, s); var end = PeriodEnd(start, cycle);
            if (q.total <= 0)
            {
                if (Date(t.Str("paid_until")) < Today) _db.Run("UPDATE tenants SET paid_until = ?, trial = 0 WHERE id = ?", Iso(end), id);
                return;
            }
            var r = _db.Run("INSERT INTO bills (tenant_id, cycle, period_start, period_end, lines, amount, vat, total) VALUES (?, ?, ?, ?, ?, ?, ?, ?)",
                id, cycle, Iso(start), Iso(end), J.Serialize(q.lines), q.amount, q.vat, q.total);
            _db.Run("UPDATE bills SET no = ? WHERE id = ?", $"SUB{Today:yyMM}-{r.LastInsertRowid:0000}", r.LastInsertRowid);
        });
    }

    /// <summary>Modules, cycle or price changed: replace a bill that nobody has paid yet.</summary>
    void Rebill(long id)
    {
        _db.Run("UPDATE bills SET status = 'void' WHERE tenant_id = ? AND status = 'unpaid'", id);
        EnsureBill(id);
    }

    void EnsureAll()
    {
        foreach (var t in _db.All("SELECT id FROM tenants WHERE status = 'active'"))
            try { EnsureBill(t.Long("id")); } catch (Exception e) { Console.Error.WriteLine($"[bill {t.Long("id")}] {e.Message}"); }
    }
    async Task BillLoop() { while (true) { EnsureAll(); await Task.Delay(TimeSpan.FromHours(1)); } }

    static Row BillOut(Row b) => b.With("lines", J.ParseArray(b.Str("lines")));
    IResult Slip(long billId, long? tenantId)
    {
        var b = _db.Get("SELECT tenant_id, slip, slip_mime FROM bills WHERE id = ?", billId);
        if (b?.Val("slip") is not byte[] bytes || (tenantId is long t && b.Long("tenant_id") != t)) throw new HttpError(404, "ไม่พบสลิป");
        return Results.Bytes(bytes, b.Str("slip_mime"));
    }

    // ---------- sign up (no login) ----------
    /// <summary>At most max calls per hour from one address.</summary>
    bool TooMany(string what, HttpContext http, int max)
    {
        var now = J.NowMs();
        if (_tries.Count > 5000) foreach (var (k, v) in _tries) if (v.until < now) _tries.TryRemove(k, out _);
        return _tries.AddOrUpdate($"{what} {http.Connection.RemoteIpAddress}", _ => (1, now + 3_600_000), (_, o) => o.until < now ? (1, now + 3_600_000) : (o.count + 1, o.until)).count > max;
    }

    void MapPublic(IEndpointRouteBuilder app)
    {
        var r = new ApiRouter(app, "/api/public");
        r.Get("/plans", _ =>
        {
            var s = Settings();
            if (!J.Truthy(s["open"])) return new { open = false, contact = J.Str(s["contact"]) };
            return new
            {
                open = true, contact = J.Str(s["contact"]), trial_days = Int(s["trial_days"]), base_monthly = Dec(s["base_monthly"]), included_users = Int(s["included_users"]),
                user_monthly = Dec(s["user_monthly"]), month_on = J.Truthy(s["month_on"]), year_on = J.Truthy(s["year_on"]), year_discount = Dec(s["year_discount"]), vat = J.Str(s["vat"]),
                modules = Owner.Modules.All.Where(m => ModulePrice(s, m.Id).sell).Select(m => new { id = m.Id, name = m.Name, icon = m.Icon, description = m.Description, monthly = ModulePrice(s, m.Id).monthly }).ToList(),
            };
        });
        r.Get("/quote", req =>
        {
            var s = Settings();
            if (!J.Truthy(s["open"])) throw new Exception("ยังไม่เปิดรับสมัคร");
            var mods = req.Query("modules").Split(',').Where(m => ModulePrice(s, m).sell).ToList();
            return Price(s, mods, req.Query("cycle") == "year" ? "year" : "month", null, 1);
        });
        r.Post("/register", req =>
        {
            if (TooMany("register", req.Http, 10)) throw new HttpError(429, "ส่งใบสมัครหลายครั้งเกินไป กรุณาลองใหม่ในอีก 1 ชั่วโมง");
            var b = req.Body; var s = Settings();
            if (!J.Truthy(s["open"])) throw new Exception("ขณะนี้ยังไม่เปิดรับสมัคร");
            string name = Cut(b["name"], 120), contact = Cut(b["contact"], 120), phone = Cut(b["phone"], 40), code = J.Trim(b["code"]).ToLowerInvariant(), user = J.Trim(b["username"]), pw = J.Str(b["password"]);
            if (name == "" || contact == "" || phone == "") throw new Exception("กรอกชื่อกิจการ ชื่อผู้ติดต่อ และเบอร์โทร");
            if (!Regex.IsMatch(code, "^[a-z0-9][a-z0-9-]{2,29}$")) throw new Exception("รหัสกิจการใช้ a-z, 0-9 และ - ความยาว 3–30 ตัว");
            if (user == "" || user.Length > 50) throw new Exception("กรอกชื่อผู้ใช้ (ไม่เกิน 50 ตัว)");
            if (pw.Length < 8 || pw.Length > 200) throw new Exception("รหัสผ่านอย่างน้อย 8 ตัว");
            var mods = CheckModules(b["modules"], s); var cycle = CheckCycle(b["cycle"], s);
            var hash = Scrypt.HashPassword(pw);
            _db.Tx(() =>
            {
                if (_db.ScalarLong("SELECT COUNT(*) FROM tenants WHERE status = 'pending'") >= MaxPending) throw new Exception("มีผู้สมัครรออนุมัติจำนวนมาก กรุณาลองใหม่ภายหลัง");
                if (ByCode(code) is { } old)
                {
                    if (old.Str("status") != "rejected") throw new Exception("รหัสกิจการนี้มีผู้ใช้แล้ว กรุณาเลือกรหัสอื่น");
                    _db.Run("UPDATE tenants SET code = ? WHERE id = ?", $"{code}~{old.Long("id")}", old.Long("id"));
                }
                _db.Run("INSERT INTO tenants (code, name, contact, phone, email, note, username, password_hash, modules, cycle) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                    code, name, contact, phone, Cut(b["email"], 120), Cut(b["note"], 1000), user, hash, Arr(mods), cycle);
            });
            return new { code };
        });
    }

    // ---------- the owner's pages (admin of the owner's business) ----------
    void MapOwner(IEndpointRouteBuilder app)
    {
        var r = new ApiRouter(app, "/api/platform", Guards.Auth, Guards.Admin);
        r.Get("/settings", _ => new { settings = Settings(), qr = Qr(), modules = Owner.Modules.All.Select(m => new { id = m.Id, name = m.Name, icon = m.Icon, description = m.Description }).ToList() });
        r.Put("/settings", req => SaveSettings(req.Body));
        r.Get("/quote", req => Price(Settings(), req.Query("modules").Split(','), req.Query("cycle"), J.MoneyOrNull(req.Query("custom")),
            req.Query("tenant") is { Length: > 0 } id ? Users((long)J.NumOr0(id)) : 1));

        r.Get("/tenants", _ =>
        {
            EnsureAll();
            var s = Settings();
            return _db.All("SELECT * FROM tenants ORDER BY id DESC").Select(t =>
            {
                var id = t.Long("id");
                t.Remove("password_hash");
                if (t.Str("status") is "active" or "suspended") t.With("locked", Locked(t, s)).With("users", Users(id));
                t.With("price", PriceOf(t, s)).With("modules", J.ParseArray(t.Str("modules")));
                return t.With("req_modules", t.Str("req_modules") == "" ? null : J.ParseArray(t.Str("req_modules")));
            }).ToList();
        });

        // approve: create the databases and the first admin, then switch on
        r.Post("/tenants/{id}/approve", req =>
        {
            var id = req.ParamLong("id"); var t = Tenant(id); var b = req.Body; var s = Settings();
            if (t.Str("status") != "pending") throw new Exception("ใบสมัครนี้ดำเนินการไปแล้ว");
            var mods = CheckModules(b["modules"], s, Mods(t.Str("modules"))); var cycle = J.Str(b["cycle"]) == "year" ? "year" : "month";
            var trial = J.Has(b, "trial_days") ? J.NumNoComma(b["trial_days"]) : Int(s["trial_days"]);
            if (!J.IsNum(trial) || trial < 0 || trial > 3650 || trial != Math.Floor(trial)) throw new Exception("จำนวนวันทดลองใช้ไม่ถูกต้อง");
            var custom = Custom(b);
            var host = Host(id);
            host.CoreDb.InsertIgnore("users", ("username", t.Str("username")), ("password_hash", t.Str("password_hash")), ("display_name", t.Str("contact")), ("role", "admin"));
            var n = _db.Run(@"UPDATE tenants SET status = 'active', reason = '', modules = ?, cycle = ?, custom_price = ?, trial = ?, paid_until = ?, password_hash = '', approved_at = @utcnow
                      WHERE id = ? AND status = 'pending'", Arr(mods), cycle, custom, trial > 0, Iso(Today.AddDays(trial - 1)), id);
            if (n.Changes == 0) throw new Exception("ใบสมัครนี้ดำเนินการไปแล้ว");
            EnsureBill(id);
            return null;
        });
        r.Post("/tenants/{id}/reject", req =>
        {
            var n = _db.Run("UPDATE tenants SET status = 'rejected', reason = ?, password_hash = '' WHERE id = ? AND status = 'pending'", Cut(req.Body["reason"], 500), req.ParamLong("id"));
            if (n.Changes == 0) throw new Exception("ใบสมัครนี้ดำเนินการไปแล้ว");
            return null;
        });
        r.Post("/tenants/{id}/suspend", req => { Switch(req.ParamLong("id"), "active", "suspended", Cut(req.Body["reason"], 500)); return null; });
        r.Post("/tenants/{id}/resume", req => { Switch(req.ParamLong("id"), "suspended", "active", ""); EnsureBill(req.ParamLong("id")); return null; });

        // modules, cycle, special price, last covered day; also settles a change the business asked for
        r.Put("/tenants/{id}", req =>
        {
            var id = req.ParamLong("id"); var t = Tenant(id); var b = req.Body;
            if (t.Str("status") is not ("active" or "suspended")) throw new Exception("กิจการนี้ยังไม่ได้อนุมัติ");
            var mods = CheckModules(b["modules"], Settings(), Mods(t.Str("modules")).Concat(Mods(t.Str("req_modules"))));
            var until = J.Str(b["paid_until"]);
            if (!DateTime.TryParseExact(until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw new Exception("วันที่ใช้ได้ถึงไม่ถูกต้อง");
            _db.Run("UPDATE tenants SET modules = ?, cycle = ?, custom_price = ?, paid_until = ?, req_modules = '', req_cycle = '' WHERE id = ?",
                Arr(mods), J.Str(b["cycle"]) == "year" ? "year" : "month", Custom(b), until, id);
            Rebill(id);
            return null;
        });
        r.Delete("/tenants/{id}/request", req => { _db.Run("UPDATE tenants SET req_modules = '', req_cycle = '' WHERE id = ?", req.ParamLong("id")); return null; });
        r.Post("/tenants/{id}/password", req =>
        {
            var t = Tenant(req.ParamLong("id")); var pw = J.Str(req.Body["password"]);
            if (t.Str("status") is not ("active" or "suspended")) throw new Exception("กิจการนี้ยังไม่ได้อนุมัติ");
            if (pw.Length < 8) throw new Exception("รหัสผ่านอย่างน้อย 8 ตัว");
            var core = Host(t.Long("id")).CoreDb;
            var u = core.Get("SELECT id FROM users WHERE username = ?", t.Str("username")) ?? throw new Exception("ไม่พบบัญชีผู้ดูแลคนแรกของกิจการนี้");
            core.Run("UPDATE users SET password_hash = ?, active = 1, role = 'admin' WHERE id = ?", Scrypt.HashPassword(pw), u.Long("id"));
            core.Run("DELETE FROM sessions WHERE user_id = ?", u.Long("id"));
            return null;
        });

        r.Get("/bills", _ => _db.All($"SELECT TOP 1000 {BillCols}, (SELECT name FROM tenants t WHERE t.id = tenant_id) AS tenant FROM bills WHERE status <> 'void' ORDER BY id DESC").Select(BillOut).ToList());
        r.Get("/bills/{id}/slip", req => Slip(req.ParamLong("id"), null));
        r.Post("/bills/{id}/confirm", req =>
        {
            _db.Tx(() =>
            {
                var b = _db.Get("SELECT * FROM bills WHERE id = ? AND status IN ('unpaid','review')", req.ParamLong("id")) ?? throw new Exception("บิลนี้ชำระหรือยกเลิกไปแล้ว");
                var t = Tenant(b.Long("tenant_id"));
                var start = NextStart(t, Settings()); var end = PeriodEnd(start, b.Str("cycle"));
                _db.Run("UPDATE bills SET status = 'paid', refused = '', period_start = ?, period_end = ?, paid_at = @utcnow, confirmed_by = ? WHERE id = ?", Iso(start), Iso(end), req.Username, b.Long("id"));
                _db.Run("UPDATE tenants SET paid_until = ?, trial = 0 WHERE id = ?", Iso(end), t.Long("id"));
            });
            return null;
        });
        r.Post("/bills/{id}/refuse", req =>
        {
            var why = Cut(req.Body["reason"], 300);
            var n = _db.Run("UPDATE bills SET status = 'unpaid', refused = ? WHERE id = ? AND status = 'review'", why == "" ? "หลักฐานการโอนไม่ถูกต้อง" : why, req.ParamLong("id"));
            if (n.Changes == 0) throw new Exception("บิลนี้ไม่ได้รอตรวจ");
            return null;
        });
        r.Post("/bills/{id}/reissue", req =>
        {
            var b = _db.Get("SELECT tenant_id FROM bills WHERE id = ? AND status = 'unpaid'", req.ParamLong("id")) ?? throw new Exception("ออกใหม่ได้เฉพาะบิลที่ยังไม่ชำระ");
            Rebill(b.Long("tenant_id"));
            return null;
        });
    }
    static double? Custom(JsonObject b)
    {
        var s = J.Trim(b["custom_price"]);
        if (s == "") return null;
        var n = J.NumNoComma(s);
        return J.IsNum(n) && n is >= 0 and <= 1e7 ? J.Round2(n) : throw new Exception("ราคาพิเศษไม่ถูกต้อง");
    }
    void Switch(long id, string from, string to, string reason)
    {
        if (_db.Run("UPDATE tenants SET status = ?, reason = ? WHERE id = ? AND status = ?", to, reason, id, from).Changes == 0) throw new Exception("สถานะเปลี่ยนไปแล้ว รีเฟรชหน้านี้");
    }

    // ---------- the subscriber's own page ----------
    void MapSubscriber(IEndpointRouteBuilder app, long id)
    {
        var r = new ApiRouter(app, "/api/subscription", Guards.Auth, Guards.Admin);
        r.Get("/", _ =>
        {
            EnsureBill(id);
            var t = Tenant(id); var s = Settings();
            var mine = Mods(t.Str("modules"));
            return new
            {
                code = t.Str("code"), name = t.Str("name"), status = t.Str("status"), reason = t.Str("reason"), locked = Locked(t, s), trial = t.Truthy("trial"), paid_until = t.Str("paid_until"),
                grace_days = Int(s["grace_days"]), cycle = t.Str("cycle"), modules = mine, req_modules = t.Str("req_modules") == "" ? null : Mods(t.Str("req_modules")), req_cycle = t.Str("req_cycle"),
                users = Users(id), included_users = Int(s["included_users"]), user_monthly = Dec(s["user_monthly"]), special = t.Val("custom_price") is not null, price = PriceOf(t, s),
                month_on = J.Truthy(s["month_on"]), year_on = J.Truthy(s["year_on"]),
                all = Owner.Modules.All.Where(m => ModulePrice(s, m.Id).sell || mine.Contains(m.Id)).Select(m => new { id = m.Id, name = m.Name, icon = m.Icon, monthly = ModulePrice(s, m.Id).monthly }).ToList(),
                pay = new { bank = J.Str(s["bank"]), account_no = J.Str(s["account_no"]), account_name = J.Str(s["account_name"]), promptpay = J.Str(s["promptpay"]), qr = Qr(), contact = J.Str(s["contact"]) },
                bills = _db.All($"SELECT {BillCols} FROM bills WHERE tenant_id = ? AND status <> 'void' ORDER BY id DESC", id).Select(BillOut).ToList(),
            };
        });
        r.Post("/request", req =>
        {
            var t = Tenant(id); var s = Settings();
            var mods = CheckModules(req.Body["modules"], s, Mods(t.Str("modules")));
            var cycle = J.Str(req.Body["cycle"]) == t.Str("cycle") ? t.Str("cycle") : CheckCycle(req.Body["cycle"], s);
            if (cycle == t.Str("cycle") && mods.ToHashSet().SetEquals(Mods(t.Str("modules")))) throw new Exception("ยังไม่ได้เปลี่ยนอะไร");
            _db.Run("UPDATE tenants SET req_modules = ?, req_cycle = ? WHERE id = ?", Arr(mods), cycle, id);
            return null;
        });
        r.Post("/bills/{id}/slip", req =>
        {
            var (bytes, mime) = ReadImage(J.Str(req.Body["image"]), 5_000_000);
            var n = _db.Run("UPDATE bills SET slip = ?, slip_mime = ?, slip_at = @utcnow, status = 'review', refused = '' WHERE id = ? AND tenant_id = ? AND status IN ('unpaid','review')",
                bytes, mime, req.ParamLong("id"), id);
            if (n.Changes == 0) throw new Exception("บิลนี้ชำระหรือยกเลิกไปแล้ว");
            return null;
        });
        r.Get("/bills/{id}/slip", req => Slip(req.ParamLong("id"), id));
    }

    // ---------- which business serves a request ----------
    const string HostKey = "ap4.host";
    static readonly byte[] NoLogo = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

    TenantHost? ActiveHost(Row? t) => t is not null && t.Str("status") is "active" or "suspended" ? Host(t.Long("id")) : null;

    /// <summary>Runs before the static pages: picks the business from the /t/code prefix, the login form or the session cookie.</summary>
    public async Task Resolve(HttpContext http, Func<Task> next)
    {
        var path = http.Request.Path.Value ?? "";
        var host = Owner;
        if (Regex.Match(path, "^/t/([^/]+)(/.*)$") is { Success: true } m)
        {
            // links sent to the customers of a subscriber; the API itself is never reachable this way (it would skip the CSRF check)
            var rest = m.Groups[2].Value;
            var h = Regex.IsMatch(rest, "^/(p|m)/|^/line/webhook$") ? ActiveHost(ByCode(m.Groups[1].Value)) : null;
            if (h is null) { await ApiRouter.Json(new { error = "ไม่พบหน้านี้" }, 404).ExecuteAsync(http); return; }
            host = h;
            http.Request.PathBase = http.Request.PathBase.Add($"/t/{m.Groups[1].Value}");
            http.Request.Path = path = rest;
        }
        else if (path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase) && http.Request.Query["shop"].ToString().Trim() is { Length: > 0 } shop)
        {
            var t = ByCode(shop);
            if (ActiveHost(t) is { } h) host = h;
            else { await NotReady(http, t); return; }
        }
        else if (!path.StartsWith("/api/public/", StringComparison.OrdinalIgnoreCase) && !path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith("/p/", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("/line/", StringComparison.OrdinalIgnoreCase) // no prefix = the owner's links
            && Regex.Match(http.Request.Cookies["sid"] ?? "", @"^t(\d{1,15})\.") is { Success: true } c
            && ActiveHost(_db.Get("SELECT * FROM tenants WHERE id = ?", long.Parse(c.Groups[1].Value))) is { } own) host = own;

        http.Items[HostKey] = host;
        // the default logo on documents is AP4's: a subscriber without a logo of its own gets an empty picture
        if (host != Owner && Regex.IsMatch(path, "^/m/[^/]+/logo\\.jpg$", RegexOptions.IgnoreCase))
        {
            http.Response.Headers.CacheControl = "no-store";
            await Results.Bytes(NoLogo, "image/gif").ExecuteAsync(http);
            return;
        }
        await next();
    }

    /// <summary>Everything that is not a static page.</summary>
    public async Task Serve(HttpContext http)
    {
        var host = (TenantHost)http.Items[HostKey]!;
        var path = http.Request.Path;
        if (host != Owner && path.StartsWithSegments("/api") && !path.StartsWithSegments("/api/auth") && !path.StartsWithSegments("/api/modules") && !path.StartsWithSegments("/api/subscription")
            && Locked(Tenant(host.Id), Settings()) is { Length: > 0 } why)
        {
            await ApiRouter.Json(new { error = why == "expired" ? "แพ็กเกจหมดอายุ กรุณาชำระค่าบริการ" : "บัญชีถูกระงับ กรุณาติดต่อผู้ให้บริการ" }, 402).ExecuteAsync(http);
            return;
        }
        await host.Handle(http);
    }

    /// <summary>Login to a business that is not approved (yet). The state is told only with the right password.</summary>
    async Task NotReady(HttpContext http, Row? t)
    {
        const string wrong = "รหัสกิจการ ชื่อผู้ใช้ หรือรหัสผ่านไม่ถูกต้อง";
        IResult r;
        if (TooMany("login", http, 30)) r = ApiRouter.Json(new { error = "ลองผิดหลายครั้ง กรุณารอสักครู่" }, 429);
        else
        {
            Req req;
            try { req = await Req.Create(http); } catch (HttpError e) { await ApiRouter.Json(new { error = e.Message }, e.Status).ExecuteAsync(http); return; }
            var ok = t is not null && t.Str("password_hash") != "" && string.Equals(J.Trim(req.Body["username"]), t.Str("username"), StringComparison.OrdinalIgnoreCase)
                && Scrypt.VerifyPassword(J.Str(req.Body["password"]), t.Str("password_hash"));
            r = ok ? ApiRouter.Json(new { error = "ใบสมัครกำลังรอผู้ดูแลอนุมัติ" }, 403) : ApiRouter.Json(new { error = wrong }, 401);
        }
        await r.ExecuteAsync(http);
    }
}
