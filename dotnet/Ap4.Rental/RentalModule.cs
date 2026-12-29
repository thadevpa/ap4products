// Rental-car income/expense module. Own database: data/modules/rental.db
// Customers live in the core DB; this module only stores customer_id and asks core for names.
using System.Text.Json.Nodes;
using Ap4.Core;

namespace Ap4.Rental;

public sealed class RentalModule : IAppModule
{
    public static readonly string[] MigrationList =
    [
        """
        CREATE TABLE cars (
             id INTEGER PRIMARY KEY,
             code TEXT NOT NULL DEFAULT '',          -- e.g. ตั๊ก#1
             name TEXT NOT NULL,                     -- e.g. yaris จร6549 ขาว
             plate TEXT NOT NULL DEFAULT '',
             partner TEXT NOT NULL DEFAULT '',       -- หุ้นส่วน/เจ้าของ เช่น ตั๊ก ต๋อง เปิ้ล
             cost_type TEXT NOT NULL DEFAULT 'ค่างวด', -- ค่างวด | ค่าเช่าช่วง
             default_rate REAL,
             sort INTEGER NOT NULL DEFAULT 0,
             active INTEGER NOT NULL DEFAULT 1,
             note TEXT NOT NULL DEFAULT ''
           );
           CREATE TABLE income_rows (
             id INTEGER PRIMARY KEY,
             year INTEGER NOT NULL, month INTEGER NOT NULL,
             car_id INTEGER REFERENCES cars(id),
             customer_id INTEGER,                    -- core.customers.id (other DB, no FK)
             renter_name TEXT NOT NULL DEFAULT '',   -- name as typed/snapshot
             rate REAL,
             deposit TEXT NOT NULL DEFAULT '',       -- ประกัน/ดาวน์
             note TEXT NOT NULL DEFAULT '',
             sort INTEGER NOT NULL DEFAULT 0
           );
           CREATE INDEX income_rows_ym ON income_rows(year, month);
           CREATE TABLE income_cells (
             row_id INTEGER NOT NULL REFERENCES income_rows(id) ON DELETE CASCADE,
             day INTEGER NOT NULL CHECK (day BETWEEN 1 AND 31),
             amount REAL,                             -- numeric value
             mark TEXT,                               -- non-numeric text like '-', 'ศ', 'ฟ'
             PRIMARY KEY (row_id, day)
           );
           CREATE TABLE expense_rows (
             id INTEGER PRIMARY KEY,
             year INTEGER NOT NULL, month INTEGER NOT NULL,
             car_id INTEGER REFERENCES cars(id),      -- NULL = ทั่วไป/อื่นๆ
             description TEXT NOT NULL DEFAULT '',
             recurring INTEGER NOT NULL DEFAULT 0,    -- copied to next month
             note TEXT NOT NULL DEFAULT '',
             sort INTEGER NOT NULL DEFAULT 0
           );
           CREATE INDEX expense_rows_ym ON expense_rows(year, month);
           CREATE TABLE expense_cells (
             row_id INTEGER NOT NULL REFERENCES expense_rows(id) ON DELETE CASCADE,
             day INTEGER NOT NULL CHECK (day BETWEEN 1 AND 31),
             amount REAL,
             mark TEXT,
             PRIMARY KEY (row_id, day)
           );
        """,
        // 2: long-term rental contracts (form fields kept as JSON) + module settings (e.g. lessor defaults)
        """
        CREATE TABLE contracts (
             id INTEGER PRIMARY KEY,
             contract_no TEXT NOT NULL DEFAULT '',
             car_id INTEGER REFERENCES cars(id),
             customer_id INTEGER,                    -- core.customers.id of the tenant
             guarantor_id INTEGER,                   -- core.customers.id of the guarantor
             start_date TEXT, end_date TEXT,
             rate REAL,
             status TEXT NOT NULL DEFAULT 'draft',   -- draft | active | closed
             data TEXT NOT NULL DEFAULT '{}',
             created_at TEXT NOT NULL DEFAULT (datetime('now')),
             updated_at TEXT NOT NULL DEFAULT (datetime('now'))
           );
           CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """,
        // 3: monthly invoices/receipts (ใบแจ้งหนี้/ใบเสร็จรับเงิน), one per income row
        """
        CREATE TABLE receipts (
             id INTEGER PRIMARY KEY,
             doc_no TEXT NOT NULL UNIQUE,
             year INTEGER NOT NULL, month INTEGER NOT NULL,
             income_row_id INTEGER,                  -- source row (no FK: receipt outlives the row)
             car_id INTEGER,
             customer_id INTEGER,                    -- core.customers.id
             customer_name TEXT NOT NULL DEFAULT '', customer_address TEXT NOT NULL DEFAULT '',
             customer_tax_id TEXT NOT NULL DEFAULT '', customer_phone TEXT NOT NULL DEFAULT '', customer_branch TEXT NOT NULL DEFAULT '',
             issue_date TEXT, due_date TEXT,
             items TEXT NOT NULL DEFAULT '[]',       -- [{description, qty, unit_price}]
             total REAL NOT NULL DEFAULT 0,
             note TEXT NOT NULL DEFAULT '',
             payment TEXT NOT NULL DEFAULT '{}',     -- {paid, method, bank, ref, date, amount}
             status TEXT NOT NULL DEFAULT 'issued',  -- issued | void
             created_at TEXT NOT NULL DEFAULT (datetime('now')),
             updated_at TEXT NOT NULL DEFAULT (datetime('now'))
           );
           CREATE INDEX receipts_ym ON receipts(year, month);
           CREATE INDEX receipts_row ON receipts(income_row_id);
        """,
        // 4: car registration details + tax and insurance history
        """
        ALTER TABLE cars ADD COLUMN brand TEXT NOT NULL DEFAULT '';
           ALTER TABLE cars ADD COLUMN model TEXT NOT NULL DEFAULT '';
           ALTER TABLE cars ADD COLUMN color TEXT NOT NULL DEFAULT '';
           ALTER TABLE cars ADD COLUMN reg_year TEXT NOT NULL DEFAULT '';      -- ปีที่จดทะเบียน (พ.ศ. หรือ ค.ศ. ตามที่กรอก)
           ALTER TABLE cars ADD COLUMN reg_date TEXT NOT NULL DEFAULT '';      -- วันที่จดทะเบียน (YYYY-MM-DD)
           ALTER TABLE cars ADD COLUMN plate_province TEXT NOT NULL DEFAULT '';
           ALTER TABLE cars ADD COLUMN vin TEXT NOT NULL DEFAULT '';           -- เลขตัวถัง
           ALTER TABLE cars ADD COLUMN engine_no TEXT NOT NULL DEFAULT '';     -- เลขเครื่องยนต์/มอเตอร์
           CREATE TABLE car_taxes (
             id INTEGER PRIMARY KEY,
             car_id INTEGER NOT NULL REFERENCES cars(id) ON DELETE CASCADE,
             paid_date TEXT NOT NULL DEFAULT '',     -- วันที่ต่อภาษี
             expiry_date TEXT NOT NULL DEFAULT '',   -- วันสิ้นอายุภาษี
             amount REAL,
             note TEXT NOT NULL DEFAULT ''
           );
           CREATE INDEX car_taxes_car ON car_taxes(car_id);
           CREATE TABLE car_insurances (
             id INTEGER PRIMARY KEY,
             car_id INTEGER NOT NULL REFERENCES cars(id) ON DELETE CASCADE,
             kind TEXT NOT NULL DEFAULT 'ประกันภัย', -- ประกันภัย | พ.ร.บ.
             company TEXT NOT NULL DEFAULT '',
             policy_no TEXT NOT NULL DEFAULT '',
             coverage TEXT NOT NULL DEFAULT '',      -- ชั้น 1 / 2+ / 3+ / 3
             start_date TEXT NOT NULL DEFAULT '',
             end_date TEXT NOT NULL DEFAULT '',
             premium REAL,
             sum_insured REAL,
             note TEXT NOT NULL DEFAULT ''
           );
           CREATE INDEX car_insurances_car ON car_insurances(car_id);
        """,
        // 5: LINE — secret share link per receipt + when it was sent / reminded
        """
        ALTER TABLE receipts ADD COLUMN share_token TEXT;
           ALTER TABLE receipts ADD COLUMN line_sent_at TEXT;
           ALTER TABLE receipts ADD COLUMN reminded_at TEXT;
           ALTER TABLE receipts ADD COLUMN remind_count INTEGER NOT NULL DEFAULT 0;
           CREATE UNIQUE INDEX receipts_share ON receipts(share_token);
        """,
        // 6: maintenance history + link from car history records to the expense sheet
        """
        CREATE TABLE car_maintenance (
             id INTEGER PRIMARY KEY,
             car_id INTEGER NOT NULL REFERENCES cars(id) ON DELETE CASCADE,
             service_date TEXT NOT NULL DEFAULT '',
             kind TEXT NOT NULL DEFAULT 'เช็คระยะ',   -- เช็คระยะ | ยาง | ซ่อม | ...
             mileage INTEGER,                         -- เลขไมล์ตอนเข้ารับบริการ
             garage TEXT NOT NULL DEFAULT '',         -- อู่/ศูนย์บริการ
             description TEXT NOT NULL DEFAULT '',    -- รายการที่ทำ
             amount REAL,
             next_date TEXT NOT NULL DEFAULT '',      -- นัดครั้งถัดไป
             next_mileage INTEGER,
             note TEXT NOT NULL DEFAULT ''
           );
           CREATE INDEX car_maintenance_car ON car_maintenance(car_id);
           -- 'taxes:12' | 'insurances:3' | 'maintenance:5' when the row was made from a car history record
           ALTER TABLE expense_rows ADD COLUMN source TEXT;
           CREATE UNIQUE INDEX expense_rows_source ON expense_rows(source);
        """,
        // 7: background colours of cells in the month sheet, per row: JSON {"d5":"#ff0000","car_id":"#00ff00"}
        """
           ALTER TABLE income_rows ADD COLUMN colors TEXT;
           ALTER TABLE expense_rows ADD COLUMN colors TEXT;
        """,
        // 8: transfer slips received by the LINE bot (or uploaded), read by AI and recorded in the month sheet
        """
           CREATE TABLE slips (
             id INTEGER PRIMARY KEY,
             message_id TEXT UNIQUE,                  -- LINE message id; NULL = uploaded by staff
             line_user_id TEXT NOT NULL DEFAULT '', line_name TEXT NOT NULL DEFAULT '', in_group INTEGER NOT NULL DEFAULT 0,
             image TEXT NOT NULL DEFAULT '',          -- file name in data/slips
             status TEXT NOT NULL DEFAULT 'reading',  -- reading | review | recorded | duplicate | rejected | not_slip | error
             reason TEXT NOT NULL DEFAULT '',         -- why it was not recorded automatically
             amount REAL, pay_date TEXT NOT NULL DEFAULT '', pay_time TEXT NOT NULL DEFAULT '', ref TEXT NOT NULL DEFAULT '',
             sender_name TEXT NOT NULL DEFAULT '', sender_bank TEXT NOT NULL DEFAULT '',
             receiver_name TEXT NOT NULL DEFAULT '', receiver_bank TEXT NOT NULL DEFAULT '', receiver_account TEXT NOT NULL DEFAULT '',
             confidence TEXT NOT NULL DEFAULT '', ai_note TEXT NOT NULL DEFAULT '',
             row_id INTEGER, day INTEGER, recorded_amount REAL, prev_mark TEXT,   -- where it was recorded (income_cells), for undo
             recorded_by TEXT NOT NULL DEFAULT '', recorded_at TEXT,
             created_at TEXT NOT NULL DEFAULT (datetime('now', 'localtime'))
           );
           CREATE INDEX slips_status ON slips(status);
           CREATE INDEX slips_ref ON slips(ref);
        """,
        // 9: receipts as tax invoices. total stays the amount to pay (VAT included)
        """
           ALTER TABLE receipts ADD COLUMN vat_mode TEXT NOT NULL DEFAULT '';  -- '' no VAT shown | incl (prices include VAT) | excl (VAT added)
           ALTER TABLE receipts ADD COLUMN vat REAL NOT NULL DEFAULT 0;
        """,
        // 10: VAT report
        VatReport.Migration,
    ];

