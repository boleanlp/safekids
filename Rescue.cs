using System.Diagnostics;

namespace SafeKids;

/// Спасательная копия программы: отдельный файл и отдельная задача Windows, которые не зависят от SafeKids.exe.
/// Если обновление оборвалось и exe пропал или не запускается, пропали настройки или задачи — всё возвращает и пишет родителю.
/// Копия — последняя версия, которая на этом компьютере нормально работала.
public static class Rescue
{
    public const string TaskName = "SafeKidsRescue";
    static string Exe => Path.Combine(Paths.InstallDir, "SafeKidsRescue.exe");

    /// Создаёт копию, если её нет; refresh — заменяет устаревшую (вызывает служба, когда уже проработала без сбоев).
    public static void Keep(bool refresh = false)
    {
        if (!File.Exists(Paths.InstalledExe)) return;
        if (File.Exists(Exe) && (!refresh || Same(Exe, Paths.InstalledExe))) return;
        Copy(Paths.InstalledExe, Exe);
        Log.Write("rescue copy: " + Updater.CurrentText);
    }

    static bool Same(string a, string b)
    {
        var (x, y) = (new FileInfo(a), new FileInfo(b));
        if (x.Length != y.Length) return false;
        var (v, w) = (FileVersionInfo.GetVersionInfo(a), FileVersionInfo.GetVersionInfo(b));
        return v.ProductVersion == w.ProductVersion;
    }

    /// Сначала весь файл рядом, потом одно переименование: обрыв питания не оставит полфайла.
    static void Copy(string from, string to)
    {
        var tmp = to + ".tmp";
        using (var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write)) { src.CopyTo(dst); dst.Flush(true); }
        File.Move(tmp, to, true);
    }

    public static void Stop()
    {
        foreach (var p in Process.GetProcessesByName("SafeKidsRescue").Where(p => p.Id != Environment.ProcessId))
            try { p.Kill(); p.WaitForExit(3000); } catch (Exception e) { Log.Write("kill rescue: " + e.Message); }
    }

    static bool Installed => File.Exists(Paths.ConfigFile) || File.Exists(Paths.ConfigFile + ".bak");
    static bool ExeOk => new FileInfo(Paths.InstalledExe) is { Exists: true, Length: > 1_000_000 };

    /// Запускается каждые 5 минут. Обычно всё в порядке, и копия сразу закрывается.
    public static void Run()
    {
        if (!Installed) return;
        if (ExeOk && File.Exists(Paths.ConfigFile) && Updater.CoreRunning()) return;
        // Возможно, прямо сейчас идёт установка, или служба вот-вот поднимется сама (её задача повторяется каждую минуту).
        Thread.Sleep(ExeOk && File.Exists(Paths.ConfigFile) ? 150_000 : 20_000);
        using var mutex = new Mutex(false, @"Global\SafeKidsUpdater");
        try { if (!mutex.WaitOne(0)) return; } catch (AbandonedMutexException) { }
        try { Repair(); }
        catch (Exception e) { Log.Write("rescue: " + e); }
        finally { mutex.ReleaseMutex(); }
    }

    static void Repair()
    {
        if (!Installed) return;
        var done = new List<string>();
        if (!ExeOk) { RestoreExe(); done.Add("файл программы"); }
        if (!File.Exists(Paths.ConfigFile) && Store.Recover<AppConfig>(Paths.ConfigFile)) done.Add("настройки");
        if (Updater.CoreRunning() && done.Count == 0) return;

        // Флаг «stop» живёт несколько секунд; если он остался после обрыва, служба из-за него не запустится.
        if (File.Exists(Paths.StopFile) && (done.Count > 0 || DateTime.UtcNow - File.GetLastWriteTimeUtc(Paths.StopFile) > TimeSpan.FromMinutes(5)))
            File.Delete(Paths.StopFile);
        Log.Write("rescue: restoring " + string.Join(", ", done));
        Start();
        if (!WaitCore(60) && !done.Contains("файл программы"))
        {
            // Файл на месте, но программа не запускается: ставим исправную копию.
            Installer.StopAgents();
            try { RestoreExe(); } finally { try { File.Delete(Paths.StopFile); } catch { } }
            done.Add("файл программы");
            Start();
            WaitCore(60);
        }
        bool ok = Updater.CoreRunning();
        Log.Write($"rescue: core running = {ok}");
        var what = done.Count == 0 ? "" : $" Восстановлено: {string.Join(" и ", done)}.";
        Updater.NotifyParents(ok
            ? $"🛟 {App.Title} на компьютере не работал, спасательная копия его вернула (версия {Updater.CurrentText}).{what}"
            : $"❗ {App.Title} на компьютере не работает, и спасательная копия не смогла его запустить. Блокировка сейчас может не действовать.");
    }

    static void RestoreExe()
    {
        Copy(Environment.ProcessPath!, Paths.InstalledExe);
        Log.Write("rescue: exe restored, version " + Updater.CurrentText);
    }

    static void Start()
    {
        try { Installer.RegisterTasks(); } catch (Exception e) { Log.Write("rescue tasks: " + e.Message); }
        Installer.StartAll();
    }

    static bool WaitCore(int seconds)
    {
        for (int i = 0; i < seconds; i++) { if (Updater.CoreRunning()) return true; Thread.Sleep(1000); }
        return false;
    }

    public static string TaskXml() => Updater.TaskXml()
        .Replace("проверка обновлений", "спасательная копия")
        .Replace("<Delay>PT2M</Delay>", "<Delay>PT1M</Delay>")
        .Replace("<Interval>PT10M</Interval>", "<Interval>PT5M</Interval>")
        .Replace($"\"{Paths.InstalledExe}\"", $"\"{Exe}\"")
        .Replace("--update", "--rescue");
}
