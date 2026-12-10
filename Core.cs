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
    /// Часовой пояс, выбранный при установке. Ребёнок может сменить пояс в Windows, но на расписание это не влияет.
    public string TimeZoneId { get; set; } = "";

    // Чтение вслух
    public bool ReadingEnabled { get; set; } = true;
    /// Сколько засчитанных слов дают награду (условная страница).
    public int ReadWordsPerUnit { get; set; } = 200;
    public int ReadMinutesPerUnit { get; set; } = 5;
    public int ReadDailyCapMinutes { get; set; } = 60;
    /// Какая доля слов страницы должна совпасть, %.
    public int ReadMatchPercent { get; set; } = 60;
    /// До скольких можно читать и тратить копилку (копилка обнуляется в полночь).
    public string ReadUntil { get; set; } = "22:00";
    /// Можно ли тратить копилку, когда родитель заблокировал компьютер через бот.
    public bool ReadSpendDuringLock { get; set; } = false;
}

/// То, что служба сообщает программе ребёнка (папка public, доступна только для чтения).
public class AgentStatus
{
    public DateTime UpdatedUtc { get; set; }
    public List<string> ChildUsers { get; set; } = new();
    public bool Locked { get; set; }
    public string Info { get; set; } = "";
    public DateTime? UntilUtc { get; set; }
    public string UntilText { get; set; } = "";
    public bool HasBot { get; set; }
    public string Version { get; set; } = "";
    public List<AgentEvent> Events { get; set; } = new();
    public ReadingStatus Reading { get; set; }
}

public class AgentEvent
{
    public long Id { get; set; }
    public string User { get; set; }
    public string Text { get; set; } = "";
    /// Ответ на страницу чтения: книга, страница и засчитана ли.
    public string Book { get; set; }
    public int Page { get; set; }
    public bool? Ok { get; set; }
}

/// Запрос от программы ребёнка к службе (папка inbox, ребёнок может только создавать файлы).
public class InboxRequest
{
    public string Kind { get; set; } = "";
    public string User { get; set; } = "";
    public int Minutes { get; set; }
    public string Pin { get; set; } = "";
    // чтение
    public string Book { get; set; }
    public int Page { get; set; }
    public List<RecWord> Words { get; set; }
}

public class AppState
{
    public DateTime GrantUntilUtc { get; set; }
    public DateTime ForceLockUntilUtc { get; set; }
    public long TelegramOffset { get; set; }
    // чтение: счётчики за день (по часовому поясу из настроек)
    public string ReadDay { get; set; } = "";
    public int ReadBank { get; set; }
    public int ReadMinutesToday { get; set; }
    public int ReadWordsToday { get; set; }
    public int ReadPagesToday { get; set; }
    public int ReadSavedMinutes { get; set; }
    /// Книга → следующая непрочитанная страница.
    public Dictionary<string, int> BookProgress { get; set; } = new();
}

public static class Paths
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SafeKids");
    /// Настройки и состояние: доступны только SYSTEM и администраторам.
    public static string PrivateDir => Path.Combine(DataDir, "private");
    public static string ConfigFile => Path.Combine(PrivateDir, "config.json");
    public static string StateFile => Path.Combine(PrivateDir, "state.json");
    /// Старое место (до 0.3): папка была открыта на запись всем пользователям.
    public static string OldConfigFile => Path.Combine(DataDir, "config.json");
    public static string OldStateFile => Path.Combine(DataDir, "state.json");
    /// Статус для программы ребёнка: только чтение.
    public static string PublicDir => Path.Combine(DataDir, "public");
    public static string StatusFile => Path.Combine(PublicDir, "status.json");
    /// Запросы от программы ребёнка: только создание файлов.
    public static string InboxDir => Path.Combine(DataDir, "inbox");
    /// Пока открыто окно настроек и идёт подключение телефона, служба не читает сообщения бота.
    public static string PairingFile => Path.Combine(DataDir, "pairing");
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
    static bool local;
    static string LocalLog => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SafeKids", "log.txt");

    public static void Write(string m)
    {
        try
        {
            lock (L)
            {
                // Программа ребёнка не может писать в общую папку — пишет журнал в свой профиль.
                if (!local)
                {
                    try { Append(Paths.LogFile, m); return; }
                    catch (UnauthorizedAccessException) { local = true; }
                }
                Append(LocalLog, m);
            }
        }
        catch { }
    }

    static void Append(string f, string m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        if (File.Exists(f) && new FileInfo(f).Length > 1_000_000) File.Delete(f);
        File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.UserName}] {m}\r\n");
    }
}