    public string Id => "rental";
    public string Name => "รถเช่า";
    public string Icon => "🚗";
    public string Version => "1.0.0";
    public string Description => "บันทึกรายได้-รายจ่ายรถเช่ารายวัน และสรุปทั้งปี";
    public string CustomerGroup => "รถเช่า";
    public IReadOnlyList<MenuItem> Menu { get; } =
    [
        new("บันทึกรายเดือน", "month.html"),
        new("สลิปจากไลน์", "slips.html"),
        new("สรุปทั้งปี", "summary.html"),
        new("แผนที่รถ (GPS)", "gps.html"),
        new("ประวัติการวิ่ง (GPS)", "gps-history.html"),
        new("ใบเสร็จ", "receipts.html"),
        new("ภาษีซื้อ-ภาษีขาย (VAT)", "vat.html"),
        new("สัญญาเช่า", "contracts.html"),
        new("สรุปค้างค่าเช่า", "arrears.html"),
        new("รถ", "cars.html"),
    ];
    public IReadOnlyList<Feature> Features { get; } =
    [
        new("slips", "อ่านสลิปจากไลน์", "อ่านรูปสลิปที่ลูกค้าส่งเข้าแชทบอทด้วย AI แล้วลงยอดรายได้ (คิดค่า AI ต่อรูป) ถ้าปิด ระบบจะไม่เก็บและไม่อ่านรูปที่ส่งเข้ามา", "slips.html"),
    ];
    public IReadOnlyList<string> Migrations => MigrationList;

