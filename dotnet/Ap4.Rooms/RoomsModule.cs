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
             id INTEGER PRIMARY KEY,
             name TEXT NOT NULL,
             address TEXT NOT NULL DEFAULT '',
             water_rate REAL,                        -- บาท/หน่วย (NULL = ใช้ค่าตั้งต้นของระบบ)
             elec_rate REAL,
             sort INTEGER NOT NULL DEFAULT 0,
             note TEXT NOT NULL DEFAULT ''
           );
           CREATE TABLE rooms (
             id INTEGER PRIMARY KEY,
             building_id INTEGER NOT NULL REFERENCES buildings(id),
             name TEXT NOT NULL,                     -- ชื่อ/เลขห้อง
             floor TEXT NOT NULL DEFAULT '',
             rent REAL,                              -- ค่าเช่ารายเดือน
             daily_rate REAL,                        -- ค่าเช่ารายวัน (ต่อคืน)
             deposit REAL,                           -- เงินประกัน
             water_rate REAL, elec_rate REAL,        -- NULL = ใช้ของอาคาร
             extras TEXT NOT NULL DEFAULT '[]',      -- ค่าใช้จ่ายคงที่อื่น [{label, amount}] เช่น ค่าส่วนกลาง เน็ต
             customer_id INTEGER,                    -- ผู้เช่าปัจจุบัน (core.customers.id)
             rent_type TEXT NOT NULL DEFAULT 'รายเดือน', -- รายเดือน | รายวัน
             move_in TEXT NOT NULL DEFAULT '',       -- YYYY-MM-DD
             move_out TEXT NOT NULL DEFAULT '',      -- กำหนดออก (รายวัน = วันเช็คเอาท์)
             active INTEGER NOT NULL DEFAULT 1,
             sort INTEGER NOT NULL DEFAULT 0,
             note TEXT NOT NULL DEFAULT ''
           );
           CREATE INDEX rooms_building ON rooms(building_id);
           CREATE TABLE meters (
             room_id INTEGER NOT NULL REFERENCES rooms(id) ON DELETE CASCADE,
             year INTEGER NOT NULL, month INTEGER NOT NULL,
             water_prev REAL, water_curr REAL,
             elec_prev REAL, elec_curr REAL,
             read_date TEXT NOT NULL DEFAULT '',
             PRIMARY KEY (room_id, year, month)
           );
           CREATE TABLE bills (
             id INTEGER PRIMARY KEY,
             doc_no TEXT NOT NULL UNIQUE,            -- เลขที่ใบแจ้งหนี้
             receipt_no TEXT UNIQUE,                 -- เลขที่ใบเสร็จ (ออกเมื่อรับเงิน)
             year INTEGER NOT NULL, month INTEGER NOT NULL,
             room_id INTEGER, building_id INTEGER,
             room_label TEXT NOT NULL DEFAULT '',    -- snapshot เช่น "อาคาร A ห้อง 101"
             customer_id INTEGER,
             customer_name TEXT NOT NULL DEFAULT '', customer_address TEXT NOT NULL DEFAULT '',
             customer_tax_id TEXT NOT NULL DEFAULT '', customer_phone TEXT NOT NULL DEFAULT '',
             rent_type TEXT NOT NULL DEFAULT '',
             issue_date TEXT, due_date TEXT,
             items TEXT NOT NULL DEFAULT '[]',       -- [{description, qty, unit_price}]
             total REAL NOT NULL DEFAULT 0,
             note TEXT NOT NULL DEFAULT '',
             payment TEXT NOT NULL DEFAULT '{}',     -- {paid, method, bank, ref, date, amount}
             status TEXT NOT NULL DEFAULT 'issued',  -- issued | void
             share_token TEXT UNIQUE,
             line_sent_at TEXT, reminded_at TEXT, remind_count INTEGER NOT NULL DEFAULT 0,
             created_at TEXT NOT NULL DEFAULT (datetime('now')),
             updated_at TEXT NOT NULL DEFAULT (datetime('now'))
           );
           CREATE INDEX bills_ym ON bills(year, month);
           CREATE INDEX bills_room ON bills(room_id);
           CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """,
        // 2: meter photos (file names under <dataDir>/rooms/meter-photos/) + where each reading came from
        """
        ALTER TABLE meters ADD COLUMN water_photo TEXT NOT NULL DEFAULT '';
           ALTER TABLE meters ADD COLUMN elec_photo TEXT NOT NULL DEFAULT '';
           ALTER TABLE meters ADD COLUMN water_src TEXT NOT NULL DEFAULT '';  -- '' typed | ai
           ALTER TABLE meters ADD COLUMN elec_src TEXT NOT NULL DEFAULT '';
        """,
        // 3: lease contracts
        RoomContracts.Migration,
    ];

    public void Setup(ModuleContext ctx) { new RoomsRoutes(ctx).Map(); RoomContracts.Map(ctx); }
}
