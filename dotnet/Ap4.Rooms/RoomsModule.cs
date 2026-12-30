// Room rental module (ห้องเช่า). Own database: data/modules/rooms.db
// Buildings > rooms > tenant (core customer). Monthly water/electric meter readings,
// invoices (ใบแจ้งหนี้) that become receipts (ใบเสร็จรับเงิน) when paid, LINE sending via core.Line.
// Port of modules/rooms/module.js — migrations are copied verbatim (existing databases already have them).
using Ap4.Core;

namespace Ap4.Rooms;

public sealed class RoomsModule : IAppModule
{
    public string Id => "rooms";
    public string Name => "ห้องเช่า";
    public string Icon => "🏠";
    public string CustomerGroup => "ห้องเช่า";
    public string Version => "1.0.0";
    public string Description => "อาคาร ห้อง ผู้เช่า มิเตอร์น้ำไฟ ใบแจ้งหนี้และใบเสร็จ";

    public IReadOnlyList<MenuItem> Menu { get; } =
    [
        new("ใบแจ้งหนี้ / ใบเสร็จ", "bills.html"),
        new("จดมิเตอร์น้ำไฟ", "meters.html"),
        new("ห้องและอาคาร", "rooms.html"),
        new("สัญญาเช่าห้อง", "contracts.html"),
    ];

    public IReadOnlyList<string> Migrations { get; } =
    [
        """
        CREATE TABLE buildings (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             name NVARCHAR(MAX) NOT NULL,
             address NVARCHAR(MAX) NOT NULL DEFAULT '',
             water_rate FLOAT,                        -- บาท/หน่วย (NULL = ใช้ค่าตั้งต้นของระบบ)
             elec_rate FLOAT,
             sort FLOAT NOT NULL DEFAULT 0,
             note NVARCHAR(MAX) NOT NULL DEFAULT ''
           );
           CREATE TABLE rooms (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             building_id BIGINT NOT NULL REFERENCES buildings(id),
             name NVARCHAR(MAX) NOT NULL,                     -- ชื่อ/เลขห้อง
             floor NVARCHAR(MAX) NOT NULL DEFAULT '',
             rent FLOAT,                              -- ค่าเช่ารายเดือน
             daily_rate FLOAT,                        -- ค่าเช่ารายวัน (ต่อคืน)
             deposit FLOAT,                           -- เงินประกัน
             water_rate FLOAT, elec_rate FLOAT,        -- NULL = ใช้ของอาคาร
             extras NVARCHAR(MAX) NOT NULL DEFAULT '[]',      -- ค่าใช้จ่ายคงที่อื่น [{label, amount}] เช่น ค่าส่วนกลาง เน็ต
             customer_id BIGINT,                    -- ผู้เช่าปัจจุบัน (core.customers.id)
             rent_type NVARCHAR(MAX) NOT NULL DEFAULT 'รายเดือน', -- รายเดือน | รายวัน
             move_in NVARCHAR(MAX) NOT NULL DEFAULT '',       -- YYYY-MM-DD
             move_out NVARCHAR(MAX) NOT NULL DEFAULT '',      -- กำหนดออก (รายวัน = วันเช็คเอาท์)
             active BIGINT NOT NULL DEFAULT 1,
             sort FLOAT NOT NULL DEFAULT 0,
             note NVARCHAR(MAX) NOT NULL DEFAULT ''
           );
           CREATE INDEX rooms_building ON rooms(building_id);
           CREATE TABLE meters (
             room_id BIGINT NOT NULL REFERENCES rooms(id) ON DELETE CASCADE,
             year BIGINT NOT NULL, month BIGINT NOT NULL,
             water_prev FLOAT, water_curr FLOAT,
             elec_prev FLOAT, elec_curr FLOAT,
             read_date NVARCHAR(40) NOT NULL DEFAULT '',
             PRIMARY KEY (room_id, year, month)
           );
           CREATE TABLE bills (
             id BIGINT IDENTITY(1,1) PRIMARY KEY,
             doc_no NVARCHAR(200) NOT NULL UNIQUE,            -- เลขที่ใบแจ้งหนี้
             receipt_no NVARCHAR(200),                 -- เลขที่ใบเสร็จ (ออกเมื่อรับเงิน)
             year BIGINT NOT NULL, month BIGINT NOT NULL,
             room_id BIGINT, building_id BIGINT,
             room_label NVARCHAR(MAX) NOT NULL DEFAULT '',    -- snapshot เช่น "อาคาร A ห้อง 101"
             customer_id BIGINT,
             customer_name NVARCHAR(MAX) NOT NULL DEFAULT '', customer_address NVARCHAR(MAX) NOT NULL DEFAULT '',
             customer_tax_id NVARCHAR(MAX) NOT NULL DEFAULT '', customer_phone NVARCHAR(MAX) NOT NULL DEFAULT '',
             rent_type NVARCHAR(MAX) NOT NULL DEFAULT '',
             issue_date NVARCHAR(40), due_date NVARCHAR(40),
             items NVARCHAR(MAX) NOT NULL DEFAULT '[]',       -- [{description, qty, unit_price}]
             total FLOAT NOT NULL DEFAULT 0,
             note NVARCHAR(MAX) NOT NULL DEFAULT '',
             payment NVARCHAR(MAX) NOT NULL DEFAULT '{}',     -- {paid, method, bank, ref, date, amount}
             status NVARCHAR(20) NOT NULL DEFAULT 'issued',  -- issued | void
             share_token NVARCHAR(100),
             line_sent_at NVARCHAR(40), reminded_at NVARCHAR(40), remind_count BIGINT NOT NULL DEFAULT 0,
             created_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120)),
             updated_at NVARCHAR(40) NOT NULL DEFAULT (CONVERT(CHAR(19), SYSUTCDATETIME(), 120))
           );
           CREATE UNIQUE INDEX bills_receipt_no ON bills(receipt_no) WHERE receipt_no IS NOT NULL;
           CREATE UNIQUE INDEX bills_share ON bills(share_token) WHERE share_token IS NOT NULL;
           CREATE INDEX bills_ym ON bills(year, month);
           CREATE INDEX bills_room ON bills(room_id);
           CREATE TABLE settings ([key] NVARCHAR(200) NOT NULL PRIMARY KEY, value NVARCHAR(MAX) NOT NULL);
        """,
        // 2: meter photos (file names under <dataDir>/rooms/meter-photos/) + where each reading came from
        """
        ALTER TABLE meters ADD water_photo NVARCHAR(MAX) NOT NULL DEFAULT '';
           ALTER TABLE meters ADD elec_photo NVARCHAR(MAX) NOT NULL DEFAULT '';
           ALTER TABLE meters ADD water_src NVARCHAR(MAX) NOT NULL DEFAULT '';  -- '' typed | ai
           ALTER TABLE meters ADD elec_src NVARCHAR(MAX) NOT NULL DEFAULT '';
        """,
        // 3: lease contracts
        RoomContracts.Migration,
    ];

    public void Setup(ModuleContext ctx) { new RoomsRoutes(ctx).Map(); RoomContracts.Map(ctx); }
}
