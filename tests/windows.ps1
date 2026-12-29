# Проверка на настоящей Windows (GitHub Actions): ставим выпущенную 0.5.1 с настройками ребёнка,
# обновляем её так же, как это делает сама 0.5.1, и проверяем экраны, данные и защиту от сбоев.
param([string]$NewExe)
$ErrorActionPreference = 'Stop'
$inst = 'C:\Program Files\SafeKids'; $exe = "$inst\SafeKids.exe"; $data = 'C:\ProgramData\SafeKids'
$shots = "$PWD\shots"; New-Item -ItemType Directory -Force $shots, $inst, "$data\private", "$data\public\books" | Out-Null
$script:failed = 0
function Check($what, $ok, $more = '') { if ($ok) { "  ok  $what" } else { $script:failed++; "FAIL  $what  $more" } }
function Wait-For([scriptblock]$b, [int]$sec = 40) { for ($i = 0; $i -lt $sec * 2; $i++) { try { if (& $b) { return $true } } catch {}; Start-Sleep -Milliseconds 500 }; return $false }
function Status { Get-Content "$data\public\status.json" -Raw -Encoding utf8 | ConvertFrom-Json }
function State { Get-Content "$data\private\state.json" -Raw -Encoding utf8 | ConvertFrom-Json }
function Core { Get-CimInstance Win32_Process -Filter "Name='SafeKids.exe'" | Where-Object CommandLine -like '*--core*' }
function Agent { Get-CimInstance Win32_Process -Filter "Name='SafeKids.exe'" | Where-Object CommandLine -like '*--agent*' }

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Mouse {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(int f, int x, int y, int d, IntPtr e);
}
'@
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$z = [Math]::Min($screen.Width / 1280, $screen.Height / 800); $W = $screen.Width / $z; $H = $screen.Height / $z
"Экран $screen, условный размер $W x $H"
function Shot($name) {
  $b = New-Object System.Drawing.Bitmap $screen.Width, $screen.Height
  $g = [System.Drawing.Graphics]::FromImage($b); $g.CopyFromScreen(0, 0, 0, 0, $b.Size); $g.Dispose()
  $b.Save("$shots\$name.png"); $b.Save("$shots\$name.jpg", [System.Drawing.Imaging.ImageFormat]::Jpeg); $b.Dispose()
}
function Down($x, $y) { [Mouse]::SetCursorPos([int]($x * $z), [int]($y * $z)) | Out-Null; Start-Sleep -Milliseconds 80; [Mouse]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 150 }
function Up { [Mouse]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 400 }
function Click($x, $y) { Down $x $y; Up }

