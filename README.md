# AP4 — ระบบบันทึกรายได้รายจ่าย (core + โมดูล)

## เริ่มใช้งาน

เซิร์ฟเวอร์เขียนด้วย ASP.NET Core (.NET 10) อยู่ในโฟลเดอร์ `dotnet/` ต้องมี .NET SDK 10 ขึ้นไป

```powershell
dotnet run --project dotnet\Ap4.Server
```

เปิด http://localhost:3000 — ครั้งแรกระบบจะให้สร้างบัญชีผู้ดูแล (admin)

นำเข้าข้อมูลจาก Excel (ชีท `2569` + ชีทเดือน `มค`…`ธค`):

```powershell
dotnet run --project dotnet\Ap4.Server -- import-rental "C:\path\ลูกค้ารถเช่า ประจำ 2026.xlsx"
```

ใส่ `--force` เพื่อลบข้อมูลปีนั้นแล้วนำเข้าใหม่ หลังนำเข้า โปรแกรมจะพิมพ์ตารางเทียบยอดกับชีทสรุป

ติดตั้งบนเซิร์ฟเวอร์ (Windows service, ไม่ต้องติดตั้ง .NET บนเครื่องปลายทาง) ดู [docs/DEPLOY.md](docs/DEPLOY.md)

> ไฟล์ `server.js`, `package.json`, `core/*.js` และ `modules/*/*.js` (นอกโฟลเดอร์ `public`) คือเซิร์ฟเวอร์ Node.js รุ่นเดิม
> ใช้ไฟล์ SQLite เดิม จึงไม่เห็นข้อมูลใหม่ใน SQL Server เก็บไว้อ้างอิงเท่านั้น ลบได้เมื่อใช้รุ่น .NET แทนแล้ว

## โมดูล

- **รถเช่า** (`modules/rental`) — บันทึกรายวัน/รายเดือน สรุปทั้งปี สัญญาเช่า ใบเสร็จ ข้อมูลรถ (ประวัติบำรุงรักษา ภาษี ประกัน/พ.ร.บ. ที่ลงเป็นรายจ่ายของรถในหน้าบันทึกรายเดือนให้อัตโนมัติ) รายงานภาษีซื้อ-ภาษีขาย (VAT 7%) จากตารางรายรับ-รายจ่าย และไฟล์ Excel ส่งบัญชี แผนที่รถและประวัติการวิ่งจากเว็บ GPS axis888.com (เก็บใน schema `gps`)
- **ห้องเช่า** (`modules/rooms`) — อาคาร ห้อง ผู้เช่า จดมิเตอร์น้ำไฟ ใบแจ้งหนี้ → ใบเสร็จ (รายเดือน/รายวัน) · ถ่ายรูปมิเตอร์ให้ AI (Claude) อ่านเลขได้ — ตั้ง API key ที่ ตั้งค่าระบบ › AI อ่านมิเตอร์

ลูกค้าใช้ร่วมกันทุกโมดูล (หน้า "ลูกค้า") เลือกได้ว่าเป็นลูกค้ากลุ่มรถเช่า ห้องเช่า หรือทั้งสอง และประเภทการเช่า รายวัน/รายเดือน

## ขายระบบแบบ subscription

ผู้ดูแลของ AP4 ตั้งโมดูลที่ขาย ราคา และวิธีคิดเงินที่ ขายระบบ › แพ็กเกจและราคา แล้วเปิดรับสมัคร ผู้สนใจสมัครที่ `/register.html` (มีลิงก์ที่หน้าแรก) และผู้ดูแลอนุมัติที่ ขายระบบ › ผู้สมัครใช้งาน
แต่ละกิจการมีตารางของตัวเองใน schema `t<เลขที่>_…` (รูปอยู่ที่ `data/tenants/<เลขที่>/`) เข้าสู่ระบบด้วย รหัสกิจการ + ชื่อผู้ใช้ + รหัสผ่าน (พนักงาน AP4 เว้นรหัสกิจการว่าง)
ราคา บิล และรายชื่อกิจการอยู่ใน schema `platform` · โค้ด: `dotnet/Ap4.Core/Platform.cs` (สมัคร อนุมัติ บิล), `TenantHost.cs` (แยกข้อมูลแต่ละกิจการ)

