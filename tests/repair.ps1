# Разбор отказа: путь компьютера ребёнка на выпущенных версиях. Ничего не собирает и не публикует.
# 0.5.1 с ботом -> команда /update -> настоящая задача Windows скачивает 0.6.0 с GitHub -> поломки -> восстановление руками.
param([string]$Case)
$ErrorActionPreference = 'Stop'
$inst = 'C:\Program Files\SafeKids'; $exe = "$inst\SafeKids.exe"; $data = 'C:\ProgramData\SafeKids'; $tmp = "$PWD\work"
New-Item -ItemType Directory -Force $tmp, $inst, "$data\private", "$data\public\books" | Out-Null
$script:failed = 0
function Check($what, $ok, $more = '') { if ($ok) { "  ok  $what" } else { $script:failed++; "FAIL  $what  $more" } }
function Wait-For([scriptblock]$b, [int]$sec = 40) { for ($i = 0; $i -lt $sec * 2; $i++) { try { if (& $b) { return $true } } catch {}; Start-Sleep -Milliseconds 500 }; return $false }
function Status { Get-Content "$data\public\status.json" -Raw -Encoding utf8 | ConvertFrom-Json }
function Fresh { ((Get-Date).ToUniversalTime() - [DateTime](Status).UpdatedUtc).TotalSeconds -lt 12 }
function Core { Get-CimInstance Win32_Process -Filter "Name='SafeKids.exe'" | Where-Object CommandLine -like '*--core*' }
function Agent { Get-CimInstance Win32_Process -Filter "Name='SafeKids.exe'" | Where-Object CommandLine -like '*--agent*' }
function Say($t) { [IO.File]::WriteAllText("$tmp\say-$([Guid]::NewGuid()).txt", $t) }
function Heard($t, $sec = 60) { Wait-For { (Get-Content "$tmp\calls.txt" -Raw -Encoding utf8) -match $t } $sec }
function Forget { [IO.File]::WriteAllText("$tmp\calls.txt", '') }
function BotAnswers($sec = 60) { Forget; Say '/status'; Heard 'Разрешено сегодня' $sec }
function Dead { -not (Core) }

"--- поддельный Telegram на api.telegram.org"
$ssl = 'C:\Program Files\Git\usr\bin\openssl.exe'
& $ssl req -x509 -newkey rsa:2048 -nodes -days 3000 -subj '/CN=api.telegram.org' -addext 'subjectAltName=DNS:api.telegram.org' -keyout "$tmp\k.pem" -out "$tmp\c.pem" 2>$null
certutil -addstore Root "$tmp\c.pem" | Out-Null
Add-Content "$env:windir\System32\drivers\etc\hosts" "`n127.0.0.1 api.telegram.org"
@'
import http.server, ssl, json, glob, os, sys, time, threading, re
from email.parser import BytesParser
d = sys.argv[1]; ups = []; uid = [100]; L = threading.Lock()
class H(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    def log_message(self, *a): pass
    def do_POST(self):
        b = self.rfile.read(int(self.headers.get('Content-Length', 0))); m = self.path.split('/')[-1]; r = {}
        if m == 'getUpdates':
            q = json.loads(b); end = time.time() + min(q.get('timeout', 0), 25)
            while True:
                with L:
                    for f in glob.glob(d + '/say-*.txt'):
                        try: t = open(f, encoding='utf-8').read(); os.remove(f)
                        except OSError: continue
                        uid[0] += 1; ups.append({'update_id': uid[0], 'message': {'message_id': uid[0], 'date': int(time.time()), 'chat': {'id': 1}, 'text': t}})
                    r = [u for u in ups if u['update_id'] >= q['offset']]
                if r or time.time() >= end: break
                time.sleep(.3)
        else:
            with L: open(d + '/calls.txt', 'a', encoding='utf-8').write(m + ' ' + (re.sub(r'\\u([0-9a-fA-F]{4})', lambda x: chr(int(x[1], 16)), b.decode('utf-8', 'replace')).encode('utf-8', 'replace').decode() if len(b) < 20000 else 'big') + '\n')
        o = json.dumps({'ok': True, 'result': r}).encode()
        self.send_response(200); self.send_header('Content-Length', str(len(o))); self.end_headers(); self.wfile.write(o)
s = http.server.ThreadingHTTPServer(('127.0.0.1', 443), H)
c = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); c.load_cert_chain(d + '/c.pem', d + '/k.pem'); s.socket = c.wrap_socket(s.socket, server_side=True); s.serve_forever()
'@ | Set-Content "$tmp\tg.py" -Encoding utf8
Forget
Start-Process python "`"$tmp\tg.py`" `"$tmp`"" -WindowStyle Hidden -RedirectStandardError "$tmp\tg.err"

