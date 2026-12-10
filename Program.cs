using System.ComponentModel;
using System.Diagnostics;

namespace SafeKids;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.DpiUnawareGdiScaled);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) => Log.Write("ui error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);

        if (args.Contains("--agent")) { RunAgent(); return; }

        // Автообновление: запускается планировщиком от имени SYSTEM.
        if (args.Contains("--update") || args.Contains("--post-update"))
        {
            if (!Installer.IsAdmin()) return;
            if (args.Contains("--update")) Updater.RunScheduled();
            else Updater.PostUpdate(args.SkipWhile(a => a != "--post-update").Skip(1).FirstOrDefault() ?? "?");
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
                MessageBox.Show("Для настройки SafeKids нужен пароль администратора (родителя).", "SafeKids");
            }
            return;
        }

        // Даже администратор (или ребёнок, узнавший пароль Windows) должен знать PIN родителя.
        if (args.Contains("--uninstall"))
        {
            if (!PinPrompt.Ask("удалить SafeKids")) return;
            Installer.Uninstall();
            MessageBox.Show("SafeKids удалён.", "SafeKids");
            return;
        }

        if (!PinPrompt.Ask("открыть настройки")) return;
        Application.Run(new SetupForm());
    }

    static void RunAgent()
    {
        using var mutex = new Mutex(true, @"Local\SafeKidsAgent", out bool first);
        if (!first) return;
        if (File.Exists(Paths.StopFile) || !File.Exists(Paths.ConfigFile)) return;
        var cfg = Store.Load<AppConfig>(Paths.ConfigFile);
        if (!cfg.ChildUsers.Any(u => string.Equals(u, Environment.UserName, StringComparison.OrdinalIgnoreCase))) return;
        Application.Run(new AgentContext(cfg));
    }
}
