namespace SafeKids;

// Части, которым нужна Windows, заменены заглушками.
public static class Installer { public static void MigrateData() { } public static bool TasksHealthy() => true; public static void RegisterTasks() { } }
public static class Updater { public const string CurrentText = "test"; public static string RequestFile => Path.Combine(Paths.DataDir, "update-request"); }
public static class Sessions { public static List<(int, string)> Active() => new(); public static bool AgentRunning(int s) => true; public static bool Launch(int s, string e, string a) => true; }
public static class Sys
{
    public static bool ShuttingDown = false;
    public static (int, string) Run(string f, string a, bool quiet = false) => (0, "");
    public static string ChildLog(string user) => Path.Combine(Paths.DataDir, "child-log.txt");
}
public static class VoskNative { public static bool Ready = true; public static Task Download() => Task.CompletedTask; }
public static class TinyNative { public static bool Ready = true; public static Task Download() => Task.CompletedTask; }
public static class Rescue { public static void Keep(bool refresh = false) { } }