    public void Setup(ModuleContext ctx)
    {
        var vat = VatReport.Setup(ctx);
        SetupRoutes(ctx, vat);
        Contracts.Setup(ctx);
        Receipts.Setup(ctx);
        CarHistory.Setup(ctx, vat);
        Slips.Setup(ctx);
        ArrearsNotice.Setup(ctx);
        Gps.Setup(ctx);
    }

    // ---------- routes.js ----------
    static (double y, double m) Ym(Req req)
    {
        double y = req.ParamNum("year"), m = req.ParamNum("month");
        if (!(y >= 2000 && y <= 2200) || !(m >= 1 && m <= 12)) throw new Exception("ปี/เดือนไม่ถูกต้อง");
        return (y, m);
    }
    static string Kind(Req req)
    {
        var k = req.Param("kind");
        if (k != "income" && k != "expense") throw new Exception("ประเภทไม่ถูกต้อง");
        return k;
    }

    static void SetupRoutes(ModuleContext ctx, VatReport vat)
    {
        var db = ctx.Db;
        var customers = ctx.Core.Customers;
        var svc = new RentalService(db, customers);
        customers.RegisterUsage(svc.CustomerUsage);
        // tag every customer this module already uses with the 'rental' group (idempotent)
        var used = db.All(@"SELECT customer_id AS id FROM income_rows WHERE customer_id IS NOT NULL
    UNION SELECT customer_id FROM contracts WHERE customer_id IS NOT NULL UNION SELECT guarantor_id FROM contracts WHERE guarantor_id IS NOT NULL
    UNION SELECT customer_id FROM receipts WHERE customer_id IS NOT NULL");
        foreach (var u in used) customers.AddGroup(u.LongN("id"), "rental");

        var r = ctx.Router;
        r.Get("/cars", _ => svc.ListCars());
        r.Get("/cars/{id}", req => svc.GetCar(req.ParamNum("id")) ?? throw new Exception("ไม่พบรถ"));
        r.Post("/cars", req => svc.SaveCar(req.Body));
        r.Put("/cars/{id}", req => svc.SaveCar(req.Body, req.ParamNum("id")));
        r.Delete("/cars/{id}", req => svc.DeleteCar(req.ParamNum("id")));

        r.Get("/month/{year}/{month}", req => { var (y, m) = Ym(req); return svc.GetMonth(y, m); });
        r.Post("/month/{year}/{month}/template", req => { var (y, m) = Ym(req); return svc.AddTemplate(y, m); });
        r.Post("/month/{year}/{month}/copy-previous", req => { var (y, m) = Ym(req); return svc.CopyFromPrevious(y, m); });
        r.Post("/month/{year}/{month}/{kind}", req =>
        {
            var (y, m) = Ym(req);
            return Kind(req) == "income" ? svc.AddIncomeRow(y, m, req.Body) : svc.AddExpenseRow(y, m, req.Body);
        });
        r.Put("/rows/{kind}/{id}", req => Kind(req) == "income"
            ? svc.UpdateIncomeRow(req.ParamNum("id"), req.Body)
            : svc.UpdateExpenseRow(req.ParamNum("id"), req.Body));
        r.Delete("/rows/{kind}/{id}", req => { svc.DeleteRow(Kind(req), req.ParamNum("id")); return (object?)null; });
        r.Post("/cells/{kind}", req =>
        {
            var kind = Kind(req);
            return new { updated = svc.SetCells(kind, Changes(J.Get(req.Body, "changes"))) };
        });

        r.Post("/entries/{kind}", req => Kind(req) == "income" ? svc.AddIncomeEntry(req.Body) : db.Tx(() =>
        {
            var e = svc.AddExpenseEntry(req.Body);
            vat.AddWithExpense(e.row_id, e.day, req.Body); // refused VAT (e.g. more than 7%) undoes the expense too
            return e;
        }));

        r.Post("/colors/{kind}", req =>
        {
            var kind = Kind(req);
            return new { updated = svc.SetColors(kind, Changes(J.Get(req.Body, "changes"))) };
        });

        r.Get("/summary/{year}", req => svc.GetSummary(req.ParamNum("year")));
        r.Get("/customers", req => customers.Search(req.Query("q"), 1000));
    }

    // (req.body?.changes || []).slice(0, 5000)
    static List<JsonNode?> Changes(JsonNode? v)
    {
        if (!J.Truthy(v)) return [];
        if (v is JsonArray a) return [.. a.Take(5000)];
        if (J.ToPlain(v) is string) return []; // a string's characters have no row_id/day: nothing is written
        throw new Exception("(req.body?.changes || []).slice is not a function");
    }
}