function Repair($pin) {
  # То же, что сделает родитель: запустить скачанный файл, ввести PIN, нажать «Сохранить», «ОК».
  Add-Type -AssemblyName System.Windows.Forms, UIAutomationClient, UIAutomationTypes
  $p = Start-Process "$tmp\Скачанный SafeKids.exe" -PassThru
  $root = [System.Windows.Automation.AutomationElement]::RootElement
  function Win { $root.FindFirst('Children', (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id))) }
  function Btn($w, $n) { $w.FindFirst('Descendants', (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $n))) }
  function Press($e) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
  $script:title = ''
  if (-not (Wait-For { Win } 60)) { "  окно не открылось"; return }
  Start-Sleep 2; $w = Win; "  окно: $($w.Current.Name), спрашивает PIN: $([bool](Btn $w 'OK'))"
  if (Btn $w 'OK') {
    $w.SetFocus(); Start-Sleep 1; [System.Windows.Forms.SendKeys]::SendWait($pin); Start-Sleep 1; Press (Btn $w 'OK')
    Wait-For { (Win).Current.Name -match 'настройки|установка' } 40 | Out-Null; Start-Sleep 1; $w = Win
  }
  $script:title = $w.Current.Name; "  окно: $($script:title)"
  $b = Btn $w 'Сохранить'
  if (-not $b) { "  кнопки «Сохранить» нет"; Stop-Process -Id $p.Id -Force; return }
  $job = Start-Job { param($id) Add-Type -AssemblyName System.Windows.Forms, UIAutomationClient, UIAutomationTypes
    for ($i = 0; $i -lt 90; $i++) { Start-Sleep 1
      $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll('Descendants', (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ClassNameProperty, '#32770')))
      foreach ($x in $all) { if ($x.Current.ProcessId -eq $id) { ($x.FindAll('Children', [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join ' / '
        $x.FindFirst('Descendants', (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'OK'))).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); return } } } } -ArgumentList $p.Id
  # Нажатие пробелом: вызов кнопки напрямую ждал бы, пока закроют следующее окно.
  $w.SetFocus(); $b.SetFocus(); Start-Sleep 1; [System.Windows.Forms.SendKeys]::SendWait(' ')
  Wait-Job $job -Timeout 100 | Out-Null; "  ответ программы: " + (Receive-Job $job)
  Wait-For { $p.HasExited } 15 | Out-Null; if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
}
function KillAll { Get-Process SafeKids, SafeKidsWatch -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1 }
function Same { $c = Get-Content "$data\private\config.json" -Raw -Encoding utf8 | ConvertFrom-Json; $s = Get-Content "$data\private\state.json" -Raw -Encoding utf8 | ConvertFrom-Json
  $c.PinHash -eq $hash64 -and $c.BotToken -eq '111:TEST' -and $c.Limits[0] -eq 100 -and $c.ReadWordsPerUnit -eq 150 -and $s.BookProgress.kashtanka -eq 4 }

