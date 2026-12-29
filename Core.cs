using System.Security.Cryptography;
using System.Text.Json;

namespace SafeKids;

public static class App
{
    /// Название для людей: окна, сообщения бота. Внутренние имена (папки, exe, задачи, репозиторий) остались
    /// прежними, «SafeKids»: иначе обновление с 0.5.1 на компьютере ребёнка не нашло бы настройки и само себя.
    public const string Title = "Kids Time Control";
}

public class AppConfig
{
    public string BotToken { get; set; } = "";
    public List<long> ParentChatIds { get; set; } = new();
    public string PinHash { get; set; } = "";
    public string PinSalt { get; set; } = "";
    public List<string> ChildUsers { get; set; } = new();
    /// Разрешённые часы: когда вообще можно пользоваться компьютером.
    public string Schedule { get; set; } = "пн-пт 14:30-21:00; сб,вс 11:00-21:00";
    /// Закрытые отрезки внутри разрешённых часов (тренировки, кружки). Тот же формат, пусто = нет.
    public string Closed { get; set; } = "";
    /// Лимит минут на день, по дням недели (пн..вс). null = старые настройки, заполняется при загрузке.
    public int[] Limits { get; set; }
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

    /// Сколько раз в день ребёнок может отправить родителю просьбу о времени.
    public int AsksPerDay { get; set; } = 3;

    // Забота о глазах
    /// Через сколько минут напоминать о перерыве (0 = не напоминать).
    public int BreakEveryMinutes { get; set; } = 20;
    /// Тёплый свет вечером и ночью.
    public bool NightLight { get; set; } = true;
    public string NightFrom { get; set; } = "19:00";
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
    // Общий баланс времени на сегодня
    /// Сколько минут осталось на сегодня (лимит + чтение + подарки − потрачено).
    public int LeftMinutes { get; set; }
    /// Идёт ли сейчас «игровое» время (ребёнок нажал «Начать»).
    public bool Session { get; set; }
    /// Можно ли сейчас нажать «Начать».
    public bool CanStart { get; set; }
    /// Сколько минут всего доступно сегодня (для солнца на главном экране).
    public int TotalMinutes { get; set; }
    /// До скольких сейчас можно по разрешённым часам ("" — сейчас закрыто).
    public string HoursUntilText { get; set; } = "";
    public int AsksLeft { get; set; }
    public int AsksPerDay { get; set; }
    public int BreakEveryMinutes { get; set; }
    public bool NightLight { get; set; }
    /// Начало тёплого света, минуты от полуночи.
    public int NightFromMinutes { get; set; }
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
    /// Чем распознано: tiny или vosk (для журнала).
    public string Engine { get; set; }
}

public class AppState
{
    public DateTime GrantUntilUtc { get; set; }
    public DateTime ForceLockUntilUtc { get; set; }
    public long TelegramOffset { get; set; }
    // общий баланс: счётчики за день (по часовому поясу из настроек)
    public string Day { get; set; } = "";
    public double SpentSeconds { get; set; }
    public int GiftMinutes { get; set; }
    /// Ребёнок нажал «Начать», время идёт.
    public bool Session { get; set; }
    public DateTime LastAccountUtc { get; set; }
    /// День, за который уже отправлен вечерний отчёт.
    public string ReportDay { get; set; } = "";
    // чтение: счётчики за день (по часовому поясу из настроек)
    public string ReadDay { get; set; } = "";
    public int ReadBank { get; set; }
    public int ReadMinutesToday { get; set; }
    public int ReadWordsToday { get; set; }
    public int ReadPagesToday { get; set; }
    /// Книга → следующая непрочитанная страница.
    public Dictionary<string, int> BookProgress { get; set; } = new();
    // просьбы о времени за день
    public int AsksToday { get; set; }
    public int AsksGranted { get; set; }
    /// Минуты, открытые вне расписания (подарком или PIN) за день.
    public int GrantMinutes { get; set; }
    /// Понедельник недели, за которую уже отправлен отчёт.
    public string WeekReport { get; set; } = "";
}

/// Итог одного дня для недельного отчёта.
public class DayStat
{
    public string Day { get; set; } = "";
    public int Spent { get; set; }
    public int Total { get; set; }
    public int ReadMinutes { get; set; }
    public int ReadPages { get; set; }
    public int ReadWords { get; set; }
    public int Gift { get; set; }
    public int Grant { get; set; }
    public int Asks { get; set; }
    public int AsksGranted { get; set; }
}

/// Когда служба последний раз была на связи с Telegram.
public class SeenInfo
{
    public DateTime LastUtc { get; set; }
    /// Компьютер выключался обычным образом, родитель об этом уже знает.
    public bool Shutdown { get; set; }
}

