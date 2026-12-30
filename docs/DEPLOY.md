# ติดตั้งระบบบนเซิร์ฟเวอร์ (.NET)

ระบบฝั่งเซิร์ฟเวอร์เขียนด้วย ASP.NET Core (.NET 10) อยู่ในโฟลเดอร์ `dotnet/`
หน้าเว็บ (`core/public`, `modules/*/public`) ใช้ชุดเดียวกับเวอร์ชัน Node เดิม ข้อมูลเก็บใน SQL Server

**ก่อนเปิดครั้งแรก:** ตั้งค่าการเชื่อมต่อและย้ายข้อมูลเดิมตาม [SQLSERVER.md](SQLSERVER.md)

## 1. สร้างชุดติดตั้ง (ทำบนเครื่องที่พัฒนา)

ต้องมี .NET SDK 10 ขึ้นไปบนเครื่องนี้เท่านั้น เครื่องเซิร์ฟเวอร์ไม่ต้องติดตั้ง .NET เพราะชุดติดตั้งรวม runtime มาให้แล้ว (self-contained)

```powershell
dotnet publish D:\Company\ap4\dotnet\Ap4.Server -c Release -r win-x64 --self-contained true -o D:\Company\ap4\publish
```

ได้โฟลเดอร์ `publish` ที่มี `Ap4.Server.exe` และหน้าเว็บทั้งหมด (`core\public`, `modules\...\public`)

## 2. คัดลอกไปเครื่องเซิร์ฟเวอร์

1. คัดลอกโฟลเดอร์ `publish` ทั้งหมดไปที่เซิร์ฟเวอร์ เช่น `C:\ap4`
2. คัดลอกโฟลเดอร์ `data` จากเครื่องเดิมไปไว้ที่ `C:\ap4\data`
   - ปิดเซิร์ฟเวอร์เดิมก่อน
   - ต้องได้ไฟล์ `.db-wal` และ `.db-shm` ไปด้วย ไม่อย่างนั้นข้อมูลล่าสุดอาจหาย
3. ตั้งค่าในไฟล์ `C:\ap4\appsettings.json` (ไม่ใส่ก็ได้ ค่าเริ่มต้นคือพอร์ต 3000 และข้อมูลอยู่ที่ `C:\ap4\data`):

```json
{
  "PORT": "3000",
  "DATA_DIR": "C:\\ap4\\data",
  "Logging": { "LogLevel": { "Default": "Information", "Microsoft.AspNetCore": "Warning" } },
  "AllowedHosts": "*"
}
```

ลองเปิดดูก่อนว่าโปรแกรมทำงานได้:

```powershell
C:\ap4\Ap4.Server.exe
```

ถ้าขึ้นข้อความ `AP4 running at http://localhost:3000` ให้เปิด http://localhost:3000 ในเบราว์เซอร์บนเซิร์ฟเวอร์เพื่อดู แล้วกด Ctrl+C เพื่อปิด

## 3. ตั้งให้ทำงานตลอดเวลา (Windows service)

โปรแกรมรองรับการรันเป็น Windows service ในตัวอยู่แล้ว ไม่ต้องใช้ NSSM ให้รันคำสั่งเหล่านี้ใน PowerShell แบบ Administrator:

```powershell
sc.exe create AP4 binPath= "C:\ap4\Ap4.Server.exe" start= auto DisplayName= "AP4"
```
```powershell
sc.exe failure AP4 reset= 86400 actions= restart/5000/restart/5000/restart/5000
```
```powershell
sc.exe start AP4
```

ตรวจว่าทำงานแล้ว:

```powershell
(Invoke-WebRequest http://localhost:3000 -UseBasicParsing).StatusCode
```

**คำสั่งที่ใช้บ่อย:**
- ดูสถานะ: `sc.exe query AP4`
- หยุด: `sc.exe stop AP4`
- เริ่มใหม่: `sc.exe start AP4`
- ดูข้อผิดพลาด: Event Viewer › Windows Logs › Application

## 3ข. ใช้ IIS แทน Windows service (เลือกอย่างใดอย่างหนึ่งกับข้อ 3)

