// Rental-car income/expense module. Own database: data/modules/rental.db
// Customers live in the core DB; this module only stores customer_id and asks core for names.
const MIGRATIONS = [
  `CREATE TABLE cars (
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
   );`,
  // 2: long-term rental contracts (form fields kept as JSON) + module settings (e.g. lessor defaults)
  `CREATE TABLE contracts (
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
   CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);`,
  // 3: monthly invoices/receipts (ใบแจ้งหนี้/ใบเสร็จรับเงิน), one per income row
  `CREATE TABLE receipts (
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
   CREATE INDEX receipts_row ON receipts(income_row_id);`,
  // 4: car registration details + tax and insurance history
  `ALTER TABLE cars ADD COLUMN brand TEXT NOT NULL DEFAULT '';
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
   CREATE INDEX car_insurances_car ON car_insurances(car_id);`,
  // 5: LINE — secret share link per receipt + when it was sent / reminded
  `ALTER TABLE receipts ADD COLUMN share_token TEXT;
   ALTER TABLE receipts ADD COLUMN line_sent_at TEXT;
   ALTER TABLE receipts ADD COLUMN reminded_at TEXT;
   ALTER TABLE receipts ADD COLUMN remind_count INTEGER NOT NULL DEFAULT 0;
   CREATE UNIQUE INDEX receipts_share ON receipts(share_token);`,
  // 6: maintenance history + link from car history records to the expense sheet
  `CREATE TABLE car_maintenance (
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
   CREATE UNIQUE INDEX expense_rows_source ON expense_rows(source);`,
];

module.exports = {
  id: 'rental',
  name: 'รถเช่า',
  icon: '🚗',
  customerGroup: 'รถเช่า',
  version: '1.0.0',
  description: 'บันทึกรายได้-รายจ่ายรถเช่ารายวัน และสรุปทั้งปี',
  menu: [
    { label: 'บันทึกรายเดือน', path: 'month.html' },
    { label: 'สรุปทั้งปี', path: 'summary.html' },
    { label: 'ใบเสร็จ', path: 'receipts.html' },
    { label: 'สัญญาเช่า', path: 'contracts.html' },
    { label: 'รถ', path: 'cars.html' },
  ],
  migrations: MIGRATIONS,
  setup: ctx => { require('./routes')(ctx); require('./contracts')(ctx); require('./receipts')(ctx); require('./car-history')(ctx); },
};
