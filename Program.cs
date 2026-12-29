using System.ComponentModel;
using System.Diagnostics;

namespace SafeKids;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // Экран ребёнка рисуется сам и масштабируется под монитор; окна настроек — обычные, их растягивает Windows.
        Application.SetHighDpiMode(args.Contains("--agent") ? HighDpiMode.SystemAware : HighDpiMode.DpiUnawareGdiScaled);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) => Log.Write("ui error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);

        if (args.Contains("--agent")) { RunAgent(); return; }

        // Служба: запускается планировщиком от имени SYSTEM.
        if (args.Contains("--core"))
        {
            if (Installer.IsAdmin()) new CoreService().Run();
            return;
        }

        // Автообновление: запускается планировщиком от имени SYSTEM.
        if (args.Contains("--update") || args.Contains("--post-update"))
        {
            if (!Installer.IsAdmin()) return;
            if (args.Contains("--update")) Updater.RunScheduled();
            else Updater.PostUpdate(args.SkipWhile(a => a != "--post-update").Skip(1).FirstOrDefault() ?? "?");
            return;
        }

        // Спасательная копия: своя задача планировщика, свой файл.
        if (args.Contains("--rescue"))
        {
            if (Installer.IsAdmin()) Rescue.Run();
            return;
        }

        // Проверка распознавания на этом компьютере: --speech-test запись.wav результат.txt
        if (args.Contains("--speech-test"))
        {
            if (args.Length >= 3) File.WriteAllText(args[2], SpeechListener.Test(args[1]));
            return;
        }

        // Проверка обновления из файла (только от администратора).
        if (args.Contains("--install-file"))
        {
            if (Installer.IsAdmin()) Updater.InstallFile(args.SkipWhile(a => a != "--install-file").Skip(1).FirstOrDefault() ?? "");
            return;
        }

        // Присмотр за только что установленной версией: запускает прежняя версия из отдельного файла.
        if (args.Contains("--watch-update"))
        {
            if (Installer.IsAdmin() && args.Length >= 3) Updater.WatchUpdate(args[1], args[2], args.ElementAtOrDefault(3));
            return;
        }

        // Настройка и удаление — только от администратора (родителя).
        if (!Installer.IsAdmin())
        {
            try
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!, string.Join(" ", args)) { UseShellExecute = true, Verb = "runas" });
            }
            catch (Win32Exception)
            {
                MessageBox.Show("Для настройки Kids Time Control нужен пароль администратора (родителя).", App.Title);
            }
            return;
        }

        // Перенос настроек из старой версии в закрытую папку.
        if (File.Exists(Paths.OldConfigFile))
            try { Installer.MigrateData(); } catch (Exception e) { Log.Write("migrate: " + e.Message); }

        // Даже администратор (или ребёнок, узнавший пароль Windows) должен знать PIN родителя.
        if (args.Contains("--uninstall"))
        {
            if (!PinPrompt.Ask("удалить Kids Time Control")) return;
            Installer.Uninstall();
            MessageBox.Show("Kids Time Control удалён.", App.Title);
            return;
        }

        if (!PinPrompt.Ask("открыть настройки")) return;
        Application.Run(new SetupForm());
    }

    static void RunAgent()
    {
        int session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        using var mutex = new Mutex(true, Sessions.AgentMutexName(session), out bool first);
        if (!first) return;
        if (File.Exists(Paths.StopFile)) return;
        // Статус пишет служба. Нет статуса — служба ещё не запустилась, она сама запустит нас позже.
        var status = AgentContext.ReadStatus();
        if (status == null) return;
        if (!status.ChildUsers.Any(u => string.Equals(u, Environment.UserName, StringComparison.OrdinalIgnoreCase))) return;
        Application.Run(new AgentContext(status));
    }
}