try {
"--- 0.5.1 с настройками и ботом"
$salt = [byte[]](1..16); $hash64 = [Convert]::ToBase64String([Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2('4826', $salt, 100000, 'SHA256', 32))
@{ BotToken = '111:TEST'; ParentChatIds = @(1); PinHash = $hash64; PinSalt = [Convert]::ToBase64String($salt); ChildUsers = @($env:USERNAME)
   Schedule = 'пн-вс 00:00-24:00'; Closed = ''; Limits = @(100, 100, 100, 100, 100, 100, 100); PinUnlockMinutes = 60; TimeZoneId = [TimeZoneInfo]::Local.Id
   ReadingEnabled = $true; ReadWordsPerUnit = 150; ReadMinutesPerUnit = 5; ReadDailyCapMinutes = 60 } | ConvertTo-Json | Set-Content "$data\private\config.json" -Encoding utf8
@{ BookProgress = @{ kashtanka = 4 } } | ConvertTo-Json | Set-Content "$data\private\state.json" -Encoding utf8
Set-Content "$data\public\books\kashtanka.txt" (('Молодая рыжая собака очень похожая мордой на лисицу бегала взад и вперёд по тротуару и беспокойно оглядывалась по сторонам. ' + "`n") * 60) -Encoding utf8
Set-Content "$data\public\books\index.json" '[{"Id":"kashtanka","Title":"Каштанка","Pages":10,"Words":1000}]' -Encoding utf8
$dl = 'https://github.com/boleanlp/safekids/releases/download'
Invoke-WebRequest "$dl/v0.5.1/SafeKids.exe" -OutFile $exe
Invoke-WebRequest "$dl/v0.6.0/SafeKids.exe" -OutFile "$tmp\Скачанный SafeKids.exe"
Start-Process $exe '--post-update 0.5.0' -Wait
Check '0.5.1 работает' (Wait-For { (Status).Version -eq '0.5.1' -and (Fresh) } 90)
Check 'бот 0.5.1 отвечает' (BotAnswers)
if ($Case -like 'locked*') {
  "--- /update, а скачанный файл в этот момент держит открытым другая программа (например, антивирус)"
  $hold = Start-Job { for ($i = 0; $i -lt 24000; $i++) { try { $f = [IO.File]::Open('C:\Program Files\SafeKids\SafeKids.new', 'Open', 'Read', 'Read'); Start-Sleep 45; $f.Close(); return 'держал файл 45 секунд' } catch { Start-Sleep -Milliseconds 10 } } }
  Start-Sleep 4; Forget; Say '/update'
  Wait-Job $hold -Timeout 240 | Out-Null; "  $(Receive-Job $hold)"; Start-Sleep 5
  "  в папке:"; Get-ChildItem $inst | ForEach-Object { "    $($_.Name) $($_.Length)" }
  "  файл stop остался: $(Test-Path "$data\stop")"
  "  сообщения родителю после /update:"; Get-Content "$tmp\calls.txt" -Encoding utf8 | Where-Object { $_ -like 'sendMessage*' }
  Check 'получилось как на компьютере ребёнка: SafeKids.exe нет, .new и .old есть' (-not (Test-Path $exe) -and (Test-Path "$inst\SafeKids.new") -and (Test-Path "$inst\SafeKids.old"))
  KillAll
  if (Test-Path $exe) { Move-Item $exe "$inst\SafeKids.old" -Force }
  if (-not (Test-Path "$inst\SafeKids.new")) { Copy-Item "$tmp\Скачанный SafeKids.exe" "$inst\SafeKids.new" }
  if ($Case -eq 'locked-stop') { Set-Content "$data\stop" 'stop'; (Get-Item "$data\stop").LastWriteTimeUtc = (Get-Date).ToUniversalTime().AddDays(-2) }
  "--- родитель переименовывает SafeKids.new в SafeKids.exe"
  $t = Get-Date; Rename-Item "$inst\SafeKids.new" 'SafeKids.exe'
  Check 'программа поднялась сама' (Wait-For { (Core) -and (Fresh) -and (Status).Version -eq '0.6.0' } 900)
  "  через $([int]((Get-Date) - $t).TotalSeconds) с"
  Check 'экран ребёнка открыт' (Wait-For { Agent } 60)
  Check 'бот отвечает' (BotAnswers)
  Check 'настройки, PIN, бот и место в книге те же' (Same)
  return
}
if ($Case -eq 'blocked') {
  "--- /update, но новому файлу запрещён запуск (как при блокировке антивирусом)"
  icacls $exe /inheritance:d | Out-Null
  icacls $inst /deny '*S-1-5-18:(OI)(IO)(X)' | Out-Null
  Forget; Say '/update'
  Check 'файл заменён на 0.6.0' (Wait-For { (Get-Item $exe).VersionInfo.FileVersion -like '0.6.0*' } 240)
  Start-Sleep 90
  Check 'служба не работает, бот молчит' ((Dead) -and -not (BotAnswers 20))
  "  сообщения родителю после /update:"; Get-Content "$tmp\calls.txt" -Encoding utf8 | Where-Object { $_ -like 'sendMessage*' }
  "  в папке:"; Get-ChildItem $inst | ForEach-Object { "    $($_.Name) $($_.Length)" }
  icacls $inst /remove:d '*S-1-5-18' | Out-Null; KillAll; Remove-Item $exe
  Repair '4826'
  Check 'после «Сохранить» работает' ((Wait-For { (Core) -and (Fresh) } 90) -and (BotAnswers 60) -and (Wait-For { Agent } 60))
  Check 'настройки, PIN, бот и место в книге те же' (Same)
  return
}
"--- /update через бота, скачивание с GitHub"
Forget; Say '/update'
Check 'обновилась до 0.6.0' (Wait-For { (Status).Version -eq '0.6.0' -and (Fresh) } 240)
Check 'написала об обновлении' (Heard 'обновлён: 0.5.1' 60)
Check 'бот 0.6.0 отвечает' (BotAnswers)
Check 'экран ребёнка открыт' (Wait-For { Agent } 60)
Check 'признала обновление удачным' (Wait-For { (Get-Content "$data\log.txt" -Raw) -match 'is healthy' } 200)

if ($Case -eq 'time') {
  "--- работа во времени: 8 минут, потом смена дня и воскресенье, перезапуски"
  Start-Sleep 480
  Check 'через 8 минут жива' ((Fresh) -and (BotAnswers))
  Stop-Service w32time -ErrorAction SilentlyContinue
  $d = Get-Date
  foreach ($to in $d.Date.AddDays(1).AddMinutes(-1), $d.Date.AddDays(1).AddHours(20), $d.Date.AddDays(2).AddMinutes(-1), $d.Date.AddDays(3).AddHours(9)) {
    Set-Date $to | Out-Null; Start-Sleep 90
    Check "время $($to.ToString('ddd dd.MM HH:mm')): жива, бот отвечает" ((Wait-For { Fresh } 60) -and (BotAnswers 90))
    KillAll
    Check '  поднялась после остановки' ((Wait-For { (Core) -and (Fresh) } 100) -and (BotAnswers 60))
  }
  Check 'настройки и место в книге те же' (Same)
}
if ($Case -eq 'exe') {
  foreach ($how in 'пустой', 'удалён') {
    "--- файл программы $how"
    KillAll
    if ($how -eq 'удалён') { Remove-Item $exe } else { [IO.File]::WriteAllBytes($exe, (New-Object byte[] 35724421)) }
    Start-Sleep 80
    Check 'сама не поднимается, бот молчит (так и ожидаем)' ((Dead) -and -not (BotAnswers 20))
    Repair '4826'
    Check 'после «Сохранить» работает' ((Wait-For { (Core) -and (Fresh) } 90) -and (BotAnswers 60) -and (Wait-For { Agent } 60))
    Check 'настройки, PIN, бот и место в книге те же' (Same)
  }
  "--- удалены задачи Windows"
  KillAll; 'SafeKids', 'SafeKidsCore', 'SafeKidsUpdate' | ForEach-Object { Unregister-ScheduledTask $_ -Confirm:$false }; KillAll
  Repair '4826'
  Check 'после «Сохранить» работает' ((Wait-For { (Core) -and (Fresh) } 90) -and (BotAnswers 60))
  Check 'настройки те же' (Same)
}
if ($Case -eq 'config') {
  "--- config.json повреждён, копия цела"
  KillAll; [IO.File]::WriteAllBytes("$data\private\config.json", (New-Object byte[] 800))
  Check 'сама восстановилась' ((Wait-For { (Core) -and (Fresh) } 100) -and (BotAnswers 60) -and (Same))
  "--- config.json пропал, копия цела"
  Set-Content "$data\stop" 'x'; Start-Sleep 4; KillAll; Remove-Item "$data\private\config.json"; Remove-Item "$data\stop"; Start-Sleep 80
  "  служба запущена: $([bool](Core)), бот отвечает: $(BotAnswers 20)"
  Copy-Item "$data\private\config.json.bak" "$data\private\config.json"
  Check 'после возврата копии работает' ((Wait-For { (Core) -and (Fresh) } 100) -and (BotAnswers 60) -and (Same))
  "--- повреждены и config.json, и копия"
  Set-Content "$data\stop" 'x'; Start-Sleep 4; KillAll; foreach ($f in 'config.json', 'config.json.bak') { [IO.File]::WriteAllBytes("$data\private\$f", (New-Object byte[] 800)) }; Remove-Item "$data\stop"; Start-Sleep 90
  "  служба запущена: $([bool](Core)), экран ребёнка: $([bool](Agent)), бот отвечает: $(BotAnswers 20)"
  $s = Get-Content "$data\private\state.json" -Raw -Encoding utf8 | ConvertFrom-Json
  Check 'место в книге при этом цело' ($s.BookProgress.kashtanka -eq 4)
}
} catch { "ОШИБКА $_ $($_.ScriptStackTrace)"; $script:failed++ } finally {
"--- журнал службы"; Get-Content "$data\log.txt" -Encoding utf8 | Where-Object { $_ -notmatch ' run (icacls|schtasks)' } | Select-Object -Last 90
"--- бот"; Get-Content "$tmp\calls.txt" -Encoding utf8 -ErrorAction SilentlyContinue | Select-Object -Last 8; Get-Content "$tmp\tg.err" -ErrorAction SilentlyContinue | Select-Object -Last 5
}
"Ошибок: $script:failed"; if ($script:failed) { exit 1 }
