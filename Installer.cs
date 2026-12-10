using System.Diagnostics;
using System.DirectoryServices.AccountManagement;
using System.Security.Principal;
using System.Text;

namespace SafeKids;

public static class Installer
{
    public const string TaskName = "SafeKids";

    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool IsInstalled => File.Exists(Paths.ConfigFile);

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

            Store.Save(Paths.ConfigFile, cfg);
            var state = Store.Load<AppState>(Paths.StateFile);
            if (telegramOffset > state.TelegramOffset) state.TelegramOffset = telegramOffset;
            Store.Save(Paths.StateFile, state);

            // Программа ребёнка работает от его имени и должна записывать состояние в эту папку.
            Sys.Run("icacls", $"\"{Paths.DataDir}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q");

            RegisterTasks();
            Log.Write("installed for: " + string.Join(", ", cfg.ChildUsers));
        }
        finally
        {
            try { File.Delete(Paths.StopFile); } catch { }
        }
        // Если ребёнок уже вошёл в систему, запускаем программу у него сразу.
        Sys.Run("schtasks", $"/Run /TN {TaskName}");
    }

    /// Задачи планировщика: программа у ребёнка при входе и проверка обновлений от SYSTEM.
    public static void RegisterTasks()
    {
        CreateTask(TaskName, TaskXml(), "автозапуска");
        CreateTask(Updater.TaskName, Updater.TaskXml(), "обновлений");
    }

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
  <RegistrationInfo><Description>SafeKids: блокировка компьютера по расписанию</Description></RegistrationInfo>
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
}