## เชื่อมต่อ LINE

แจ้งค้างชำระและส่งใบเสร็จผ่านบอท LINE Official Account (Messaging API) — วิธีตั้งค่าดู [docs/LINE.md](docs/LINE.md)

## โครงสร้าง

```
dotnet/Ap4.Server/        จุดเริ่ม (Program.cs): core + โหลดโมดูล, Windows service
dotnet/Ap4.Core/          ระบบกลาง → schema core
  Db.cs, J.cs, Http.cs    SQL Server (DbServer.cs = การเชื่อมต่อ, SqliteImport.cs = ย้ายข้อมูลเดิม), ตัวช่วย JSON, routing แบบ express
  Auth.cs                 login, session, จัดการผู้ใช้
  Customers.cs            ข้อมูลลูกค้า (ใช้ร่วมทุกโมดูล)
  Line.cs, Ai.cs          LINE Messaging API, AI อ่านมิเตอร์ (Claude)
  Modules.cs              สัญญาโมดูล (IAppModule) และตัวโหลด
dotnet/Ap4.Rental/        โมดูลรถเช่า → schema rental, gps (+ RentalImport.cs นำเข้า Excel)
dotnet/Ap4.Rooms/         โมดูลห้องเช่า → schema rooms
core/public/              หน้าเว็บกลาง: login, ลูกค้า, ผู้ใช้, โมดูล, shell.js (เมนู/แถบบน)
modules/<id>/public/      หน้าเว็บของแต่ละโมดูล (เสิร์ฟที่ /m/<id>/)
data/                     รูปที่อัปโหลด และ sqlserver.json (การเชื่อมต่อ SQL Server) — สำรองคู่กับฐานข้อมูล
```

ใช้ SQL Server ฐานข้อมูลเดียว: schema `core` เก็บผู้ใช้/ลูกค้า ส่วนแต่ละโมดูลมี schema ของตัวเอง (ตั้งค่า ย้ายข้อมูล สำรอง ดู [docs/SQLSERVER.md](docs/SQLSERVER.md))
โมดูลไม่อ่าน schema `core` ตรง ๆ แต่เรียกผ่าน `ctx.Core.Customers`, `ctx.Core.Line`, `ctx.Core.Ai`

## เพิ่มโมดูลใหม่

1. สร้างโปรเจกต์ `dotnet/Ap4.<Name>` (class library อ้างอิง Ap4.Core) แล้วเพิ่ม ProjectReference ใน Ap4.Server
2. เขียนคลาสโมดูล:

```csharp
public sealed class ExpensesModule : IAppModule
{
    public string Id => "expenses";               // a-z0-9_- ใช้เป็น URL และชื่อ schema
    public string Name => "ค่าใช้จ่ายสำนักงาน";
    public string Icon => "🧾";
    public string Version => "1.0.0";
    public string Description => "";
    public string CustomerGroup => "";
    public IReadOnlyList<MenuItem> Menu => [new("บันทึก", "index.html")];   // ไฟล์ใน modules/<id>/public/
    public IReadOnlyList<string> Migrations => ["CREATE TABLE items (id BIGINT IDENTITY PRIMARY KEY, title NVARCHAR(400))"]; // ต่อท้ายเท่านั้น
    public void Setup(ModuleContext ctx) => ctx.Router.Get("/items", req => ctx.Db.All("SELECT * FROM items"));
}
```

3. ใส่หน้าเว็บที่ `modules/<id>/public/`

รีสตาร์ทเซิร์ฟเวอร์ ระบบจะสร้าง schema `<id>`, รัน migrations, ผูก API ที่ `/api/m/<id>` (ต้อง login),
เสิร์ฟหน้าเว็บที่ `/m/<id>/` และเพิ่มเมนูให้อัตโนมัติ เปิด/ปิดโมดูลได้ที่หน้า "โมดูล"
หน้าเว็บของโมดูลใช้ `import { mountShell, api } from '/shell.js'` เพื่อได้เมนูและการเช็ก login เหมือนหน้าอื่น
รายละเอียดการเขียน API ดู [dotnet/PORTING.md](dotnet/PORTING.md)
