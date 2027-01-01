// Rental-car income/expense module. Own database schema: rental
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
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             code NVARCHAR(100) NOT NULL DEFAULT '',          -- e.g. ตั๊ก#1
             name NVARCHAR(MAX) NOT NULL,                     -- e.g. yaris จร6549 ขาว
             plate NVARCHAR(MAX) NOT NULL DEFAULT '',
             partner NVARCHAR(MAX) NOT NULL DEFAULT '',       -- หุ้นส่วน/เจ้าของ เช่น ตั๊ก ต๋อง เปิ้ล
             cost_type NVARCHAR(MAX) NOT NULL DEFAULT 'ค่างวด', -- ค่างวด | ค่าเช่าช่วง
             default_rate FLOAT,
             sort FLOAT NOT NULL DEFAULT 0,
             active BIGINT NOT NULL DEFAULT 1,
             note NVARCHAR(MAX) NOT NULL DEFAULT ''
           );
           CREATE TABLE income_rows (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             year BIGINT NOT NULL, month BIGINT NOT NULL,
             car_id BIGINT REFERENCES cars(id),
             customer_id BIGINT,                    -- core.customers.id (other DB, no FK)
             renter_name NVARCHAR(MAX) NOT NULL DEFAULT '',   -- name as typed/snapshot
             rate FLOAT,
             deposit NVARCHAR(MAX) NOT NULL DEFAULT '',       -- ประกัน/ดาวน์
             note NVARCHAR(MAX) NOT NULL DEFAULT '',
             sort FLOAT NOT NULL DEFAULT 0
           );
           CREATE INDEX income_rows_ym ON income_rows(year, month);
           CREATE TABLE income_cells (
             row_id BIGINT NOT NULL REFERENCES income_rows(id) ON DELETE CASCADE,
             day BIGINT NOT NULL CHECK (day BETWEEN 1 AND 31),
             amount FLOAT,                             -- numeric value
             mark NVARCHAR(MAX),                               -- non-numeric text like '-', 'ศ', 'ฟ'
             PRIMARY KEY (row_id, day)
           );
           CREATE TABLE expense_rows (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             year BIGINT NOT NULL, month BIGINT NOT NULL,
             car_id BIGINT REFERENCES cars(id),      -- NULL = ทั่วไป/อื่นๆ
             description NVARCHAR(MAX) NOT NULL DEFAULT '',
             recurring BIGINT NOT NULL DEFAULT 0,    -- copied to next month
             note NVARCHAR(MAX) NOT NULL DEFAULT '',
             sort FLOAT NOT NULL DEFAULT 0
           );
           CREATE INDEX expense_rows_ym ON expense_rows(year, month);
           CREATE TABLE expense_cells (
             row_id BIGINT NOT NULL REFERENCES expense_rows(id) ON DELETE CASCADE,
             day BIGINT NOT NULL CHECK (day BETWEEN 1 AND 31),
             amount FLOAT,
             mark NVARCHAR(MAX),
             PRIMARY KEY (row_id, day)
           );
        """,
        // 2: long-term rental contracts (form fields kept as JSON) + module settings (e.g. lessor defaults)
        """
        CREATE TABLE contracts (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             contract_no NVARCHAR(MAX) NOT NULL DEFAULT '',
             car_id BIGINT REFERENCES cars(id),
             customer_id BIGINT,                    -- core.customers.id of the tenant
             guarantor_id BIGINT,                   -- core.customers.id of the guarantor
             start_date NVARCHAR(40), end_date NVARCHAR(40),
             rate FLOAT,
             status NVARCHAR(20) NOT NULL DEFAULT 'draft',   -- draft | active | closed
             data NVARCHAR(MAX) NOT NULL DEFAULT '{}',
             created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120)),
             updated_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
           );
           CREATE TABLE settings ([key] NVARCHAR(200) NOT NULL PRIMARY KEY, value NVARCHAR(MAX) NOT NULL);
        """,
        // 3: monthly invoices/receipts (ใบแจ้งหนี้/ใบเสร็จรับเงิน), one per income row
        """
        CREATE TABLE receipts (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             doc_no NVARCHAR(200) NOT NULL UNIQUE,
             year BIGINT NOT NULL, month BIGINT NOT NULL,
             income_row_id BIGINT,                  -- source row (no FK: receipt outlives the row)
             car_id BIGINT,
             customer_id BIGINT,                    -- core.customers.id
             customer_name NVARCHAR(MAX) NOT NULL DEFAULT '', customer_address NVARCHAR(MAX) NOT NULL DEFAULT '',
             customer_tax_id NVARCHAR(MAX) NOT NULL DEFAULT '', customer_phone NVARCHAR(MAX) NOT NULL DEFAULT '', customer_branch NVARCHAR(MAX) NOT NULL DEFAULT '',
             issue_date NVARCHAR(40), due_date NVARCHAR(40),
             items NVARCHAR(MAX) NOT NULL DEFAULT '[]',       -- [{description, qty, unit_price}]
             total FLOAT NOT NULL DEFAULT 0,
             note NVARCHAR(MAX) NOT NULL DEFAULT '',
             payment NVARCHAR(MAX) NOT NULL DEFAULT '{}',     -- {paid, method, bank, ref, date, amount}
             status NVARCHAR(20) NOT NULL DEFAULT 'issued',  -- issued | void
             created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120)),
             updated_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
           );
           CREATE INDEX receipts_ym ON receipts(year, month);
           CREATE INDEX receipts_row ON receipts(income_row_id);
        """,
        // 4: car registration details + tax and insurance history
        """
        ALTER TABLE cars ADD brand NVARCHAR(MAX) NOT NULL DEFAULT '';
           ALTER TABLE cars ADD model NVARCHAR(MAX) NOT NULL DEFAULT '';
           ALTER TABLE cars ADD color NVARCHAR(MAX) NOT NULL DEFAULT '';
           ALTER TABLE cars ADD reg_year NVARCHAR(MAX) NOT NULL DEFAULT '';      -- ปีที่จดทะเบียน (พ.ศ. หรือ ค.ศ. ตามที่กรอก)
           ALTER TABLE cars ADD reg_date NVARCHAR(40) NOT NULL DEFAULT '';      -- วันที่จดทะเบียน (YYYY-MM-DD)
           ALTER TABLE cars ADD plate_province NVARCHAR(MAX) NOT NULL DEFAULT '';
           ALTER TABLE cars ADD vin NVARCHAR(MAX) NOT NULL DEFAULT '';           -- เลขตัวถัง
           ALTER TABLE cars ADD engine_no NVARCHAR(MAX) NOT NULL DEFAULT '';     -- เลขเครื่องยนต์/มอเตอร์
           CREATE TABLE car_taxes (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             car_id BIGINT NOT NULL REFERENCES cars(id) ON DELETE CASCADE,
             paid_date NVARCHAR(40) NOT NULL DEFAULT '',     -- วันที่ต่อภาษี
             expiry_date NVARCHAR(40) NOT NULL DEFAULT '',   -- วันสิ้นอายุภาษี
             amount FLOAT,
             note NVARCHAR(MAX) NOT NULL DEFAULT ''
           );
           CREATE INDEX car_taxes_car ON car_taxes(car_id);
           CREATE TABLE car_insurances (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             car_id BIGINT NOT NULL REFERENCES cars(id) ON DELETE CASCADE,
             kind NVARCHAR(MAX) NOT NULL DEFAULT 'ประกันภัย', -- ประกันภัย | พ.ร.บ.
             company NVARCHAR(MAX) NOT NULL DEFAULT '',
             policy_no NVARCHAR(MAX) NOT NULL DEFAULT '',
             coverage NVARCHAR(MAX) NOT NULL DEFAULT '',      -- ชั้น 1 / 2+ / 3+ / 3
             start_date NVARCHAR(40) NOT NULL DEFAULT '',
             end_date NVARCHAR(40) NOT NULL DEFAULT '',
             premium FLOAT,
             sum_insured FLOAT,
             note NVARCHAR(MAX) NOT NULL DEFAULT ''
           );
           CREATE INDEX car_insurances_car ON car_insurances(car_id);
        """,
        // 5: LINE — secret share link per receipt + when it was sent / reminded
        """
        ALTER TABLE receipts ADD share_token NVARCHAR(100);
           ALTER TABLE receipts ADD line_sent_at NVARCHAR(40);
           ALTER TABLE receipts ADD reminded_at NVARCHAR(40);
           ALTER TABLE receipts ADD remind_count BIGINT NOT NULL DEFAULT 0;
           GO
           CREATE UNIQUE INDEX receipts_share ON receipts(share_token) WHERE share_token IS NOT NULL;
        """,
        // 6: maintenance history + link from car history records to the expense sheet
        """
        CREATE TABLE car_maintenance (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             car_id BIGINT NOT NULL REFERENCES cars(id) ON DELETE CASCADE,
             service_date NVARCHAR(40) NOT NULL DEFAULT '',
             kind NVARCHAR(MAX) NOT NULL DEFAULT 'เช็คระยะ',   -- เช็คระยะ | ยาง | ซ่อม | ...
             mileage BIGINT,                         -- เลขไมล์ตอนเข้ารับบริการ
             garage NVARCHAR(MAX) NOT NULL DEFAULT '',         -- อู่/ศูนย์บริการ
             description NVARCHAR(MAX) NOT NULL DEFAULT '',    -- รายการที่ทำ
             amount FLOAT,
             next_date NVARCHAR(40) NOT NULL DEFAULT '',      -- นัดครั้งถัดไป
             next_mileage BIGINT,
             note NVARCHAR(MAX) NOT NULL DEFAULT ''
           );
           CREATE INDEX car_maintenance_car ON car_maintenance(car_id);
           -- 'taxes:12' | 'insurances:3' | 'maintenance:5' when the row was made from a car history record
           ALTER TABLE expense_rows ADD source NVARCHAR(200);
           GO
           CREATE UNIQUE INDEX expense_rows_source ON expense_rows(source) WHERE source IS NOT NULL;
        """,
        // 7: background colours of cells in the month sheet, per row: JSON {"d5":"#ff0000","car_id":"#00ff00"}
        """
           ALTER TABLE income_rows ADD colors NVARCHAR(MAX);
           ALTER TABLE expense_rows ADD colors NVARCHAR(MAX);
        """,
        // 8: transfer slips received by the LINE bot (or uploaded), read by AI and recorded in the month sheet
        """
           CREATE TABLE slips (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             message_id NVARCHAR(200),                  -- LINE message id; NULL = uploaded by staff
             line_user_id NVARCHAR(200) NOT NULL DEFAULT '', line_name NVARCHAR(MAX) NOT NULL DEFAULT '', in_group BIGINT NOT NULL DEFAULT 0,
             image NVARCHAR(MAX) NOT NULL DEFAULT '',          -- file name in data/slips
             status NVARCHAR(20) NOT NULL DEFAULT 'reading',  -- reading | review | recorded | duplicate | rejected | not_slip | error
             reason NVARCHAR(MAX) NOT NULL DEFAULT '',         -- why it was not recorded automatically
             amount FLOAT, pay_date NVARCHAR(40) NOT NULL DEFAULT '', pay_time NVARCHAR(MAX) NOT NULL DEFAULT '', ref NVARCHAR(200) NOT NULL DEFAULT '',
             sender_name NVARCHAR(MAX) NOT NULL DEFAULT '', sender_bank NVARCHAR(MAX) NOT NULL DEFAULT '',
             receiver_name NVARCHAR(MAX) NOT NULL DEFAULT '', receiver_bank NVARCHAR(MAX) NOT NULL DEFAULT '', receiver_account NVARCHAR(MAX) NOT NULL DEFAULT '',
             confidence NVARCHAR(MAX) NOT NULL DEFAULT '', ai_note NVARCHAR(MAX) NOT NULL DEFAULT '',
             row_id BIGINT, day BIGINT, recorded_amount FLOAT, prev_mark NVARCHAR(MAX),   -- where it was recorded (income_cells), for undo
             recorded_by NVARCHAR(MAX) NOT NULL DEFAULT '', recorded_at NVARCHAR(40),
             created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSDATETIME(), 120))
           );
           CREATE UNIQUE INDEX slips_message ON slips(message_id) WHERE message_id IS NOT NULL;
           CREATE INDEX slips_status ON slips(status);
           CREATE INDEX slips_ref ON slips(ref);
        """,
        // 9: receipts as tax invoices. total stays the amount to pay (VAT included)
        """
           ALTER TABLE receipts ADD vat_mode NVARCHAR(MAX) NOT NULL DEFAULT '';  -- '' no VAT shown | incl (prices include VAT) | excl (VAT added)
           ALTER TABLE receipts ADD vat FLOAT NOT NULL DEFAULT 0;
        """,
        // 10: VAT report
        VatReport.Migration,
        // 11: a slip can also be matched to an amount that is already in the month sheet (nothing is added to the sheet)
        """
           ALTER TABLE slips ADD match_kind NVARCHAR(20);      -- income | expense
           ALTER TABLE slips ADD match_row BIGINT;             -- income_rows.id / expense_rows.id
           ALTER TABLE slips ADD match_day BIGINT;
           ALTER TABLE slips ADD matched_by NVARCHAR(MAX) NOT NULL DEFAULT '';
           ALTER TABLE slips ADD matched_at NVARCHAR(40);
           GO
           CREATE UNIQUE INDEX slips_match ON slips(match_kind, match_row, match_day) WHERE match_kind IS NOT NULL;
        """,
        // 12: money in or money out
        """
           ALTER TABLE slips ADD kind NVARCHAR(20) NOT NULL DEFAULT '';            -- income | expense | '' = not known
           ALTER TABLE slips ADD kind_by NVARCHAR(MAX) NOT NULL DEFAULT '';        -- who chose it, '' = worked out from the accounts
           ALTER TABLE slips ADD sender_account NVARCHAR(MAX) NOT NULL DEFAULT '';
           GO
           UPDATE slips SET kind = CASE WHEN status = 'matched' THEN match_kind ELSE 'income' END
             WHERE status IN ('matched','recorded') OR line_user_id <> '';
        """,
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
        new("สลิปโอนเงิน", "slips.html"),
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
        new("slips", "อ่านสลิปจากไลน์", "อ่านรูปสลิปที่ลูกค้าส่งเข้าแชทบอทด้วย AI แล้วลงยอดรายได้ (คิดค่า AI ต่อรูป) ถ้าปิด ระบบจะไม่เก็บและไม่อ่านรูปที่ส่งเข้ามา (หน้า สลิปโอนเงิน ยังอัปโหลดเองได้)"),
    ];
    public IReadOnlyList<string> Migrations => MigrationList;
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ExtraDbs { get; } = new Dictionary<string, IReadOnlyList<string>> { ["gps"] = Gps.Migrations };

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
        r.Post("/year/{year}/cars", req =>
        {
            var y = req.ParamNum("year");
            if (!J.IsNum(y) || y != Math.Floor(y) || y < 2000 || y > 2100) throw new Exception("ปีไม่ถูกต้อง");
            return svc.AddCarsToYear(y);
        });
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