/// Место в книге: отдельная копия на случай, если state.json пропадёт.
public class ProgressMark
{
    public string Title { get; set; } = "";
    public int Next { get; set; }
}

public static class Paths
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SafeKids");
    /// Настройки и состояние: доступны только SYSTEM и администраторам.
    public static string PrivateDir => Path.Combine(DataDir, "private");
    public static string ConfigFile => Path.Combine(PrivateDir, "config.json");
    public static string StateFile => Path.Combine(PrivateDir, "state.json");
    public static string HistoryFile => Path.Combine(PrivateDir, "history.json");
    public static string ProgressFile => Path.Combine(PrivateDir, "progress.json");
    public static string SeenFile => Path.Combine(PrivateDir, "seen.json");
    /// Есть, пока служба работает. Остался после её запуска = прошлый раз она упала.
    public static string RunningFile => Path.Combine(PrivateDir, "running");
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
    /// Предыдущая часть журнала.
    public static string OldLogFile(string log) => Path.ChangeExtension(log, ".old.txt");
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

    /// Копия последнего удачно сохранённого файла.
    static string Backup(string path) => path + ".bak";

    public enum LoadResult { Ok, Missing, Restored, Lost }

    /// Чем закончилось последнее чтение каждого файла (чтобы сообщить родителю о потере данных).
    public static readonly Dictionary<string, LoadResult> Results = new();

    static T Done<T>(string path, LoadResult r, T value) { lock (Results) Results[path] = r; return value; }

    public static LoadResult ResultOf(string path) { lock (Results) return Results.TryGetValue(path, out var r) ? r : LoadResult.Missing; }

    /// Читает файл. Если он повреждён (например, компьютер выключили из розетки) — берёт резервную копию,
    /// чтобы не потерять место в книгах, потраченное время и настройки.
    public static T Load<T>(string path) where T : new()
    {
        bool exists = File.Exists(path);
        if (exists && TryRead(path, out T main))
        {
            if (!File.Exists(Backup(path))) WriteBackup(path, JsonSerializer.Serialize(main, Opt));
            return Done(path, LoadResult.Ok, main);
        }
        if (File.Exists(Backup(path)) && TryRead(Backup(path), out T copy))
        {
            Log.Write("restored from backup: " + path);
            try { WriteDurable(path, JsonSerializer.Serialize(copy, Opt)); } catch (Exception e) { Log.Write("repair " + path + ": " + e.Message); }
            return Done(path, LoadResult.Restored, copy);
        }
        if (exists) Log.Write("data lost, starting empty: " + path);
        return Done(path, exists ? LoadResult.Lost : LoadResult.Missing, new T());
    }

    /// Файл на месте? Если он пропал, а копия цела — возвращает его из копии.
    public static bool Recover<T>(string path) where T : new()
    {
        if (File.Exists(path)) return true;
        if (!File.Exists(Backup(path))) return false;
        Load<T>(path);
        return File.Exists(path);
    }

    static bool TryRead<T>(string path, out T value)
    {
        value = default;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                value = JsonSerializer.Deserialize<T>(File.ReadAllText(path));
                if (value != null) return true;
                Log.Write("load " + path + ": empty");
                return false;
            }
            // Файл может быть ненадолго занят (антивирус): это не повреждение, пробуем ещё раз.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 5) { Thread.Sleep(200); }
            catch (Exception e) { Log.Write("load " + path + ": " + e.Message); return false; }
        }
    }

    /// Надёжное сохранение: данные сразу попадают на диск, рядом остаётся резервная копия.
    public static void Save<T>(string path, T obj)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(obj, Opt);
        WriteDurable(path, json);
        WriteBackup(path, json);
    }

    static void WriteBackup(string path, string json)
    {
        try { WriteDurable(Backup(path), json); }
        catch (Exception e) { Log.Write("backup " + path + ": " + e.Message); }
    }

    static void WriteDurable(string path, string json)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            fs.Write(System.Text.Encoding.UTF8.GetBytes(json));
            fs.Flush(true); // без этого после отключения питания файл может оказаться пустым
        }
        File.Move(tmp, path, true);
    }

    /// Для статуса: он пишется каждые несколько секунд и не нужен после перезагрузки.
    public static void SaveQuick<T>(string path, T obj)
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
    public static string LocalLog => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SafeKids", "log.txt");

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
        if (File.Exists(f) && new FileInfo(f).Length > 1_000_000) File.Move(f, Paths.OldLogFile(f), true);
        File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.UserName}] {m}\r\n");
    }
}