try {
"--- 0.5.1 с настройками"
$salt = [byte[]](1..16); $hash = [Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2('4826', $salt, 100000, 'SHA256', 32)
@{ BotToken = ''; ParentChatIds = @(); PinHash = [Convert]::ToBase64String($hash); PinSalt = [Convert]::ToBase64String($salt); ChildUsers = @($env:USERNAME)
   Schedule = 'пн-вс 00:00-24:00'; Closed = ''; Limits = @(100, 100, 100, 100, 100, 100, 100); PinUnlockMinutes = 60; TimeZoneId = [TimeZoneInfo]::Local.Id
   ReadingEnabled = $true; ReadWordsPerUnit = 150; ReadMinutesPerUnit = 5; ReadDailyCapMinutes = 60 } | ConvertTo-Json | Set-Content "$data\private\config.json" -Encoding utf8
$day = (Get-Date).ToString('yyyy-MM-dd')
@{ Day = $day; ReadDay = $day; SpentSeconds = 1800; ReadMinutesToday = 5; ReadPagesToday = 2; ReadWordsToday = 210; BookProgress = @{ kashtanka = 4 } } | ConvertTo-Json | Set-Content "$data\private\state.json" -Encoding utf8
$text = 'Молодая рыжая собака — помесь такса с дворняжкой — очень похожая мордой на лисицу, бегала взад и вперёд по тротуару и беспокойно оглядывалась по сторонам. Изредка она останавливалась и, плача, приподнимая то одну озябшую лапу, то другую, старалась дать себе отчёт: как это могло случиться, что она заблудилась? Она отлично помнила, как она провела день и как в конце концов попала на этот незнакомый тротуар. '
Set-Content "$data\public\books\kashtanka.txt" (($text + "`n") * 20) -Encoding utf8
Set-Content "$data\public\books\index.json" '[{"Id":"kashtanka","Title":"Каштанка","Pages":20,"Words":1300}]' -Encoding utf8
Invoke-WebRequest 'https://github.com/boleanlp/safekids/releases/download/v0.5.1/SafeKids.exe' -OutFile $exe
$exe51 = "$PWD\old51.exe"; Copy-Item $exe $exe51
Start-Process $exe '--post-update 0.5.0' -Wait
Check '0.5.1 работает' (Wait-For { (Status).Version -eq '0.5.1' -and (Agent) } 90)
Start-Sleep 5; Shot '00-old'

"--- обновление с 0.5.1"
Set-Content "$data\stop" 'stop'
Wait-For { -not (Get-Process SafeKids -ErrorAction SilentlyContinue) } 5 | Out-Null
Get-Process SafeKids -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
Move-Item $exe "$inst\SafeKids.old"; Copy-Item $NewExe $exe; Remove-Item "$data\stop" -ErrorAction SilentlyContinue
$new = (Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0]
Start-Process $exe '--post-update 0.5.1' -Wait
Check "служба $new работает" (Wait-For { (Status).Version -eq $new } 60)
Check 'после старой версии новая присмотрела за собой' (Wait-For { (Get-Content "$data\log.txt" -Raw) -match 'is healthy' } 30)
Check 'экран ребёнка открылся' (Wait-For { Agent } 60)
Start-Sleep 5; Shot '01-home'
$c = Get-Content "$data\private\config.json" -Raw -Encoding utf8 | ConvertFrom-Json; $s = State
Check 'PIN сохранился' ($c.PinHash -eq [Convert]::ToBase64String($hash))
Check 'расписание и лимит сохранились' ($c.Schedule -eq 'пн-вс 00:00-24:00' -and $c.Limits[0] -eq 100)
Check 'место в книге сохранилось' ($s.BookProgress.kashtanka -eq 4) ($s | ConvertTo-Json)
Check 'потраченное время сохранилось' ([Math]::Abs($s.SpentSeconds - 1800) -lt 5) $s.SpentSeconds
Check 'копия места в книге создана' ((Get-Content "$data\private\progress.json" -Raw) -match 'kashtanka')
foreach ($t in 'SafeKids', 'SafeKidsCore', 'SafeKidsUpdate', 'SafeKidsRescue') { Check "задача $t" ((Get-ScheduledTask $t).State -ne 'Disabled') }

"--- экраны"
$row = $H - 68 - 28 - 112 + 56; $bw = ($W - 96 - 36) / 3; $x1 = 48 + $bw / 2; $x2 = $x1 + $bw + 18
Down $x1 $row; Shot '02-start-pressed'; Up
Check 'время пошло' (Wait-For { (Status).Session -and -not (Status).Locked } 15)
Start-Sleep 3; Shot '03-desktop-panel'
# Карточка: 400×(273) + поля 14, отступ 4 от рабочей области; размеры в настоящих пикселях (100 %).
$wa = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$px = $wa.Right - 4 - 14 - 200; $stopY = $wa.Bottom - 4 - 14 - 22 - 7 - 52 - 14 - 7 - 30; $brY = $wa.Bottom - 4 - 14 - 22 - 7 - 26
Click ($px / $z) ($brY / $z); Start-Sleep 3; Shot '04-break'
$spent = (State).SpentSeconds
Check 'перерыв остановил время' ((Get-Content "$data\log.txt" -Raw) -notmatch 'panel:')
Start-Sleep 20; Shot '05-break-done'
$by = ($H - 514) / 2 + 266 + 80 + 63 + 26 + 34; Click ($W / 2) $by; Start-Sleep 2; Shot '06-pill'
Check 'время ещё идёт' ((Status).Session)
# Раскрываем маленькое окошко и нажимаем «Закончить и сохранить».
Click (($wa.Right - 4 - 14 - 50) / $z) (($wa.Bottom - 4 - 14 - 23) / $z); Start-Sleep 1; Shot '07-panel-again'
Click ($px / $z) ($stopY / $z)
Check 'закончить: снова закрыто, остаток сохранён' (Wait-For { (Status).Locked -and (Status).LeftMinutes -gt 70 } 15) (Status | ConvertTo-Json -Depth 5)
Start-Sleep 2; Shot '08-paused'

"--- PIN"
Click ($W / 2) ($H - 46); Start-Sleep 1
$kx = $W / 2 - 154; $ky = ($H - 612) / 2 + 138
function Key($d) { if ($d -eq 0) { $c = 1; $r = 3 } else { $c = ($d - 1) % 3; $r = [Math]::Floor(($d - 1) / 3) }; Click ($kx + $c * 108 + 46) ($ky + $r * 90 + 37) }
1..4 | ForEach-Object { Key $_ }; Shot '09-pin'
$okY = $ky + 270 + 74 + 24 + 32; Click ($W / 2) $okY; Start-Sleep 3; Shot '10-pin-wrong'
Check 'неверный PIN не открыл' ((Status).Locked)
4, 8, 2, 6 | ForEach-Object { Key $_ }; Click ($W / 2) $okY
Check 'верный PIN открыл' (Wait-For { -not (Status).Locked } 15)
Start-Sleep 2; Shot '11-pin-open'

"--- чтение и тёплый свет"
$st = State; $st.GrantUntilUtc = '0001-01-01T00:00:00'
# Родитель заблокировал компьютер: читать всё равно можно.
$st.ForceLockUntilUtc = (Get-Date).ToUniversalTime().AddHours(6).ToString('o')
Set-Content "$data\stop" 'stop'; Wait-For { -not (Get-Process SafeKids -ErrorAction SilentlyContinue) } 8 | Out-Null
$st | ConvertTo-Json | Set-Content "$data\private\state.json" -Encoding utf8; Remove-Item "$data\stop"
Start-ScheduledTask SafeKidsCore
Check 'распознавание речи скачалось' (Wait-For { (Status).Reading.Allowed } 120) ((Status).Reading.Note)
# Статус мог остаться от прежней службы: ждём свежий.
Check 'заблокировано, но читать можно' (Wait-For { $s = Status; $s.Locked -and -not $s.CanStart -and $s.Info -like 'Родитель заблокировал*' -and $s.Reading.Allowed } 30) ((Status).Info)
Wait-For { Agent } 30 | Out-Null; Start-Sleep 4; Shot '11b-locked'
Click $x2 $row; Start-Sleep 2; Shot '12-books'
Click ($W / 2) 186; Start-Sleep 12; Shot '13-reading'
$rw = [Math]::Min(1000, $W - 80); $rr = ($W + $rw) / 2
Click ($rr - 90) 48; Click ($rr - 26) 48; Start-Sleep 1; Shot '14-reading-warm'
Click ($rr - $rw + 82) 48; Start-Sleep 2; Shot '15-home-warm'

"--- сбои"
Agent | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Check 'закрытый экран вернулся' (Wait-For { Agent } 30)
Core | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }; Start-Sleep 1
Check 'служба поднялась сама' (Wait-For { Core } 80)
Start-Sleep 3
Check 'сбой записан в журнал' ((Get-Content "$data\log.txt" -Raw) -match 'ended unexpectedly')

"--- обновление с проверкой и возврат"
Start-Process $exe "--install-file `"$NewExe`"" -Wait
Check 'исправная версия принята' (Wait-For { (Get-Content "$data\log.txt" -Raw) -match "is healthy[\s\S]*is healthy" } 60)
Copy-Item "$env:windir\System32\where.exe" "$PWD\broken.exe"
Start-Process $exe "--install-file `"$PWD\broken.exe`"" -Wait
Check 'неисправная версия откатилась' (Wait-For { (Get-Content "$data\log.txt" -Raw) -match '\] rolled back' } 240)
Check 'после отката всё работает' ((Wait-For { (Get-Date).ToUniversalTime() - [DateTime](Status).UpdatedUtc -lt [TimeSpan]::FromSeconds(10) } 40) -and (Wait-For { Agent } 40))

"--- присмотр за службой"
Unregister-ScheduledTask SafeKidsCore -Confirm:$false
Get-Process SafeKids -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Process $exe '--update' -Wait
Check 'обновление восстановило службу' ((Get-ScheduledTask SafeKidsCore -ErrorAction SilentlyContinue) -and (Wait-For { Core } 20))
Shot '16-after-guard'

"--- возврат на 0.5.1, если новая версия не заработала"
Set-Content "$data\stop" 'stop'; Wait-For { -not (Get-Process SafeKids -ErrorAction SilentlyContinue) } 8 | Out-Null
Get-Process SafeKids -ErrorAction SilentlyContinue | Stop-Process -Force
Copy-Item $exe51 "$inst\SafeKids.old" -Force
# Занимаем метку службы: новая версия запустится, но служба работать не сможет.
$block = New-Object System.Threading.Mutex($true, 'Global\SafeKidsCore'); Remove-Item "$data\stop" -ErrorAction SilentlyContinue
Start-Process $exe '--post-update 0.5.1' -Wait
Check 'вернулась прежняя 0.5.1' (Wait-For { (Get-Item $exe).VersionInfo.ProductVersion -like '0.5.1*' } 260)
$block.ReleaseMutex(); $block.Dispose()
Check '0.5.1 снова работает' ((Wait-For { (Status).Version -eq '0.5.1' -and (Get-Date).ToUniversalTime() - [DateTime](Status).UpdatedUtc -lt [TimeSpan]::FromSeconds(10) } 90) -and (Wait-For { Agent } 40))
$s = State; Check 'место в книге на месте' ($s.BookProgress.kashtanka -eq 4)

} finally {
"--- журнал службы"
Get-Content "$data\log.txt" -Encoding utf8 | Select-Object -Last 170
"--- журнал экрана ребёнка"
Get-Content "$env:LOCALAPPDATA\SafeKids\log.txt" -Encoding utf8 -ErrorAction SilentlyContinue | Select-Object -Last 60
# Снимки экрана — и в журнал: оттуда их можно забрать без скачивания архива.
Get-ChildItem "$shots\*.jpg" | ForEach-Object { "JPG $($_.BaseName) " + [Convert]::ToBase64String([IO.File]::ReadAllBytes($_.FullName)); Remove-Item $_ }
}
"`nОшибок: $script:failed"
if ($script:failed) { exit 1 }
