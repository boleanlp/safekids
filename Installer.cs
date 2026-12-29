using System.Diagnostics;
using System.DirectoryServices.AccountManagement;
using System.Security.Principal;
using System.Text;

namespace SafeKids;

public static class Installer
{
    public const string TaskName = "SafeKids";
    public const string CoreTaskName = "SafeKidsCore";

    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool IsInstalled => Store.Recover<AppConfig>(Paths.ConfigFile) || File.Exists(Paths.OldConfigFile);

    const string SYSTEM = "*S-1-5-18", ADMINS = "*S-1-5-32-544", USERS = "*S-1-5-32-545";

    /// Переносит настройки из старого места (до 0.3) в закрытую папку и выставляет права.
    public static void MigrateData()
    {
        Directory.CreateDirectory(Paths.PrivateDir);
        Directory.CreateDirectory(Paths.PublicDir);
        Directory.CreateDirectory(Paths.InboxDir);
        foreach (var (oldF, newF) in new[] { (Paths.OldConfigFile, Paths.ConfigFile), (Paths.OldStateFile, Paths.StateFile) })
        {
            if (!File.Exists(oldF)) continue;
            if (!File.Exists(newF)) File.Move(oldF, newF);
            else File.Delete(oldF);
            Log.Write("migrated " + oldF);
        }
        SecureDataDir();
    }

    /// Права на C:\ProgramData\SafeKids:
    ///  - всё, кроме public и inbox: только SYSTEM и администраторы (ребёнок не видит токен, PIN и расписание);
    ///  - public: ребёнок может только читать статус;
    ///  - inbox: ребёнок может только создавать файлы-запросы, но не читать их.
    public static void SecureDataDir()
    {
        var d = Paths.DataDir;
        // Файлы, созданные старой версией от имени ребёнка, принадлежат ему — владелец может вернуть себе доступ.
        Sys.Run("icacls", $"\"{d}\" /setowner {ADMINS} /T /C /Q");
        Sys.Run("icacls", $"\"{d}\" /reset /T /C /Q");
        var (code, output) = Sys.Run("icacls", $"\"{d}\" /inheritance:r /grant:r {SYSTEM}:(OI)(CI)F {ADMINS}:(OI)(CI)F {USERS}:(RX) /C /Q");
        if (code != 0) throw new Exception("Не удалось защитить папку настроек: " + output.Trim());
        Sys.Run("icacls", $"\"{Paths.PublicDir}\" /grant {USERS}:(OI)(CI)(RX) /C /Q");
        Sys.Run("icacls", $"\"{Paths.InboxDir}\" /grant {USERS}:(WD,X) {USERS}:(OI)(IO)(W) /C /Q");
    }

