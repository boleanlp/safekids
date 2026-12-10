using System.Security.Cryptography;
using System.Text.Json;

namespace SafeKids;

public class AppConfig
{
    public string BotToken { get; set; } = "";
    public List<long> ParentChatIds { get; set; } = new();
    public string PinHash { get; set; } = "";
    public string PinSalt { get; set; } = "";
    public List<string> ChildUsers { get; set; } = new();
    public string Schedule { get; set; } = "пн-пт 15:00-19:00; сб,вс 10:00-20:00";
    public int PinUnlockMinutes { get; set; } = 60;
}

public class AppState
{
    public DateTime GrantUntilUtc { get; set; }
    public DateTime ForceLockUntilUtc { get; set; }
    public long TelegramOffset { get; set; }
}

public static class Paths
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SafeKids");
    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string StateFile => Path.Combine(DataDir, "state.json");
    public static string StopFile => Path.Combine(DataDir, "stop");
    public static string LogFile => Path.Combine(DataDir, "log.txt");
    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SafeKids");
    public static string InstalledExe => Path.Combine(InstallDir, "SafeKids.exe");
}

public static class Store
{
    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static T Load<T>(string path) where T : new()
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? new T();
        }
        catch (Exception e) { Log.Write("load " + path + ": " + e.Message); }
        return new T();
    }

    public static void Save<T>(string path, T obj)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(obj, Opt));
        File.Move(tmp, path, true);
    }
}

public static class Pin
{
    public static (string hash, string salt) Make(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return (Convert.ToBase64String(Hash(pin, salt)), Convert.ToBase64String(salt));
    }

    public static bool Check(AppConfig c, string pin)
    {
        if (string.IsNullOrEmpty(c.PinHash) || string.IsNullOrEmpty(pin)) return false;
        try
        {
            var h = Hash(pin, Convert.FromBase64String(c.PinSalt));
            return CryptographicOperations.FixedTimeEquals(h, Convert.FromBase64String(c.PinHash));
        }
        catch { return false; }
    }

    static byte[] Hash(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, 100_000, HashAlgorithmName.SHA256, 32);
}

public static class Log
{
    static readonly object L = new();
    public static void Write(string m)
    {
        try
        {
            lock (L)
            {
                Directory.CreateDirectory(Paths.DataDir);
                var f = Paths.LogFile;
                if (File.Exists(f) && new FileInfo(f).Length > 1_000_000) File.Delete(f);
                File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.UserName}] {m}\r\n");
            }
        }
        catch { }
    }
}
