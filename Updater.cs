using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace SafeKids;

/// Автообновление из релизов GitHub.
/// Работает от имени SYSTEM (отдельная задача планировщика "SafeKidsUpdate"),
/// потому что у ребёнка нет прав менять файлы в Program Files.
public static class Updater
{
    public const string Repo = "boleanlp/safekids";
    public const string TaskName = "SafeKidsUpdate";
    const string AssetName = "SafeKids.exe";
    static readonly TimeSpan CheckEvery = TimeSpan.FromHours(24);

    /// Файл-флаг: агент создаёт его по команде /update из бота.
    public static string RequestFile => Path.Combine(Paths.DataDir, "update-request");
    /// Время последней проверки. Лежит в папке программы, куда ребёнок писать не может.
    static string LastCheckFile => Path.Combine(Paths.InstallDir, "last-update-check");
    static string NewExe => Path.Combine(Paths.InstallDir, "SafeKids.new");
    /// Версия, которая не смогла запуститься на этом компьютере: сами её больше не ставим (только по /update).
    static string BadVersionFile => Path.Combine(Paths.InstallDir, "bad-version");
    static string OldExe => Path.Combine(Paths.InstallDir, "SafeKids.old");

    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }

    public static string CurrentText => Current.ToString(3);

    /// Запускается задачей планировщика каждые 10 минут: проверяет раз в сутки или сразу по запросу из бота.
    public static void RunScheduled()
    {
        using var mutex = new Mutex(true, @"Global\SafeKidsUpdater", out bool first);
        if (!first) return;
        try { Guard(); } catch (Exception e) { Log.Write("guard: " + e.Message); }
        try { if (File.Exists(OldExe)) File.Delete(OldExe); } catch { }

        bool requested = File.Exists(RequestFile);
        bool due = true;
        try
        {
            if (File.Exists(LastCheckFile) &&
                DateTime.TryParse(File.ReadAllText(LastCheckFile), null, System.Globalization.DateTimeStyles.RoundtripKind, out var last))
                due = DateTime.UtcNow - last > CheckEvery;
        }
        catch { }
        if (!requested && !due) return;

        try { File.Delete(RequestFile); } catch { }
        try { File.WriteAllText(LastCheckFile, DateTime.UtcNow.ToString("o")); } catch { }

        try
        {
            var result = CheckAndInstall(requested);
            Log.Write("update: " + result);
        }
        catch (Exception e)
        {
            Log.Write("update error: " + e);
            // Нет интернета или GitHub недоступен: следующая попытка через час, а не через сутки.
            try { File.WriteAllText(LastCheckFile, (DateTime.UtcNow - CheckEvery + TimeSpan.FromHours(1)).ToString("o")); } catch { }
            if (requested) NotifyParents("❗ Не удалось обновить: " + e.Message);
        }
    }

    /// Присмотр за службой (раз в 10 минут). Если она не работает и не поднялась сама — запускаем заново.
    static void Guard()
    {
        if (!Store.Recover<AppConfig>(Paths.ConfigFile)) return;
        // Флаг «stop» живёт несколько секунд во время установки. Если он остался надолго, блокировка не работает.
        if (File.Exists(Paths.StopFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(Paths.StopFile) > TimeSpan.FromMinutes(15))
        {
            Log.Write("guard: stale stop file removed");
            File.Delete(Paths.StopFile);
        }
        if (CoreRunning()) return;
        Thread.Sleep(75_000); // задача службы сама повторяется каждую минуту, даём ей шанс
        if (CoreRunning() || File.Exists(Paths.StopFile)) return;
        Log.Write("guard: core is not running, starting");
        Installer.RegisterTasks();
        Installer.StartAll();
        Thread.Sleep(10_000);
        NotifyParents(CoreRunning()
            ? $"🛠 {App.Title} на компьютере не работал, я запустил его снова."
            : $"❗ {App.Title} на компьютере не работает и не запускается. Блокировка сейчас может не действовать.");
    }

    public static bool CoreRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(@"Global\SafeKidsCore", out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    static string CheckAndInstall(bool requested)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SafeKids-Updater/" + CurrentText);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        var json = http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest").GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.Str("tag_name") ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest))
            throw new Exception("непонятная версия в релизе: " + tag);
        latest = new Version(latest.Major, latest.Minor, Math.Max(latest.Build, 0));
        if (latest <= Current) 
        {
            var same = $"✅ Уже установлена последняя версия {CurrentText}.";
            if (requested) NotifyParents(same);
            return same;
        }
        if (!requested && File.Exists(BadVersionFile) && File.ReadAllText(BadVersionFile).Trim() == latest.ToString(3))
            return $"version {latest.ToString(3)} failed here before, skipped";

        JsonElement asset = default;
        bool found = false;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
            if (string.Equals(a.Str("name"), AssetName, StringComparison.OrdinalIgnoreCase)) { asset = a; found = true; break; }
        if (!found) throw new Exception($"в релизе {tag} нет файла {AssetName}");

        var url = asset.Str("browser_download_url");
        var digest = asset.Str("digest"); // "sha256:..." — GitHub считает его сам
        var bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();

        if (bytes.Length < 1_000_000 || bytes[0] != 'M' || bytes[1] != 'Z')
            throw new Exception("скачанный файл повреждён");
        if (!string.IsNullOrEmpty(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.Equals(hash, digest[7..], StringComparison.OrdinalIgnoreCase))
                throw new Exception("контрольная сумма не совпала");
        }

        if (requested) NotifyParents($"⬇️ Устанавливаю версию {latest.ToString(3)}…");
        return Install(bytes, latest);
    }

    /// Установка из файла на этом же компьютере (от администратора): для проверки обновления без публикации.
    public static void InstallFile(string path)
    {
        using var mutex = new Mutex(true, @"Global\SafeKidsUpdater", out bool first);
        if (!first || !File.Exists(Paths.ConfigFile)) return;
        var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
        try { Log.Write("install file: " + Install(File.ReadAllBytes(path), new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart))); }
        catch (Exception e) { Log.Write("install file: " + e); }
    }

    /// Копия этой версии, которая присматривает за обновлением и, если нужно, возвращается на место.
    /// Отдельный файл нужен потому, что программа догружает свои части из exe по пути запуска:
    /// после замены файла по этому пути лежит уже чужая версия.
    static string WatchExe => Path.Combine(Paths.InstallDir, "SafeKidsWatch.exe");

    /// Копия 0.5.1 и старше: они не умеют присматривать за обновлением, за них это делает новая версия.
    static string BackExe => Path.Combine(Paths.InstallDir, "SafeKidsBack.exe");
    static readonly Version FirstWatching = new(0, 6, 0);

    static string Install(byte[] bytes, Version latest)
    {
        using (var fs = new FileStream(NewExe, FileMode.Create, FileAccess.Write))
        {
            fs.Write(bytes);
            fs.Flush(true); // если сразу после обновления отключат питание, файл не должен оказаться пустым
        }
        File.Copy(Paths.InstalledExe, WatchExe, true);
        var started = DateTime.UtcNow;
        Swap();
        // Новая версия сама перерегистрирует задачи, запустит программу у ребёнка и напишет родителю.
        try { Process.Start(new ProcessStartInfo(Paths.InstalledExe, "--post-update " + CurrentText) { UseShellExecute = false }); }
        catch (Exception e) { Log.Write("start new version: " + e.Message); } // файл не запускается совсем: вернёт присмотр
        StartWatch(latest.ToString(3), started);
        return $"installed {latest.ToString(3)}, watching";
    }

    static void StartWatch(string version, DateTime started, string from = "") =>
        Process.Start(new ProcessStartInfo(WatchExe, $"--watch-update {version} {started.Ticks} {from}") { UseShellExecute = false });

    /// Нас поставила старая версия, которая за обновлением не присматривает: делаем это сами.
    static void WatchAfterOld(string fromVersion)
    {
        if (!Version.TryParse(fromVersion, out var from) || from >= FirstWatching || !File.Exists(OldExe)) return;
        File.Copy(OldExe, BackExe, true);
        File.Copy(Paths.InstalledExe, WatchExe, true);
        StartWatch(CurrentText, DateTime.UtcNow, fromVersion);
    }

    /// До компьютера ребёнка не добраться, поэтому проверяем, что новая версия ожила, иначе возвращаем прежнюю.
    /// from — версия, которая лежит в BackExe; null — прежняя версия и есть эта программа.
    public static void WatchUpdate(string version, string startedTicks, string from)
    {
        using var mutex = new Mutex(false, @"Global\SafeKidsUpdater");
        try { mutex.WaitOne(TimeSpan.FromSeconds(60)); } catch (AbandonedMutexException) { }
        var v = Version.Parse(version);
        if (Alive(v, new DateTime(long.Parse(startedTicks), DateTimeKind.Utc)))
        {
            Log.Write($"update to {version} is healthy");
            try { File.Delete(BadVersionFile); File.Delete(BackExe); } catch { }
        }
        else if (from == null) Rollback(v, Environment.ProcessPath!, CurrentText);
        else Rollback(v, BackExe, from);
    }

    /// Служба новой версии написала свежий статус в течение трёх минут.
    static bool Alive(Version v, DateTime sinceUtc)
    {
        for (int i = 0; i < 90; i++)
        {
            Thread.Sleep(2000);
            var s = AgentContext.ReadStatus();
            if (s != null && s.Version == v.ToString(3) && s.UpdatedUtc > sinceUtc) return true;
        }
        return false;
    }

    static void Rollback(Version bad, string previousExe, string previous)
    {
        Log.Write($"rollback from {bad} to {previous}");
        try
        {
            Installer.StopAgents();
            var broken = Path.Combine(Paths.InstallDir, "SafeKids.bad");
            if (File.Exists(broken)) File.Delete(broken);
            if (File.Exists(Paths.InstalledExe)) File.Move(Paths.InstalledExe, broken);
            File.Copy(previousExe, Paths.InstalledExe, true);
            File.WriteAllText(BadVersionFile, bad.ToString(3));
        }
        finally
        {
            try { File.Delete(Paths.StopFile); } catch { }
            try { Installer.RegisterTasks(); } catch (Exception e) { Log.Write("rollback tasks: " + e.Message); }
            Installer.StartAll();
        }
        Log.Write("rolled back");
        NotifyParents($"↩️ Версия {bad.ToString(3)} не запустилась на этом компьютере, я вернул прежнюю {previous}. Всё работает как раньше.");
    }

    /// Меняет exe на новый. Запущенный exe нельзя перезаписать, но можно переименовать.
    static void Swap()
    {
        Installer.StopAgents();
        try
        {
            if (File.Exists(OldExe)) File.Delete(OldExe);
            File.Move(Paths.InstalledExe, OldExe);
            try { File.Move(NewExe, Paths.InstalledExe); }
            catch { File.Move(OldExe, Paths.InstalledExe); throw; }
        }
        finally
        {
            try { File.Delete(Paths.StopFile); } catch { }
        }
    }

    /// Запускается новой версией сразу после замены файла.
    public static void PostUpdate(string fromVersion)
    {
        try { WatchAfterOld(fromVersion); } catch (Exception e) { Log.Write("watch after old: " + e.Message); }
        try
        {
            Installer.RegisterTasks();
            Log.Write($"updated {fromVersion} -> {CurrentText}");
            NotifyParents($"✅ {App.Title} обновлён: {fromVersion} → {CurrentText}. Настройки сохранены.");
        }
        catch (Exception e)
        {
            Log.Write("post-update: " + e);
            NotifyParents("❗ После обновления что-то пошло не так: " + e.Message);
        }
        try { File.Delete(Paths.StopFile); } catch { }
        Installer.StartAll();
    }

    public static void NotifyParents(string text)
    {
        try
        {
            var cfg = Store.Load<AppConfig>(Paths.ConfigFile);
            if (string.IsNullOrWhiteSpace(cfg.BotToken)) return;
            var tg = new Tg(cfg.BotToken);
            foreach (var chat in cfg.ParentChatIds)
                try { tg.Send(chat, text).GetAwaiter().GetResult(); } catch (Exception e) { Log.Write("update notify: " + e.Message); }
        }
        catch (Exception e) { Log.Write("update notify: " + e.Message); }
    }

    public static string TaskXml() => $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>{App.Title}: проверка обновлений</Description></RegistrationInfo>
  <Triggers>
    <BootTrigger>
      <Enabled>true</Enabled>
      <Delay>PT2M</Delay>
      <Repetition><Interval>PT10M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
    </BootTrigger>
    <TimeTrigger>
      <Enabled>true</Enabled>
      <StartBoundary>2025-01-01T00:00:00</StartBoundary>
      <Repetition><Interval>PT10M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
    </TimeTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>true</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec><Command>"{Paths.InstalledExe}"</Command><Arguments>--update</Arguments></Exec>
  </Actions>
</Task>
""";
}