    /// Учётные записи Windows на этом компьютере: (имя, администратор ли).
    public static List<(string name, bool admin)> LocalUsers()
    {
        var res = new List<(string, bool)>();
        try
        {
            using var ctx = new PrincipalContext(ContextType.Machine);
            var admins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var g = GroupPrincipal.FindByIdentity(ctx, IdentityType.Sid, "S-1-5-32-544");
                if (g != null) foreach (var m in g.GetMembers(true)) admins.Add(m.SamAccountName);
            }
            catch (Exception e) { Log.Write("admins: " + e.Message); }
            using var searcher = new PrincipalSearcher(new UserPrincipal(ctx) { Enabled = true });
            foreach (var p in searcher.FindAll())
            {
                var sid = p.Sid?.Value ?? "";
                // пропускаем встроенные учётки (Администратор, Гость, DefaultAccount, WDAGUtilityAccount)
                if (sid.EndsWith("-500") || sid.EndsWith("-501") || sid.EndsWith("-503") || sid.EndsWith("-504")) continue;
                res.Add((p.SamAccountName, admins.Contains(p.SamAccountName)));
            }
        }
        catch (Exception e)
        {
            Log.Write("users: " + e.Message);
            var skip = new[] { "Public", "Default", "Default User", "All Users" };
            foreach (var d in Directory.GetDirectories(@"C:\Users"))
            {
                var n = Path.GetFileName(d);
                if (!skip.Contains(n, StringComparer.OrdinalIgnoreCase)) res.Add((n, false));
            }
        }
        return res.OrderBy(r => r.Item1).ToList();
    }

    /// Мягко останавливает запущенные копии (через файл stop), затем добивает оставшиеся.
    public static void StopAgents()
    {
        Directory.CreateDirectory(Paths.DataDir);
        File.WriteAllText(Paths.StopFile, "stop");
        var self = Environment.ProcessId;
        for (int i = 0; i < 10; i++)
        {
            if (!Process.GetProcessesByName("SafeKids").Any(p => p.Id != self)) break;
            Thread.Sleep(500);
        }
        foreach (var p in Process.GetProcessesByName("SafeKids").Where(p => p.Id != self))
        {
            try { p.Kill(); p.WaitForExit(3000); } catch (Exception e) { Log.Write("kill: " + e.Message); }
        }
        try { File.Delete(Paths.RunningFile); } catch { } // остановили сами, это не сбой
        Sys.ClearTaskManagerPolicyForLoadedUsers();
    }

    public static void Install(AppConfig cfg, long telegramOffset)
    {
        StopAgents();
        try
        {
            Directory.CreateDirectory(Paths.InstallDir);
            var self = Environment.ProcessPath!;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(Paths.InstalledExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, Paths.InstalledExe, true);

            MigrateData();
            Store.Save(Paths.ConfigFile, cfg);
            var state = Store.Load<AppState>(Paths.StateFile);
            if (telegramOffset > state.TelegramOffset) state.TelegramOffset = telegramOffset;
            Store.Save(Paths.StateFile, state);

            SecureDataDir();

            RegisterTasks();
            Log.Write("installed for: " + string.Join(", ", cfg.ChildUsers));
        }
        finally
        {
            try { File.Delete(Paths.StopFile); } catch { }
        }
        StartAll();
    }

    /// Запускает службу (она сама откроет программу у ребёнка, если он уже вошёл).
    public static void StartAll()
    {
        Sys.Run("schtasks", $"/Run /TN {CoreTaskName}");
        Sys.Run("schtasks", $"/Run /TN {TaskName}");
    }

    /// Задачи планировщика: программа у ребёнка при входе и проверка обновлений от SYSTEM.
    public static void RegisterTasks()
    {
        try { MigrateData(); } catch (Exception e) { Log.Write("migrate: " + e.Message); }
        CreateTask(CoreTaskName, CoreTaskXml(), "службы");
        CreateTask(TaskName, TaskXml(), "автозапуска");
        CreateTask(Updater.TaskName, Updater.TaskXml(), "обновлений");
        try { Rescue.Keep(); CreateTask(Rescue.TaskName, Rescue.TaskXml(), "спасательной копии"); }
        catch (Exception e) { Log.Write("rescue: " + e.Message); } // без неё программа тоже работает
    }

    /// Все задачи на месте и включены.
    public static bool TasksHealthy() => new[] { CoreTaskName, TaskName, Updater.TaskName, Rescue.TaskName }.All(name =>
    {
        var (code, xml) = Sys.Run("schtasks", $"/Query /TN {name} /XML", quiet: true);
        int settings = xml.IndexOf("<Settings>", StringComparison.Ordinal);
        return code == 0 && (settings < 0 || !xml[settings..].Contains("<Enabled>false</Enabled>"));
    });

    static void CreateTask(string name, string xmlText, string what)
    {
        var xml = Path.Combine(Path.GetTempPath(), $"safekids-{name}.xml");
        File.WriteAllText(xml, xmlText, Encoding.Unicode);
        var (code, output) = Sys.Run("schtasks", $"/Create /TN {name} /XML \"{xml}\" /F");
        try { File.Delete(xml); } catch { }
        if (code != 0) throw new Exception($"Не удалось создать задачу {what}: " + output.Trim());
    }

    public static void Uninstall()
    {
        Sys.Run("schtasks", $"/Delete /TN {Rescue.TaskName} /F"); // первой, иначе вернёт удалённое
        Rescue.Stop();
        Sys.Run("schtasks", $"/Delete /TN {CoreTaskName} /F");
        Sys.Run("schtasks", $"/Delete /TN {TaskName} /F");
        Sys.Run("schtasks", $"/Delete /TN {Updater.TaskName} /F");
        StopAgents();
        try { Directory.Delete(Paths.DataDir, true); } catch (Exception e) { Log.Write("rm data: " + e.Message); }
        // exe может быть запущен прямо сейчас, поэтому удаляем его после выхода.
        Process.Start(new ProcessStartInfo("cmd.exe",
            $"/c ping 127.0.0.1 -n 4 > nul & rmdir /s /q \"{Paths.InstallDir}\"")
        { CreateNoWindow = true, UseShellExecute = false });
    }

    static string TaskXml() => $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>{App.Title}: блокировка компьютера по расписанию</Description></RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Repetition><Interval>PT1M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author"><GroupId>S-1-5-32-545</GroupId><RunLevel>LeastPrivilege</RunLevel></Principal>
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
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec><Command>"{Paths.InstalledExe}"</Command><Arguments>--agent</Arguments></Exec>
  </Actions>
</Task>
""";

    /// Служба: от имени SYSTEM, при загрузке и каждую минуту (если вдруг остановилась).
    static string CoreTaskXml() => $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>{App.Title}: служба (расписание, Telegram, защита)</Description></RegistrationInfo>
  <Triggers>
    <BootTrigger>
      <Enabled>true</Enabled>
      <Repetition><Interval>PT1M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
    </BootTrigger>
    <TimeTrigger>
      <Enabled>true</Enabled>
      <StartBoundary>2025-01-01T00:00:00</StartBoundary>
      <Repetition><Interval>PT1M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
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
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec><Command>"{Paths.InstalledExe}"</Command><Arguments>--core</Arguments></Exec>
  </Actions>
</Task>
""";
}