ถ้าเซิร์ฟเวอร์ใช้ IIS อยู่แล้ว หรืออยากจัดการเว็บผ่าน IIS Manager ให้ทำตามนี้แทนข้อ 3 **อย่าเปิดทั้ง service AP4 และ IIS พร้อมกัน** เพราะใช้ฐานข้อมูลชุดเดียวกัน (ถ้าเคยสร้าง service ไว้ ให้ลบก่อน: `sc.exe stop AP4` แล้ว `sc.exe delete AP4`)

คำสั่งทั้งหมดรันใน PowerShell แบบ Administrator

**ทางลัด (Windows Server): สคริปต์ `docs/setup-iis.ps1` ทำขั้นที่ 1–5 และ https ให้ทั้งหมด**
1. คัดลอกโฟลเดอร์ `publish` และ `setup-iis.ps1` ไปไว้ด้วยกันบน VPS เช่น `C:\deploy\publish` และ `C:\deploy\setup-iis.ps1`
2. ครั้งแรก สคริปต์จะให้กรอกรหัสผ่าน SQL Server ใน `C:\ap4\data\sqlserver.json` และย้ายข้อมูลเดิมให้ (ดู [SQLSERVER.md](SQLSERVER.md)) ถ้าข้อมูลเดิมอยู่เครื่องอื่น: คัดลอกโฟลเดอร์ `data` ไปไว้ที่ `C:\ap4\data` ก่อน (ปิดเซิร์ฟเวอร์เดิมก่อน และต้องได้ไฟล์ `.db-wal`, `.db-shm` ไปด้วย)
3. รันแบบใดแบบหนึ่ง (หน้าต่าง PowerShell ปกติบน Windows Server แสดงภาษาไทยเป็นกล่อง ถ้าอยากอ่านข้อความ ให้รันใน **Windows PowerShell ISE** แบบ Run as Administrator โดยเปลี่ยน `powershell -ExecutionPolicy Bypass -File` เป็น `Set-ExecutionPolicy -Scope Process Bypass -Force; &`):
   - **ยังไม่มีโดเมน (ใช้ IP):** ได้ https ด้วยใบรับรองที่สร้างเอง ข้อมูลเข้ารหัส แต่เบราว์เซอร์จะเตือนว่าไม่เป็นส่วนตัว
     ```powershell
     powershell -ExecutionPolicy Bypass -File C:\deploy\setup-iis.ps1 -PublicIp <IP สาธารณะของ VPS>
     ```
     ไม่ให้เบราว์เซอร์เตือน: คัดลอก `C:\ap4\ap4-certificate.cer` ไปเครื่องที่ใช้งาน ดับเบิลคลิก › Install Certificate › Local Machine › Trusted Root Certification Authorities
   - **มีโดเมนแล้ว:** ได้ใบรับรองจริงฟรีจาก Let's Encrypt ต่ออายุเองอัตโนมัติ (ใช้กับ LINE webhook ได้) ต้องตั้ง DNS record A ของโดเมนให้ชี้มาที่ VPS ก่อน การใส่ `-AcceptLetsEncryptTerms` คือยอมรับข้อตกลงของ Let's Encrypt (https://letsencrypt.org/repository/)
     ```powershell
     powershell -ExecutionPolicy Bypass -File C:\deploy\setup-iis.ps1 -Domain "ap4.example.com,www.ap4.example.com" -Email you@example.com -AcceptLetsEncryptTerms
     ```
   - ใส่ทุกชื่อที่ผู้ใช้จะพิมพ์เปิดเว็บ (ทั้งแบบมีและไม่มี www) คั่นด้วยจุลภาค ชื่อที่ไม่ได้ใส่จะขึ้นเตือนว่าการเชื่อมต่อไม่เป็นส่วนตัว
   - สคริปต์จะเปิด IIS ติดตั้ง Hosting Bundle (ดาวน์โหลดจาก Microsoft และตรวจ hash) คัดลอกโปรแกรมไป `C:\ap4` สร้าง App Pool/เว็บไซต์ `AP4` ให้สิทธิ์โฟลเดอร์ data ตั้ง https เปิด firewall แล้วทดสอบว่าเว็บตอบ
   - ผูกพอร์ต 80 (http) และ 443 (https) ทุก IP · ระบบจะพา http ไป https เอง (ค่า `HTTPS_REDIRECT` ใน appsettings.json) · ถ้า "Default Web Site" ใช้พอร์ตเดียวกัน สคริปต์จะปิดให้ (ไม่ได้ลบ)
   - ตัวเลือกอื่น: จำกัด IP ที่เข้าได้ `-AllowFrom "IP ออฟฟิศ"` · เปลี่ยนพอร์ต `-Port 8080 -HttpsPort 8443` · http อย่างเดียว `-NoHttps` · ถ้ามี service AP4 เดิม สคริปต์จะลบให้
   - อัปเดตเวอร์ชันใหม่: วาง `publish` ใหม่ทับใน `C:\deploy` แล้วรันคำสั่งเดิมซ้ำ (ไม่แตะ data, appsettings.json, web.config และใช้ใบรับรองเดิม)
   - ได้โดเมนทีหลัง: รันใหม่ด้วย `-Domain ... -Email ... -AcceptLetsEncryptTerms` สคริปต์จะเปลี่ยนจากใบรับรองสร้างเองเป็น Let's Encrypt ให้
4. เปิดพอร์ต 80 และ 443 ใน firewall ของผู้ให้บริการ VPS ด้วย (Security group / Network rules)

ถ้าอยากทำเองทีละขั้น ทำตามนี้:

**1. เปิดใช้ IIS**

Windows Server:

```powershell
Install-WindowsFeature Web-Server -IncludeManagementTools
```

Windows 10/11:

```powershell
Enable-WindowsOptionalFeature -Online -FeatureName IIS-WebServerRole,IIS-WebServer,IIS-ManagementConsole -All
```

**2. ติดตั้ง ASP.NET Core Hosting Bundle (.NET 10)**

ต้องติดตั้งแม้ชุดติดตั้งจะรวม .NET มาแล้ว เพราะมีตัวเชื่อม IIS (ASP.NET Core Module) ที่ IIS ต้องใช้
ดาวน์โหลดจาก https://dotnet.microsoft.com/download/dotnet/10.0 หัวข้อ ASP.NET Core Runtime › Windows › **Hosting Bundle** แล้วติดตั้ง จากนั้นรีสตาร์ท IIS:

```powershell
iisreset
```

ถ้าติดตั้ง Hosting Bundle ก่อนเปิด IIS ให้ติดตั้ง Hosting Bundle ซ้ำอีกรอบ (เลือก Repair)

**3. สร้าง Application Pool และเว็บไซต์**

ชุดติดตั้งจากข้อ 1 มีไฟล์ `web.config` มาให้แล้ว ใช้โฟลเดอร์ `C:\ap4` เหมือนเดิม

```powershell
Import-Module WebAdministration
```
```powershell
New-WebAppPool AP4; Set-ItemProperty IIS:\AppPools\AP4 -Name managedRuntimeVersion -Value ""; Set-ItemProperty IIS:\AppPools\AP4 -Name startMode -Value AlwaysRunning; Set-ItemProperty IIS:\AppPools\AP4 -Name processModel.idleTimeout -Value "00:00:00"; Set-ItemProperty IIS:\AppPools\AP4 -Name recycling.disallowOverlappingRotation -Value $true
```
```powershell
New-Website AP4 -PhysicalPath C:\ap4 -ApplicationPool AP4 -Port 3000 -IPAddress 127.0.0.1; Set-ItemProperty IIS:\Sites\AP4 -Name applicationDefaults.preloadEnabled -Value $true
```

ความหมายของค่าที่ตั้ง:
- `managedRuntimeVersion ""` = No Managed Code (ASP.NET Core ไม่ใช้ .NET Framework ของ IIS)
- `AlwaysRunning` + `idleTimeout 0` + `preloadEnabled` = ไม่ปิดตัวเองเมื่อไม่มีคนใช้ ข้อความ LINE จะไม่รอนาน
- `disallowOverlappingRotation` = ตอน IIS รีไซเคิล จะไม่มีโปรแกรมสองตัวเขียนฐานข้อมูลพร้อมกัน
- ผูกเว็บไว้ที่ `127.0.0.1:3000` เหมือนเดิม เข้าจากนอกเครื่องไม่ได้ จึงใช้ Cloudflare Tunnel ในข้อ 4 ได้โดยไม่ต้องแก้อะไร
  ถ้าจะให้เครื่องอื่นในออฟฟิศเข้าตรงๆ ให้เปลี่ยนเป็น `-IPAddress *` แล้วเปิดพอร์ตใน Windows Firewall
- เมื่อรันใต้ IIS ค่า `PORT` ใน appsettings.json จะไม่ถูกใช้ พอร์ตกำหนดที่ IIS (Bindings) แทน ส่วน `DATA_DIR` ยังใช้ได้ตามปกติ

**4. ให้สิทธิ์เขียนโฟลเดอร์ข้อมูล**

IIS รันโปรแกรมด้วยบัญชี `IIS AppPool\AP4` ซึ่งต้องเขียนไฟล์ฐานข้อมูลและรูปมิเตอร์ได้:

```powershell
icacls C:\ap4\data /grant "IIS AppPool\AP4:(OI)(CI)M"
```

ถ้าตั้ง `DATA_DIR` ไว้ที่อื่น ให้เปลี่ยน `C:\ap4\data` เป็นโฟลเดอร์นั้น

**5. ตรวจว่าทำงานแล้ว**

```powershell
(Invoke-WebRequest http://localhost:3000 -UseBasicParsing).StatusCode
```

ได้ `200` คือใช้ได้

**ถ้าขึ้น error 500.xx:**
1. เปิดไฟล์ `C:\ap4\web.config` แล้วแก้ `stdoutLogEnabled="false"` เป็น `"true"`
2. สร้างโฟลเดอร์ log และให้สิทธิ์เขียน:
   ```powershell
   New-Item -ItemType Directory -Force C:\ap4\logs; icacls C:\ap4\logs /grant "IIS AppPool\AP4:(OI)(CI)M"
   ```
3. เปิดเว็บอีกครั้ง แล้วดูข้อความใน `C:\ap4\logs`
4. แก้เสร็จแล้วให้ปิด log กลับเป็น `false`

ข้อผิดพลาดที่พบบ่อย:
- **500.19 หรือ HTTP Error 500.0 (ไม่รู้จัก AspNetCoreModuleV2):** ยังไม่ได้ติดตั้ง Hosting Bundle หรือยังไม่ได้ `iisreset`
- **500.30 (เปิดโปรแกรมไม่ขึ้น):** ส่วนมากเกิดจากสิทธิ์โฟลเดอร์ data ในขั้นที่ 4 ให้ดู log
- **500.30 หลังเปลี่ยนมาใช้ SQL Server:** ยังไม่มี `sqlserver.json` รหัสผ่านผิด หรือยังไม่ได้ย้ายข้อมูลเดิม ข้อความอยู่ใน Event Viewer (ดู [SQLSERVER.md](SQLSERVER.md))
- **อัปโหลดรูปไม่ได้:** สิทธิ์โฟลเดอร์ data ไม่พอ ให้ทำขั้นที่ 4

**อัปเดตเวอร์ชันใหม่เมื่อใช้ IIS**
1. หยุดเว็บ: `Stop-WebAppPool AP4`
2. คัดลอกไฟล์ใน `publish` ทับของเดิม **ยกเว้นโฟลเดอร์ `data`, ไฟล์ `appsettings.json` และ `web.config`** (ถ้าเคยแก้ไว้)
3. เปิดเว็บ: `Start-WebAppPool AP4`

**คำสั่งที่ใช้บ่อย:**
- รีสตาร์ท: `Restart-WebAppPool AP4`
- ดูสถานะ: `Get-WebAppPoolState AP4`
- ดูข้อผิดพลาด: Event Viewer › Windows Logs › Application (แหล่งที่มา IIS AspNetCore Module V2)

## 4. เปิดให้เข้าจากภายนอก

**อย่าเปิดพอร์ต 3000 ตรงๆ บน VPS** เพราะเป็น http ธรรมดา รหัสผ่านจะวิ่งผ่านอินเทอร์เน็ตโดยไม่เข้ารหัส ให้ใช้ Cloudflare Tunnel ซึ่งได้ https และไม่ต้องเปิดพอร์ต

1. ดาวน์โหลด cloudflared (บน Windows Server ไม่มี winget):

   ```powershell
   [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; New-Item -ItemType Directory -Force C:\cloudflared; Invoke-WebRequest https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe -OutFile C:\cloudflared\cloudflared.exe
   ```

2. ทำตามหัวข้อ "ใช้จริง" ใน [LINE.md](LINE.md) โดยใช้ `C:\cloudflared\cloudflared.exe` แทนคำสั่ง `cloudflared`
3. ถ้าจะให้พนักงานเข้าใช้ทั้งระบบจากนอกออฟฟิศ:
   - ให้ใช้ `service: http://localhost:3000` สำหรับทั้งโดเมน
   - เปิด Cloudflare Access เพื่อกำหนดว่าอีเมลไหนเข้าได้

## 5. อัปเดตเวอร์ชันใหม่

1. สร้างชุดติดตั้งใหม่ตามข้อ 1
2. `sc.exe stop AP4` (ถ้าใช้ IIS ดูหัวข้อ "อัปเดตเวอร์ชันใหม่เมื่อใช้ IIS" ในข้อ 3ข)
3. คัดลอกไฟล์ใน `publish` ทับของเดิมใน `C:\ap4` **ยกเว้นโฟลเดอร์ `data` และไฟล์ `appsettings.json`**
4. `sc.exe start AP4`

ระบบอัปเกรดโครงสร้างฐานข้อมูลให้เองตอนเริ่มทำงาน

## 6. นำเข้าข้อมูลรถเช่าจาก Excel

```powershell
C:\ap4\Ap4.Server.exe import-rental "C:\path\ลูกค้ารถเช่า ประจำ 2026.xlsx"
```

ใส่ `--force` เพื่อลบข้อมูลปีนั้นแล้วนำเข้าใหม่ ควรหยุด service ก่อนนำเข้า

## 7. ตั้งค่าอื่นๆ (ตัวแปรสภาพแวดล้อม หรือใน appsettings.json)

| ชื่อ | ความหมาย |
|---|---|
| `PORT` | พอร์ตที่เปิดรับ (ค่าเริ่มต้น 3000) |
| `ConnectionStrings:Ap4` | การเชื่อมต่อ SQL Server ใช้แทน `sqlserver.json` |
| `DATA_DIR` | โฟลเดอร์รูปและ `sqlserver.json` (ค่าเริ่มต้น `data` ข้างโปรแกรม) |
| `HTTPS_REDIRECT` | `true` = พา http ไป https (ตั้งให้โดย setup-iis.ps1 เมื่อมี https · อย่าเปิดถ้าใช้ Cloudflare Tunnel หรือเปิดผ่าน http://localhost) |
| `HTTPS_PORT` | พอร์ต https ที่ใช้ตอนพาไป (ค่าเริ่มต้น 443) |
| `ANTHROPIC_API_KEY` | ใช้แทนการใส่ API key ในหน้า AI อ่านรูป |

## พัฒนาบนเครื่องตัวเอง

```powershell
dotnet run --project D:\Company\ap4\dotnet\Ap4.Server
```

เมื่อรันจากโฟลเดอร์โปรเจกต์ โปรแกรมจะใช้หน้าเว็บจาก `core/public` และ `modules/*/public` ในโปรเจกต์โดยตรง แก้ไฟล์หน้าเว็บแล้วกดรีเฟรชได้เลย ไม่ต้อง build ใหม่ ส่วนข้อมูลใช้โฟลเดอร์ `data` ของโปรเจกต์
