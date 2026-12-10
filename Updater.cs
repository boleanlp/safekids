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
            var result = CheckAndInstall();
            Log.Write("update: " + result);
            if (requested) NotifyParents(result);
        }
        catch (Exception e)
        {
            Log.Write("update error: " + e);
            if (requested) NotifyParents("❗ Не удалось обновить: " + e.Message);
        }
    }

    static string CheckAndInstall()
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
        if (latest <= Current) return $"✅ Уже установлена последняя версия {CurrentText}.";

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

        File.WriteAllBytes(NewExe, bytes);
        Swap();
        // Новая версия сама перерегистрирует задачи, запустит программу у ребёнка и напишет родителю.
        Process.Start(new ProcessStartInfo(Paths.InstalledExe, "--post-update " + CurrentText) { UseShellExecute = false });
        return $"⬇️ Устанавливаю версию {latest.ToString(3)}…";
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
        try
        {
            Installer.RegisterTasks();
            Log.Write($"updated {fromVersion} -> {CurrentText}");
            NotifyParents($"✅ SafeKids обновлён: {fromVersion} → {CurrentText}. Настройки сохранены.");
        }
        catch (Exception e)
        {
            Log.Write("post-update: " + e);
            NotifyParents("❗ После обновления что-то пошло не так: " + e.Message);
        }
        try { File.Delete(Paths.StopFile); } catch { }
        Sys.Run("schtasks", $"/Run /TN {Installer.TaskName}");
    }

    static void NotifyParents(string text)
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
  <RegistrationInfo><Description>SafeKids: проверка обновлений</Description></RegistrationInfo>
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
    <RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>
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
