<#
  ติดตั้ง/อัปเดตระบบ AP4 บน IIS (Windows Server 2022) — ดู docs/DEPLOY.md หัวข้อ 3ข

  วิธีใช้ (บน VPS, PowerShell แบบ Run as Administrator):
    1. คัดลอกโฟลเดอร์ publish และไฟล์นี้ไปไว้ที่ VPS เช่น C:\deploy\publish และ C:\deploy\setup-iis.ps1
    2. (ครั้งแรก ถ้ามีข้อมูลเดิม) คัดลอกโฟลเดอร์ data ไปไว้ที่ C:\ap4\data
    3. รัน:  powershell -ExecutionPolicy Bypass -File C:\deploy\setup-iis.ps1

  รันซ้ำได้ทุกครั้งที่อัปเดตเวอร์ชันใหม่: สคริปต์จะหยุดเว็บ คัดลอกไฟล์ใหม่ทับ (ไม่แตะ data, appsettings.json, web.config) แล้วเปิดเว็บใหม่

  ตัวเลือก:
    -Source     โฟลเดอร์ publish (ค่าเริ่มต้น: โฟลเดอร์ publish ข้างสคริปต์ หรือโฟลเดอร์ของสคริปต์เองถ้ามี Ap4.Server.exe)
    -AppDir     ที่ติดตั้งโปรแกรม (ค่าเริ่มต้น C:\ap4)
    -DataDir    ที่เก็บฐานข้อมูล (ค่าเริ่มต้น <AppDir>\data)
    -Port       พอร์ต http (ค่าเริ่มต้น 80)
    -AllowFrom  จำกัด IP ที่เข้าได้ใน Windows Firewall เช่น "203.0.113.10,198.51.100.0/24" (ค่าเริ่มต้น: ทุก IP)

  https (เปิดเป็นค่าเริ่มต้น; http จะถูกพาไป https อัตโนมัติ):
    ใช้ IP อย่างเดียว → สร้างใบรับรองเอง (self-signed) เข้ารหัสได้ แต่เบราว์เซอร์จะเตือนจนกว่าจะติดตั้งใบรับรองในเครื่องผู้ใช้
      -PublicIp   IP สาธารณะของ VPS (ใส่ด้วยถ้า IP นี้ไม่อยู่บนการ์ดเครือข่ายของ VPS เช่นอยู่หลัง NAT)
    มีโดเมนแล้ว → ขอใบรับรองจริงฟรีจาก Let's Encrypt ด้วย win-acme และต่ออายุอัตโนมัติ (จำเป็นสำหรับ LINE webhook)
      -Domain "ap4.example.com,www.ap4.example.com" -Email you@example.com -AcceptLetsEncryptTerms
      (ใส่ได้หลายชื่อ คั่นด้วยจุลภาค — ใส่ทุกชื่อที่จะพิมพ์เปิดเว็บ ทั้งแบบมีและไม่มี www)
      (โดเมนต้องชี้มาที่ VPS และพอร์ต 80 ต้องเข้าได้จากอินเทอร์เน็ต; ใส่ -AcceptLetsEncryptTerms = ยอมรับข้อตกลงของ Let's Encrypt)
    -HttpsPort  พอร์ต https (ค่าเริ่มต้น 443)
    -NoHttps    ไม่ตั้ง https (http อย่างเดียว)
#>
[CmdletBinding()]
param(
  [string]$Source = '',
  [string]$AppDir = 'C:\ap4',
  [string]$DataDir = '',
  [int]$Port = 80,
  [string]$AllowFrom = '',
  [string]$SiteName = 'AP4',
  [int]$HttpsPort = 443,
  [string]$PublicIp = '',
  [string]$Domain = '',
  [string]$Email = '',
  [switch]$AcceptLetsEncryptTerms,
  [switch]$NoHttps
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar on PS 5.1
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Step($n, $text) { Write-Host ""; Write-Host "[$n] $text" -ForegroundColor Cyan }
function Ok($text) { Write-Host "    OK  $text" -ForegroundColor Green }
function Info($text) { Write-Host "    $text" }
function Warn($text) { Write-Host "    !!  $text" -ForegroundColor Yellow }
function Fail($text) { Write-Host ""; Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

# status code without following redirects (http answers 301 -> https once https is on)
function Get-HttpStatus($url) {
  try {
    $rq = [Net.HttpWebRequest]::Create($url); $rq.AllowAutoRedirect = $false; $rq.Timeout = 10000
    $rs = $rq.GetResponse(); $c = [int]$rs.StatusCode; $rs.Close(); return $c
  } catch [Net.WebException] {
    if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode } else { return $null }
  }
}

function Set-AppSetting($name, $value) {
  $cfgPath = Join-Path $AppDir 'appsettings.json'
  $cfg = if (Test-Path $cfgPath) { Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json } else { New-Object psobject }
  $cfg | Add-Member -NotePropertyName $name -NotePropertyValue $value -Force
  [IO.File]::WriteAllText($cfgPath, ($cfg | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding $false))
}

# ---------- 0. checks ----------
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { Fail 'ต้องเปิด PowerShell แบบ Run as Administrator' }
if (-not (Get-Command Install-WindowsFeature -ErrorAction SilentlyContinue)) { Fail 'สคริปต์นี้สำหรับ Windows Server (ไม่มีคำสั่ง Install-WindowsFeature)' }
if ($Domain -and -not $AcceptLetsEncryptTerms) { Fail 'การขอใบรับรอง Let''s Encrypt ต้องยอมรับข้อตกลง: อ่านที่ https://letsencrypt.org/repository/ แล้วเพิ่ม -AcceptLetsEncryptTerms' }
if ($Domain -and -not $Email) { Fail 'ใส่อีเมลสำหรับแจ้งเตือนใบรับรองหมดอายุด้วย -Email' }

$domains = @($Domain -split '\s*,\s*' | Where-Object { $_ } | ForEach-Object { $_.ToLower() } | Select-Object -Unique)
$AppDir = [IO.Path]::GetFullPath($AppDir)
if (-not $DataDir) { $DataDir = Join-Path $AppDir 'data' }
$DataDir = [IO.Path]::GetFullPath($DataDir)

if (-not $Source) {
  if (Test-Path (Join-Path $PSScriptRoot 'Ap4.Server.exe')) { $Source = $PSScriptRoot }
  elseif (Test-Path (Join-Path $PSScriptRoot 'publish\Ap4.Server.exe')) { $Source = Join-Path $PSScriptRoot 'publish' }
}
if ($Source) {
  $Source = [IO.Path]::GetFullPath($Source)
  if (-not (Test-Path (Join-Path $Source 'Ap4.Server.exe'))) { Fail "ไม่พบ Ap4.Server.exe ใน $Source (ต้องเป็นโฟลเดอร์ publish)" }
  if ($Source -eq $AppDir) { $Source = '' }   # already in place
} elseif (-not (Test-Path (Join-Path $AppDir 'Ap4.Server.exe'))) {
  Fail 'ไม่พบโฟลเดอร์ publish: วาง publish ไว้ข้างสคริปต์ หรือระบุ -Source C:\path\to\publish'
}

Write-Host 'AP4 -> IIS' -ForegroundColor White
Info "ติดตั้งที่   $AppDir"
Info "ข้อมูลที่    $DataDir"
Info "ไฟล์ใหม่จาก $(if ($Source) { $Source } else { "(ใช้ไฟล์ที่อยู่ใน $AppDir แล้ว)" })"
Info "http $Port$(if (-not $NoHttps) { " · https $HttpsPort ($(if ($Domain) { "Let's Encrypt: $Domain" } else { 'ใบรับรองสร้างเอง' }))" })"

# ---------- 1. IIS ----------
Step 1 'เปิดใช้ IIS'
$features = 'Web-Server', 'Web-Mgmt-Console', 'Web-AppInit'   # AppInit: keeps the site running (AlwaysRunning + preload)
$missing = @($features | Where-Object { -not (Get-WindowsFeature $_).Installed })
if ($missing.Count) {
  $r = Install-WindowsFeature $missing -IncludeManagementTools
  if (-not $r.Success) { Fail "ติดตั้ง IIS ไม่สำเร็จ: $($r.ExitCode)" }
  Ok "ติดตั้ง $($missing -join ', ') แล้ว"
  if ("$($r.RestartNeeded)" -eq 'Yes') { Warn 'Windows แจ้งว่าต้องรีสตาร์ทเครื่อง — รีสตาร์ทแล้วรันสคริปต์นี้อีกครั้ง'; exit 0 }
} else { Ok 'IIS พร้อมแล้ว' }
Import-Module WebAdministration

# ---------- 2. ASP.NET Core Hosting Bundle ----------
Step 2 'ASP.NET Core Hosting Bundle (.NET 10)'
$ancm = Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
$hasNet10 = $false
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (Test-Path $dotnet) { $hasNet10 = [bool](& $dotnet --list-runtimes 2>$null | Select-String '^Microsoft\.AspNetCore\.App 10\.') }
if ((Test-Path $ancm) -and $hasNet10) { Ok 'ติดตั้งไว้แล้ว' }
else {
  Info 'ดาวน์โหลดจาก Microsoft…'
  $meta = Invoke-RestMethod 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json'
  $rel = $meta.releases | Where-Object { $_.'aspnetcore-runtime' } | Select-Object -First 1
  $file = $rel.'aspnetcore-runtime'.files | Where-Object { $_.name -eq 'dotnet-hosting-win.exe' } | Select-Object -First 1
  if (-not $file) { Fail 'หาไฟล์ Hosting Bundle ไม่เจอ — ดาวน์โหลดเองจาก https://dotnet.microsoft.com/download/dotnet/10.0 (Hosting Bundle) ติดตั้ง แล้วรันสคริปต์อีกครั้ง' }
  $exe = Join-Path $env:TEMP 'dotnet-hosting-win.exe'
  Invoke-WebRequest $file.url -OutFile $exe -UseBasicParsing
  if ((Get-FileHash $exe -Algorithm SHA512).Hash -ne $file.hash.ToUpper()) { Remove-Item $exe; Fail 'ไฟล์ที่ดาวน์โหลดไม่ตรงกับ hash ของ Microsoft — ยกเลิกการติดตั้ง' }
  Info "ติดตั้ง ASP.NET Core $($rel.'aspnetcore-runtime'.version) Hosting Bundle…"
  $p = Start-Process $exe -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
  Remove-Item $exe -ErrorAction SilentlyContinue
  if ($p.ExitCode -notin 0, 3010) { Fail "ติดตั้ง Hosting Bundle ไม่สำเร็จ (exit $($p.ExitCode))" }
  Ok 'ติดตั้งแล้ว'
  & iisreset /restart | Out-Null
  Ok 'รีสตาร์ท IIS แล้ว'
}

# ---------- 3. old Windows service (cannot run together with IIS: same database) ----------
Step 3 'ตรวจ Windows service AP4 เดิม'
$svc = Get-Service AP4 -ErrorAction SilentlyContinue
if ($svc) {
  if ($svc.Status -ne 'Stopped') { Stop-Service AP4 -Force }
  & sc.exe delete AP4 | Out-Null
  Ok 'หยุดและลบ service AP4 เดิมแล้ว (ใช้ IIS แทน)'
} else { Ok 'ไม่มี' }

# ---------- 4. files ----------
Step 4 'ฐานข้อมูล SQL Server และคัดลอกโปรแกรม'
# login of the SQL Server: ConnectionStrings:Ap4 in appsettings.json, or <data>\sqlserver.json (typed in by the administrator, never by
# this script). Checked before the web site is stopped, so a missing password does not take it down.
New-Item -ItemType Directory -Force $DataDir | Out-Null
$sqlFile = Join-Path $DataDir 'sqlserver.json'
$appJson = Join-Path $AppDir 'appsettings.json'
$sqlConn = ''
if (Test-Path $appJson) { $sqlConn = "$((Get-Content $appJson -Raw -Encoding UTF8 | ConvertFrom-Json).ConnectionStrings.Ap4)" }
if (-not $sqlConn) {
  if (-not (Test-Path $sqlFile)) {
    $blank = [ordered]@{ server = 'localhost'; database = 'AP4'; user = ''; password = ''; trust_certificate = $true }
    [IO.File]::WriteAllText($sqlFile, ($blank | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
  }
  # only administrators may read the password (the web site gets its right in step 6)
  & icacls $sqlFile /inheritance:r /grant '*S-1-5-32-544:F' '*S-1-5-18:F' /Q | Out-Null
  try { $sql = Get-Content $sqlFile -Raw -Encoding UTF8 | ConvertFrom-Json } catch { Fail "$sqlFile เขียนรูปแบบไม่ถูกต้อง (ถ้ารหัสผ่านมี \ ให้พิมพ์เป็น \\)" }
  if (-not $sql.user -or -not $sql.password) {
    Fail "ยังไม่ได้กรอก user และ password ของ SQL Server — เปิด $sqlFile ด้วย Notepad (Run as Administrator) กรอก บันทึก แล้วรันสคริปต์นี้อีกครั้ง (เว็บเดิมยังเปิดอยู่ตามปกติ)"
  }
}
$poolExists = Test-Path "IIS:\AppPools\$SiteName"
if ($poolExists -and (Get-WebAppPoolState $SiteName).Value -ne 'Stopped') {
  Stop-WebAppPool $SiteName
  $deadline = (Get-Date).AddSeconds(30)
  while ((Get-WebAppPoolState $SiteName).Value -ne 'Stopped' -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
  Ok 'หยุดเว็บชั่วคราวแล้ว'
}
# former SQLite files: move them with the new program before the old one is replaced; when it fails the old version starts again
if ((Test-Path (Join-Path $DataDir 'core.db')) -and -not (Test-Path (Join-Path $DataDir 'sqlserver-moved.json'))) {
  Info 'ย้ายข้อมูลเดิม (SQLite) เข้า SQL Server…'
  $env:DATA_DIR = $DataDir
  if ($sqlConn) { $env:ConnectionStrings__Ap4 = $sqlConn }
  & (Join-Path $(if ($Source) { $Source } else { $AppDir }) 'Ap4.Server.exe') migrate-sqlite
  $moved = $LASTEXITCODE
  Remove-Item Env:DATA_DIR, Env:ConnectionStrings__Ap4 -ErrorAction SilentlyContinue
  if ($moved -ne 0) {
    if ($poolExists -and $Source) { Start-WebAppPool $SiteName }
    Fail 'ย้ายข้อมูลไม่สำเร็จ (เหตุผลอยู่บรรทัดบน) ข้อมูลเดิมไม่ถูกแก้ และโปรแกรมรุ่นเดิมยังอยู่ — แก้ปัญหาแล้วรันสคริปต์นี้อีกครั้ง'
  }
  Ok 'ย้ายข้อมูลแล้ว ไฟล์ .db เดิมยังอยู่ครบ'
}
New-Item -ItemType Directory -Force $AppDir | Out-Null
if ($Source) {
  # keep the server's own data and settings when updating
  $keep = @('appsettings.json', 'web.config' | Where-Object { Test-Path (Join-Path $AppDir $_) })
  $rc = @($Source, $AppDir, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', '/R:3', '/W:2', '/XD', (Join-Path $Source 'data'), (Join-Path $Source 'logs'))
  if ($keep.Count) { $rc += '/XF'; $rc += $keep }
  & robocopy @rc | Out-Null
  if ($LASTEXITCODE -ge 8) { Fail "คัดลอกไฟล์ไม่สำเร็จ (robocopy $LASTEXITCODE) — มีโปรแกรมเปิดไฟล์ใน $AppDir ค้างอยู่หรือไม่" }
  Ok "คัดลอกจาก $Source แล้ว$(if ($keep.Count) { ' (คงไฟล์เดิม: ' + ($keep -join ', ') + ')' })"
} else { Ok 'ใช้ไฟล์ที่มีอยู่แล้ว' }
if (-not (Test-Path (Join-Path $AppDir 'web.config'))) { Fail "ไม่พบ $AppDir\web.config — สร้างชุดติดตั้งด้วย dotnet publish ตาม DEPLOY.md ข้อ 1" }
if ($DataDir -ne (Join-Path $AppDir 'data')) { Set-AppSetting 'DATA_DIR' $DataDir; Ok "ตั้ง DATA_DIR = $DataDir ใน appsettings.json" }

# ---------- 5. folders ----------
Step 5 'โฟลเดอร์ข้อมูล'
New-Item -ItemType Directory -Force $DataDir | Out-Null
$logs = Join-Path $AppDir 'logs'
New-Item -ItemType Directory -Force $logs | Out-Null
Ok "โฟลเดอร์ $DataDir พร้อมแล้ว"

# ---------- 6. app pool + site ----------
Step 6 "Application Pool และเว็บไซต์ '$SiteName'"
if (-not $poolExists) { New-WebAppPool $SiteName | Out-Null; Ok 'สร้าง Application Pool แล้ว' }
$pool = "IIS:\AppPools\$SiteName"
Set-ItemProperty $pool -Name managedRuntimeVersion -Value ''                    # No Managed Code
Set-ItemProperty $pool -Name startMode -Value AlwaysRunning
Set-ItemProperty $pool -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
Set-ItemProperty $pool -Name recycling.disallowOverlappingRotation -Value $true  # never two copies polling GPS / LINE at once
Set-ItemProperty $pool -Name recycling.periodicRestart.time -Value ([TimeSpan]::Zero)

# grant after the pool exists, so the "IIS AppPool\AP4" account resolves
foreach ($d in $DataDir, $logs) { & icacls $d /grant "IIS AppPool\${SiteName}:(OI)(CI)M" /T /Q | Out-Null }
Ok "ให้สิทธิ์เขียน $DataDir และ $logs แก่ IIS AppPool\$SiteName แล้ว"

# another site already on our ports (usually "Default Web Site" on 80)
$ourPorts = @($Port) + $(if ($NoHttps) { @() } else { @($HttpsPort) })
foreach ($s in Get-Website | Where-Object { $_.Name -ne $SiteName }) {
  $clash = $s.bindings.Collection | Where-Object { $b = $_.bindingInformation; $ourPorts | Where-Object { $b -match (':' + $_ + ':') } }
  if ($clash) {
    if ($s.Name -eq 'Default Web Site') {
      if ($s.State -ne 'Stopped') { Stop-Website 'Default Web Site' }
      Set-ItemProperty 'IIS:\Sites\Default Web Site' -Name serverAutoStart -Value $false
      Ok "ปิด 'Default Web Site' (ใช้พอร์ตเดียวกัน) แล้ว — ไม่ได้ลบ"
    } else { Fail "เว็บไซต์ '$($s.Name)' ใช้พอร์ต $($ourPorts -join '/') อยู่ — เลือกพอร์ตอื่นด้วย -Port / -HttpsPort หรือปิดเว็บนั้นก่อน" }
  }
}

if (-not (Test-Path "IIS:\Sites\$SiteName")) {
  New-Website $SiteName -PhysicalPath $AppDir -ApplicationPool $SiteName -Port $Port -IPAddress '*' | Out-Null
  Ok "สร้างเว็บไซต์แล้ว (http *:$Port)"
} else {
  Set-ItemProperty "IIS:\Sites\$SiteName" -Name physicalPath -Value $AppDir
  Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationPool -Value $SiteName
  Get-WebBinding -Name $SiteName -Protocol http | Remove-WebBinding
  New-WebBinding -Name $SiteName -Protocol http -Port $Port -IPAddress '*'
  Ok "อัปเดตเว็บไซต์แล้ว (http *:$Port)"
}
Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationDefaults.preloadEnabled -Value $true
Set-ItemProperty "IIS:\Sites\$SiteName" -Name serverAutoStart -Value $true
$siteId = (Get-Website $SiteName).id
$ips = @(Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } | Select-Object -ExpandProperty IPAddress)

# ---------- 7. https ----------
$httpsReady = $false
if ($NoHttps) {
  Step 7 'https: ข้าม (-NoHttps)'
  Get-WebBinding -Name $SiteName -Protocol https -ErrorAction SilentlyContinue | Remove-WebBinding
} elseif ($Domain) {
  # ---- real certificate from Let's Encrypt via win-acme (it renews itself with a scheduled task) ----
  Step 7 "https: ใบรับรอง Let's Encrypt สำหรับ $($domains -join ', ')"
  foreach ($dn in $domains) {
    try { $dns = @(Resolve-DnsName $dn -Type A -ErrorAction Stop | Where-Object { $_.IPAddress } | ForEach-Object { $_.IPAddress }) } catch { $dns = @() }
    if (-not $dns.Count) { Fail "โดเมน $dn ยังไม่ชี้มาที่ไหน — ตั้ง DNS record A ให้ชี้ไปที่ IP ของ VPS ก่อน แล้วรอให้ DNS อัปเดต" }
    Info "$dn ชี้ไปที่ $($dns -join ', ') (ต้องเป็น IP สาธารณะของ VPS นี้)"
  }
  $wacsDir = 'C:\win-acme'
  $wacs = Join-Path $wacsDir 'wacs.exe'
  if (-not (Test-Path $wacs)) {
    Info 'ดาวน์โหลด win-acme จาก GitHub (github.com/win-acme/win-acme)…'
    $relW = Invoke-RestMethod 'https://api.github.com/repos/win-acme/win-acme/releases/latest' -Headers @{ 'User-Agent' = 'ap4-setup' }
    $asset = $relW.assets | Where-Object { $_.name -match '^win-acme\.v[\d.]+\.x64\.(trimmed|pluggable)\.zip$' } | Select-Object -First 1
    if (-not $asset) { Fail 'หาไฟล์ win-acme ไม่เจอ — ดาวน์โหลดเองจาก https://www.win-acme.com แตกไฟล์ไว้ที่ C:\win-acme แล้วรันใหม่' }
    $zip = Join-Path $env:TEMP $asset.name
    Invoke-WebRequest $asset.browser_download_url -OutFile $zip -UseBasicParsing
    if ("$($asset.digest)" -match '^sha256:([0-9a-f]+)') {
      if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $Matches[1].ToUpper()) { Remove-Item $zip; Fail 'ไฟล์ win-acme ไม่ตรงกับ hash ของ GitHub — ยกเลิก' }
    }
    New-Item -ItemType Directory -Force $wacsDir | Out-Null
    Expand-Archive $zip $wacsDir -Force
    Remove-Item $zip
    Ok "ติดตั้ง win-acme $($relW.tag_name) ที่ $wacsDir"
  }
  # drop a self-signed binding from an earlier IP-only setup; win-acme adds its own https binding
  Get-WebBinding -Name $SiteName -Protocol https -ErrorAction SilentlyContinue | Remove-WebBinding
  Info 'ขอใบรับรองจาก Let''s Encrypt (ตรวจโดเมนผ่านพอร์ต 80)…'
  & $wacs --baseuri 'https://acme-v02.api.letsencrypt.org/' --source manual --host ($domains -join ',') --validationmode http-01 --validation selfhosting `
          --installation iis --installationsiteid $siteId --sslport $HttpsPort --store certificatestore `
          --emailaddress $Email --accepttos --closeonfinish
  # the newest CA-issued (not self-signed) certificate that covers every domain
  $leCert = Get-ChildItem Cert:\LocalMachine\WebHosting, Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
    Where-Object { $_.Issuer -ne $_.Subject -and $_.NotAfter -gt (Get-Date) } |
    Where-Object { $c = $_; -not ($domains | Where-Object { $c.DnsNameList.Unicode -notcontains $_ }) } |
    Sort-Object NotAfter -Descending | Select-Object -First 1
  if ($LASTEXITCODE -ne 0 -or -not $leCert) {
    Fail "ขอใบรับรองไม่สำเร็จ — ตรวจว่า $($domains -join ', ') ชี้มาที่ VPS นี้ และพอร์ต 80 เปิดใน firewall ของผู้ให้บริการ VPS แล้ว (log ใน C:\ProgramData\win-acme)"
  }
  Ok 'ติดตั้งใบรับรองแล้ว (win-acme ต่ออายุให้อัตโนมัติผ่าน Task Scheduler)'
  # win-acme may put the bindings on another site (seen: "Default Web Site"); make sure they are on ours
  foreach ($dn in $domains) {
    foreach ($b in @(Get-WebBinding -Protocol https -HostHeader $dn)) {
      $owner = if ("$($b.ItemXPath)" -match "@name='([^']+)'") { $Matches[1] } else { '?' }
      if ($owner -ne $SiteName) { $b | Remove-WebBinding; Ok "ย้ายการผูก https ของ $dn ออกจากเว็บ '$owner'" }
    }
    if (-not (Get-WebBinding -Name $SiteName -Protocol https -HostHeader $dn)) {
      New-WebBinding -Name $SiteName -Protocol https -Port $HttpsPort -IPAddress '*' -HostHeader $dn -SslFlags 1
      Ok "ผูก https ของ $dn กับเว็บ '$SiteName' แล้ว"
    }
  }
  # point every domain at that certificate in http.sys (whatever was registered before)
  $leStore = Split-Path $leCert.PSParentPath -Leaf
  foreach ($dn in $domains) {
    & netsh http delete sslcert "hostnameport=$($dn):$HttpsPort" 2>$null | Out-Null
    (Get-WebBinding -Name $SiteName -Protocol https -HostHeader $dn).AddSslCertificate($leCert.Thumbprint, $leStore)
  }
  Ok "ใช้ใบรับรอง $($leCert.Subject) ออกโดย $(($leCert.Issuer -split ',')[0]) หมดอายุ $($leCert.NotAfter.ToString('yyyy-MM-dd'))"
  # an https binding without a host name registers a certificate on 0.0.0.0:<port> in http.sys, which is served
  # instead of the per-domain (SNI) certificate; with a domain every request has a host name, so drop those
  foreach ($b in @(Get-WebBinding -Protocol https)) {
    $hostPart = ("$($b.bindingInformation)" -split ':')[-1]
    $portPart = ("$($b.bindingInformation)" -split ':')[1]
    if (-not $hostPart -and $portPart -eq "$HttpsPort") {
      $owner = if ("$($b.ItemXPath)" -match "@name='([^']+)'") { $Matches[1] } else { '?' }
      if ($owner -eq $SiteName -or $owner -eq 'Default Web Site') {
        $b | Remove-WebBinding
        Ok "ลบการผูก https แบบไม่ระบุชื่อโดเมนของเว็บ '$owner' แล้ว"
      } else { Warn "เว็บ '$owner' ผูก https *:$HttpsPort แบบไม่ระบุชื่อโดเมน ซึ่งจะแย่งใบรับรองของ AP4 — แก้ใน IIS Manager" }
    }
  }
  $wild = @(& netsh http show sslcert "ipport=0.0.0.0:$HttpsPort" 2>$null) -match 'Certificate Hash'
  $blankLeft = @(Get-WebBinding -Protocol https | Where-Object { -not ("$($_.bindingInformation)" -split ':')[-1] -and ("$($_.bindingInformation)" -split ':')[1] -eq "$HttpsPort" })
  if ($wild -and -not $blankLeft.Count) {
    & netsh http delete sslcert "ipport=0.0.0.0:$HttpsPort" | Out-Null
    Ok "ลบใบรับรองเดิมที่ผูกกับ 0.0.0.0:$HttpsPort แล้ว (ใช้ใบของโดเมนแทน)"
  }
  $httpsReady = $true
} else {
  # ---- IP only: self-signed certificate (encrypted, but browsers warn until it is trusted) ----
  Step 7 'https: ใบรับรองสร้างเอง (self-signed) สำหรับ IP'
  $names = @(@($ips) + @($PublicIp) | Where-Object { $_ } | Select-Object -Unique)
  # reuse an earlier certificate when it is not about to expire and covers the same addresses
  $cert = Get-ChildItem Cert:\LocalMachine\My |
    Where-Object { $_.FriendlyName -eq 'AP4 self-signed' -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
    Where-Object {
      $sanText = ($_.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.17' } | ForEach-Object { $_.Format($false) }) -join ','
      -not ($names | Where-Object { $sanText -notmatch [regex]::Escape($_) })
    } | Sort-Object NotAfter -Descending | Select-Object -First 1
  if (-not $cert) {
    $san = (@($names | ForEach-Object { "IPAddress=$_" }) + "DNS=$env:COMPUTERNAME") -join '&'
    $cn = if ($PublicIp) { $PublicIp } else { $names[0] }
    $cert = New-SelfSignedCertificate -Subject "CN=$cn" -FriendlyName 'AP4 self-signed' `
      -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(5) -KeyAlgorithm RSA -KeyLength 2048 `
      -KeyExportPolicy NonExportable -TextExtension @("2.5.29.17={text}$san", '2.5.29.37={text}1.3.6.1.5.5.7.3.1')
    Ok "สร้างใบรับรองสำหรับ $($names -join ', ') (อายุ 5 ปี)"
  } else { Ok "ใช้ใบรับรองเดิม (หมดอายุ $($cert.NotAfter.ToString('yyyy-MM-dd')))" }
  Get-WebBinding -Name $SiteName -Protocol https -ErrorAction SilentlyContinue | Remove-WebBinding
  New-WebBinding -Name $SiteName -Protocol https -Port $HttpsPort -IPAddress '*'
  (Get-WebBinding -Name $SiteName -Protocol https).AddSslCertificate($cert.Thumbprint, 'My')
  $cer = Join-Path $AppDir 'ap4-certificate.cer'
  Export-Certificate -Cert $cert -FilePath $cer | Out-Null
  Ok "ผูก https *:$HttpsPort แล้ว · ไฟล์ใบรับรองสำหรับติดตั้งในเครื่องผู้ใช้: $cer"
  $httpsReady = $true
}
# other certificates registered on the https port in http.sys win over ours for some or all requests
if ($httpsReady) {
  $ourHashes = @(Get-WebBinding -Name $SiteName -Protocol https | ForEach-Object { "$($_.certificateHash)".ToLower() } | Where-Object { $_ })
  if ($Domain -and $leCert) { $ourHashes = @($leCert.Thumbprint.ToLower()) }
  $entries = @(); $cur = $null
  foreach ($line in (& netsh http show sslcert)) {
    if ($line -match '^\s*(IP:port|Hostname:port|Central Certificate Store)\s*:\s*(\S+)') { $cur = [pscustomobject]@{ Key = $Matches[2]; Hash = '' }; $entries += $cur }
    elseif ($cur -and $line -match '^\s*Certificate Hash\s*:\s*(\S+)') { $cur.Hash = $Matches[1].ToLower() }
  }
  $others = @($entries | Where-Object { $_.Key -match (':' + $HttpsPort + '$') -and $_.Hash -and $ourHashes -notcontains $_.Hash })
  foreach ($o in $others) {
    $c = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Thumbprint.ToLower() -eq $o.Hash } | Select-Object -First 1
    Warn "พอร์ต $HttpsPort มีใบรับรองอื่นผูกอยู่: $($o.Key) → $(if ($c) { $c.Subject } else { $o.Hash })"
    if ($o.Key -notmatch '^0\.0\.0\.0:' -or -not $Domain) {
      Warn "  ใบนี้อาจถูกส่งแทนใบของ AP4 — ถ้าไม่ได้ใช้ ลบได้ด้วย: netsh http delete sslcert $(if ($o.Key -match '^[\d.]+:\d+$') { 'ipport' } else { 'hostnameport' })=$($o.Key)"
    }
  }
}

# the app sends http to https when HTTPS_REDIRECT is true (see Program.cs)
Set-AppSetting 'HTTPS_REDIRECT' $(if ($httpsReady) { 'true' } else { 'false' })
Set-AppSetting 'HTTPS_PORT' "$HttpsPort"
if ($httpsReady) { Ok 'ตั้งให้ http เปลี่ยนไป https อัตโนมัติแล้ว' }

# ---------- 8. firewall ----------
Step 8 'Windows Firewall'
$remote = if ($AllowFrom) { @($AllowFrom -split '\s*,\s*') } else { @('Any') }
$openPorts = @($Port) + $(if ($httpsReady) { @($HttpsPort) } else { @() })
foreach ($pt in $openPorts) {
  Get-NetFirewallRule -DisplayName "AP4 TCP $pt", "AP4 HTTP $pt" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  # with Let's Encrypt, port 80 must stay open to everyone for validation and renewals
  $r = if ($Domain -and $pt -eq $Port) { @('Any') } else { $remote }
  New-NetFirewallRule -DisplayName "AP4 TCP $pt" -Direction Inbound -Protocol TCP -LocalPort $pt -Action Allow -RemoteAddress $r -Profile Any | Out-Null
  Ok "เปิดพอร์ต $pt ให้ $(if ($r[0] -eq 'Any') { 'ทุก IP' } else { $r -join ', ' })"
}

# ---------- 9. start + check ----------
Step 9 'เปิดเว็บและตรวจสอบ'
Start-WebAppPool $SiteName -ErrorAction SilentlyContinue
if ((Get-Website $SiteName).State -ne 'Started') { Start-Website $SiteName }
$ok = $false
for ($i = 0; $i -lt 15 -and -not $ok; $i++) {
  if ((Get-HttpStatus "http://localhost:$Port/login.html") -in 200, 301, 308) { $ok = $true } else { Start-Sleep -Seconds 2 }
}
if (-not $ok) {
  Warn 'เว็บยังไม่ตอบ — ดูสาเหตุได้ที่:'
  Warn '  1) Event Viewer › Windows Logs › Application (IIS AspNetCore Module V2)'
  Warn "  2) แก้ stdoutLogEnabled เป็น true ใน $AppDir\web.config แล้วดูไฟล์ใน $logs"
  exit 1
}
Ok 'http ตอบกลับแล้ว'
if ($httpsReady) {
  $names = if ($domains.Count) { $domains } else { @('localhost') }
  foreach ($dn in $names) {
    try {
      $script:tlsErr = $null
      $tcp = New-Object Net.Sockets.TcpClient('localhost', $HttpsPort)
      $ssl = New-Object Net.Security.SslStream($tcp.GetStream(), $false, ([Net.Security.RemoteCertificateValidationCallback] { param($a, $b, $c, $e) $script:tlsErr = $e; $true }))
      $ssl.AuthenticateAsClient($dn)
      $subj = $ssl.RemoteCertificate.Subject
      $ssl.Dispose(); $tcp.Close()
      if (-not $Domain) { Ok "https ตอบกลับแล้ว (ใบรับรอง $subj)" }
      elseif ("$script:tlsErr" -eq 'None') { Ok "https://$dn ใบรับรองถูกต้อง ($subj)" }
      else { Warn "https://$dn ได้ใบรับรอง $subj ซึ่งไม่ผ่าน ($script:tlsErr) — ดูคำเตือนเรื่องใบรับรองอื่นในขั้นที่ 7" }
    } catch { Warn "https ($dn) ยังไม่ตอบ: $($_.Exception.Message)" }
  }
}

Write-Host ''
Write-Host 'เสร็จแล้ว ✓' -ForegroundColor Green
$hostName = if ($domains.Count) { $domains[0] } elseif ($PublicIp) { $PublicIp } else { '<IP สาธารณะของ VPS>' }
Info "IP ของการ์ดเครือข่ายในเครื่องนี้: $($ips -join ', ')"
if ($httpsReady) {
  Info "เปิดจากเครื่องอื่น: https://$hostName$(if ($HttpsPort -ne 443) { ":$HttpsPort" })   (พิมพ์ http ก็จะพาไป https เอง)"
  Info "ถ้าเปิดจากข้างนอกไม่ได้ ให้เปิดพอร์ต $Port และ $HttpsPort ใน firewall ของผู้ให้บริการ VPS (Security group / Network rules) ด้วย"
  if ($Domain) {
    Info "LINE: ใส่ URL สาธารณะในหน้า LINE ของระบบเป็น https://$($domains[0]) (webhook คือ https://$($domains[0])/line/webhook)"
  } else {
    Warn 'ใบรับรองสร้างเอง: เบราว์เซอร์จะเตือนว่าการเชื่อมต่อไม่เป็นส่วนตัว — ข้อมูลเข้ารหัสแล้ว กด ขั้นสูง › ดำเนินการต่อ ได้'
    Warn "  ไม่ให้เตือน: คัดลอก $AppDir\ap4-certificate.cer ไปเครื่องผู้ใช้ ดับเบิลคลิก › Install Certificate › Local Machine › Trusted Root Certification Authorities"
    Warn '  LINE webhook ไม่รับใบรับรองสร้างเอง ต้องมีโดเมนแล้วรันสคริปต์ใหม่ด้วย -Domain'
  }
} else {
  Info "เปิดจากเครื่องอื่น: http://$hostName$(if ($Port -ne 80) { ":$Port" })"
  Warn 'http ธรรมดา: รหัสผ่านและข้อมูลไม่ได้เข้ารหัสระหว่างทาง'
}
