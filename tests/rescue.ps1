# Проверка на настоящей Windows (GitHub Actions): выпущенная 0.6.0 сама ставит новую версию, как на компьютере ребёнка,
# затем распознавание речи и спасательная копия: пропал exe, пропали настройки, exe не запускается.
param([string]$NewExe)
$ErrorActionPreference = 'Stop'
$inst = 'C:\Program Files\SafeKids'; $exe = "$inst\SafeKids.exe"; $data = 'C:\ProgramData\SafeKids'
New-Item -ItemType Directory -Force $inst, "$data\private", "$data\public\books" | Out-Null
$script:failed = 0
function Check($what, $ok, $more = '') { if ($ok) { "  ok  $what" } else { $script:failed++; "FAIL  $what  $more" } }
function Wait-For([scriptblock]$b, [int]$sec = 40) { for ($i = 0; $i -lt $sec * 2; $i++) { try { if (& $b) { return $true } } catch {}; Start-Sleep -Milliseconds 500 }; return $false }
function Status { Get-Content "$data\public\status.json" -Raw -Encoding utf8 | ConvertFrom-Json }
function Fresh($v) { $s = Status; $s.Version -eq $v -and ((Get-Date).ToUniversalTime() - [DateTime]$s.UpdatedUtc) -lt [TimeSpan]::FromSeconds(10) }
function LogText { Get-Content "$data\log.txt" -Raw -Encoding utf8 }
function Kill-All { Get-Process SafeKids -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1 }

try {
"--- обновление с выпущенной 0.6.0"
@{ BotToken = ''; ParentChatIds = @(); PinHash = 'x'; PinSalt = 'y'; ChildUsers = @($env:USERNAME); Schedule = 'пн-вс 00:00-24:00'; Closed = ''
   Limits = @(100, 100, 100, 100, 100, 100, 100); TimeZoneId = [TimeZoneInfo]::Local.Id; ReadingEnabled = $true } | ConvertTo-Json | Set-Content "$data\private\config.json" -Encoding utf8
$day = (Get-Date).ToString('yyyy-MM-dd')
@{ Day = $day; ReadDay = $day; SpentSeconds = 1800; BookProgress = @{ kashtanka = 4 } } | ConvertTo-Json | Set-Content "$data\private\state.json" -Encoding utf8
Set-Content "$data\public\books\kashtanka.txt" ('Молодая рыжая собака бегала взад и вперёд по тротуару и беспокойно оглядывалась по сторонам. ' * 200) -Encoding utf8
Set-Content "$data\public\books\index.json" '[{"Id":"kashtanka","Title":"Каштанка","Pages":20,"Words":1300}]' -Encoding utf8
Invoke-WebRequest 'https://github.com/boleanlp/safekids/releases/download/v0.6.0/SafeKids.exe' -OutFile $exe
Start-Process $exe '--post-update 0.5.1' -Wait
Check '0.6.0 работает' (Wait-For { Fresh '0.6.0' } 90)
$new = (Get-Item $NewExe).VersionInfo.ProductVersion.Split('+')[0]
Start-Process $exe "--install-file `"$NewExe`"" -Wait
Check "новая $new работает" (Wait-For { Fresh $new } 90)
Check '0.6.0 приняла её' (Wait-For { (LogText) -match "update to $new is healthy" } 60)
$s = Get-Content "$data\private\state.json" -Raw -Encoding utf8 | ConvertFrom-Json
Check 'место в книге на месте' ($s.BookProgress.kashtanka -eq 4)
Check 'спасательная копия и её задача созданы' ((Get-Item "$inst\SafeKidsRescue.exe").Length -eq (Get-Item $NewExe).Length -and (Get-ScheduledTask SafeKidsRescue).State -ne 'Disabled')

"--- распознавание речи"
Check 'TinyASR и Vosk скачались' (Wait-For { (LogText) -match 'tinyasr ready' -and (LogText) -match 'vosk ready' } 180)
Get-ChildItem "$data\public\tinyasr" | ForEach-Object { "  $($_.Name) $($_.Length)" }
Start-Process $NewExe "--speech-test `"$PWD\tests\speech.wav`" `"$PWD\speech.txt`"" -Wait
$t = Get-Content "$PWD\speech.txt" -Encoding utf8; $t
Check 'TinyASR распознал' ($t -match '^TinyRecognizer.*(?i)собака.*тротуару')
Check 'Vosk распознал' ($t -match '^VoskRecognizer.*собака.*тротуару')
Check 'очередь: слова и паузы приходят' ($t -match '^Очередь: tiny, событий [1-9]\d*, пауз [1-9].*(?i)собака.*тротуару')
Check 'при перегрузке перешёл на Vosk' ($t -match '^Перегрузка: vosk, слов [2-9]\d')

"--- пропал exe (обрыв посреди обновления) и настройки"
Set-Content "$data\stop" 'stop'; Kill-All
Move-Item $exe "$inst\SafeKids.old" -Force; Remove-Item "$data\private\config.json"
Start-ScheduledTask SafeKidsRescue
Check 'спасательная копия вернула программу' (Wait-For { (Test-Path $exe) -and (Fresh $new) } 120)
$c = Get-Content "$data\private\config.json" -Raw -Encoding utf8 | ConvertFrom-Json
Check 'настройки вернулись' ($c.PinHash -eq 'x' -and $c.Limits[0] -eq 100)
Check 'в журнале написано что сделано' (Wait-For { (LogText) -match 'rescue: core running = True' } 70)

"--- пропали задачи и служба"
Wait-For { (Get-ScheduledTask SafeKidsRescue).State -eq 'Ready' } 30 | Out-Null
'SafeKids', 'SafeKidsCore', 'SafeKidsUpdate' | ForEach-Object { Unregister-ScheduledTask $_ -Confirm:$false }
# Заодно exe испорчен: на месте, но не запускается.
Kill-All; Move-Item $exe "$inst\SafeKids.old2" -Force; [IO.File]::WriteAllBytes($exe, (New-Object byte[] 3000000))
Start-ScheduledTask SafeKidsRescue
Check 'вернула задачи и исправный файл' (Wait-For { (Get-Item $exe).Length -eq (Get-Item $NewExe).Length -and (Fresh $new) } 400)
foreach ($n in 'SafeKids', 'SafeKidsCore', 'SafeKidsUpdate', 'SafeKidsRescue') { Check "задача $n" ([bool](Get-ScheduledTask $n -ErrorAction SilentlyContinue)) }

"--- когда всё в порядке, копия ничего не трогает"
Wait-For { (Get-ScheduledTask SafeKidsRescue).State -eq 'Ready' } 90 | Out-Null
$before = ([regex]::Matches((LogText), 'rescue: restoring')).Count
Start-ScheduledTask SafeKidsRescue
Check 'сразу закрылась' (Wait-For { (Get-ScheduledTask SafeKidsRescue).State -eq 'Ready' } 20)
Check 'и ничего не меняла' (([regex]::Matches((LogText), 'rescue: restoring')).Count -eq $before)
} finally {
"--- журнал"
Get-Content "$data\log.txt" -Encoding utf8 | Select-Object -Last 150
}
"`nОшибок: $script:failed"
if ($script:failed) { exit 1 }
