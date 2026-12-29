using System.Text;
using System.Text.Json;

namespace SafeKids;

/// Связь с родителем и забота о надёжности: сообщения о выключении и включении, пропущенные команды,
/// отчёт за неделю, лимит просьб, перерывы для глаз, сохранность места в книгах, журнал, присмотр за задачами.
public partial class CoreService
{
    // ---------- запуск ----------

    SeenInfo seen = new();
    bool justStarted = true;

    void StartCare()
    {
        seen = Store.Load<SeenInfo>(Paths.SeenFile);
        history = Store.Load<List<DayStat>>(Paths.HistoryFile);
        CheckCrash();
    }

    /// Файл running остаётся, только если прошлый запуск службы оборвался. Если компьютер с тех пор
    /// не перезагружался, значит, упала сама программа.
    void CheckCrash()
    {
        var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        try
        {
            if (File.Exists(Paths.RunningFile) &&
                DateTime.TryParse(File.ReadAllText(Paths.RunningFile), null, System.Globalization.DateTimeStyles.RoundtripKind, out var old) &&
                Math.Abs((boot - old).TotalMinutes) < 2)
            {
                Log.Write("previous core run ended unexpectedly");
                QueueNotice($"⚠️ {App.Title} на компьютере неожиданно закрылся и сам запустился снова. Настройки на месте. Если это повторяется, пришлите мне журнал: /log");
            }
            File.WriteAllText(Paths.RunningFile, boot.ToString("o"));
        }
        catch (Exception e) { Log.Write("running mark: " + e.Message); }
    }

    // ---------- сообщения родителю, которые нельзя потерять ----------

    readonly List<(long chat, string text)> notices = new();
    DateTime nextNoticeTry = DateTime.MinValue;

    /// Отправить всем родителям (кроме except). Если интернета нет, попробуем позже.
    void QueueNotice(string text, long except = 0)
    {
        lock (notices)
        {
            foreach (var chat in cfg.ParentChatIds.Where(c => c != except)) notices.Add((chat, text));
            while (notices.Count > 100) notices.RemoveAt(0);
        }
        nextNoticeTry = DateTime.MinValue;
    }

    /// Отдельно от главного цикла: пока Telegram не отвечает, кнопки у ребёнка должны работать.
    async Task NoticeLoop()
    {
        while (!exiting)
        {
            try { await FlushNotices(); } catch (Exception e) { Log.Write("notices: " + e.Message); }
            await Task.Delay(500);
        }
    }

    async Task FlushNotices()
    {
        if (!HasBot || DateTime.UtcNow < nextNoticeTry) return;
        while (true)
        {
            (long chat, string text) n;
            lock (notices) { if (notices.Count == 0) return; n = notices[0]; }
            try { await Bot().Send(n.chat, n.text); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
            {
                Log.Write("notice: " + e.Message);
                nextNoticeTry = DateTime.UtcNow.AddMinutes(1);
                return;
            }
            catch (Exception e) { Log.Write("notice refused: " + e.Message); } // Telegram отказал (бот удалён в этом чате) — не повторяем
            lock (notices) notices.Remove(n);
        }
    }

    // ---------- выключение и возвращение на связь ----------

    static readonly TimeSpan OfflineAfter = TimeSpan.FromMinutes(5);
    DateTime shutdownUtc = DateTime.MinValue;

    async Task CheckShutdown()
    {
        // Выключение отменили или это была ложная тревога: компьютер работает дальше.
        if (seen.Shutdown && shutdownUtc != DateTime.MinValue && (DateTime.UtcNow - shutdownUtc).TotalMinutes > 2 && DateTime.UtcNow - seen.LastUtc < TimeSpan.FromSeconds(60))
        {
            shutdownUtc = DateTime.MinValue;
            seen.Shutdown = false;
            SaveSeen();
        }
        if (Sys.ShuttingDown) await ShuttingDown();
    }

    /// Компьютер выключается обычным образом: сразу пишем родителю, на это есть пара секунд.
    async Task ShuttingDown()
    {
        if (seen.Shutdown) return;
        seen.Shutdown = true;
        shutdownUtc = DateTime.UtcNow;
        SaveSeen();
        SaveState();
        Log.Write("computer is shutting down");
        await SendNow($"🌙 Компьютер выключается ({ChildName}). Пока он выключен, я не смогу отвечать и выполнять команды.");
    }

    void SaveSeen()
    {
        try { Store.SaveQuick(Paths.SeenFile, seen); } catch (Exception e) { Log.Write("seen: " + e.Message); }
    }

    void MarkSeen()
    {
        seen.LastUtc = DateTime.UtcNow;
        justStarted = false;
        SaveSeen();
    }

    /// Был ли перерыв в связи: компьютер выключали, он спал или пропадал интернет.
    bool Returning()
    {
        if (seen.LastUtc == default) return false; // первый запуск этой версии
        var gap = DateTime.UtcNow - seen.LastUtc;
        return gap > OfflineAfter || (seen.Shutdown && (justStarted || gap > TimeSpan.FromSeconds(45)));
    }

    /// Сообщаем, сколько не было связи и какие команды пришли за это время. Сами команды не выполняем:
    /// родитель отправлял их давно, и сейчас они могут быть уже не нужны.
    async Task WelcomeBack(Tg bot, JsonElement first)
    {
        tg = bot;
        var from = seen.LastUtc;
        bool clean = seen.Shutdown;
        var missed = new List<string>();
        var fresh = new List<JsonElement>();
        var batch = first;
        while (batch.GetArrayLength() > 0)
        {
            foreach (var u in batch.EnumerateArray())
            {
                st.TelegramOffset = u.Long("update_id") + 1;
                try { if (!await Missed(u, missed)) fresh.Add(u.Clone()); }
                catch (Exception e) { Log.Write("missed: " + e.Message); }
            }
            SaveState();
            // Связь снова пропала: сообщаем о том, что уже получили, иначе эти команды исчезнут молча.
            try { batch = await bot.GetUpdates(st.TelegramOffset, 0); }
            catch (Exception e) { Log.Write("missed: " + e.Message); break; }
        }
        seen.Shutdown = false;
        shutdownUtc = DateTime.MinValue;
        var now = DateTime.UtcNow;
        Log.Write($"back online after {(now - from).TotalMinutes:0} min, missed commands: {missed.Count}");
        string Moment(DateTime utc) => Local(utc).Date == Local(now).Date ? Hm(utc) : Local(utc).ToString("dd.MM HH:mm");
        var text = $"💻 Компьютер снова на связи ({ChildName}). " +
                   $"{(clean ? "Был выключен" : "Был выключен, спал или остался без интернета")} {LongText((int)Math.Round((now - from).TotalMinutes))}: с {Moment(from)} до {Hm(now)}.";
        if (missed.Count > 0)
            text += "\n\nЗа это время пришло (я ничего из этого не выполнил):\n" + string.Join("\n", missed.TakeLast(15)) + "\n\nЕсли ещё нужно, отправьте снова.";
        QueueNotice(text);
        foreach (var u in fresh)
            try { await Handle(u); } catch (Exception e) { Log.Write("handle: " + e.Message); }
    }

    /// true — сообщение пришло, пока компьютера не было; false — его надо обработать как обычно.
    async Task<bool> Missed(JsonElement u, List<string> missed)
    {
        if (u.TryGetProperty("callback_query", out var cq))
        {
            long c = cq.Long("message", "chat", "id");
            if (!IsParent(c)) return true;
            try { await tg.Answer(cq.Str("id"), "Компьютер был выключен"); } catch { } // старые нажатия Telegram уже не принимает
            missed.Add("• нажатие кнопки под сообщением: " + ButtonName(cq.Str("data") ?? ""));
            return true;
        }
        if (!u.TryGetProperty("message", out var msg)) return true;
        long chat = msg.Long("chat", "id");
        if (!IsParent(chat)) return true;
        if (msg.TryGetProperty("document", out _)) return false; // книга — не команда, добавляем
        var sent = DateTimeOffset.FromUnixTimeSeconds(msg.Long("date")).UtcDateTime;
        if (tg.ServerNow - sent < TimeSpan.FromSeconds(60)) return false; // отправлено только что, уже после включения
        var text = (msg.Str("text") ?? "").Trim();
        if (text.Length == 0) return true;
        if (text.StartsWith("/pin", StringComparison.OrdinalIgnoreCase))
        {
            try { await tg.Delete(chat, msg.Long("message_id")); } catch (Exception e) { Log.Write("delete pin msg: " + e.Message); }
            text = "/pin (сообщение с PIN я удалил)";
        }
        missed.Add($"• {Hm(sent - tg.ServerOffset)} — {(text.Length > 60 ? text[..60] + "…" : text)}");
        return true;
    }

    static string ButtonName(string data)
    {
        var p = data.Split(':');
        return p[0] switch
        {
            "g" when p.Length > 1 => $"+{p[1]} мин",
            "d" => "«Отказать»",
            "ul" => "«Снять блокировку»",
            "pg" => "засчитать страницу",
            "bk" => "список книг",
            _ => "расписание",
        };
    }

    static string LongText(int minutes) =>
        minutes >= 48 * 60 ? $"{minutes / 1440} дн. {minutes % 1440 / 60} ч" : MinText(Math.Max(1, minutes));

    // ---------- просьбы о времени ----------

    static string Times(int n) => $"{n} {(n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? "раза" : "раз")}";

    string AsksOverText() => cfg.AsksPerDay == 0 ? "Сейчас это выключено родителем." : $"На сегодня это всё. Завтра снова будет {Times(cfg.AsksPerDay)}.";

    async Task AsksCommand(long chat, string arg)
    {
        if (!int.TryParse(arg, out int n) || n < 0 || n > 50)
        {
            await tg.Send(chat, $"🔔 Ребёнок может просить время {Times(cfg.AsksPerDay)} в день. Сегодня просьб: {st.AsksToday}.\nИзменить: /asks 3 (0 — совсем нельзя)", Tg.ParentKeyboard);
            return;
        }
        cfg.AsksPerDay = n;
        SaveConfig();
        lastStatusKey = "";
        await tg.Send(chat, n == 0 ? "✅ Просьбы о времени выключены." : $"✅ Ребёнок может просить время {Times(n)} в день.", Tg.ParentKeyboard);
    }

    // ---------- глаза ----------

    DateTime breakUntilUtc = DateTime.MinValue, lastBreakUtc = DateTime.MinValue;

    /// Перерыв для глаз: 20 секунд не тратят баланс. Не чаще раза в 5 минут, чтобы на этом нельзя было выгадать время.
    void StartBreak()
    {
        var now = DateTime.UtcNow;
        if ((now - lastBreakUtc).TotalMinutes < 5) return;
        lastBreakUtc = now;
        breakUntilUtc = now.AddSeconds(20);
    }

    async Task EyesCommand(long chat, string arg)
    {
        const string help = "Изменить:\n/eyes перерыв 20 — напоминать каждые 20 минут (0 — не напоминать)\n/eyes свет 19:00 — с какого времени тёплый свет\n/eyes свет выкл — без тёплого света";
        var p = arg.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool changed = false;
        if (p.Length == 2 && p[0].StartsWith("перерыв") && int.TryParse(p[1], out int m) && (m == 0 || m is >= 5 and <= 180)) { cfg.BreakEveryMinutes = m; changed = true; }
        else if (p.Length == 2 && p[0] == "свет" && p[1] is "выкл" or "off" or "нет") { cfg.NightLight = false; changed = true; }
        else if (p.Length == 2 && p[0] == "свет" && p[1] is "вкл" or "on" or "да") { cfg.NightLight = true; changed = true; }
        else if (p.Length == 2 && p[0] == "свет" && ParseHm(p[1]) is int t && t >= 12 * 60) { cfg.NightLight = true; cfg.NightFrom = Schedule.Hm(t); changed = true; }
        else if (p.Length > 0) { await tg.Send(chat, "❗ Не понял.\n" + help); return; }
        if (changed) { SaveConfig(); lastStatusKey = ""; }
        await tg.Send(chat, (changed ? "✅ Сохранено.\n" : "") +
            $"👀 Перерыв для глаз: {(cfg.BreakEveryMinutes == 0 ? "не напоминаю" : $"напоминаю каждые {cfg.BreakEveryMinutes} мин, на 20 секунд. Время на это не тратится")}.\n" +
            $"🌙 Тёплый свет: {(cfg.NightLight ? $"с {cfg.NightFrom} до 7:00" : "выключен")}.\n\n{help}", Tg.ParentKeyboard);
    }

    // ---------- отчёт за неделю ----------

    List<DayStat> history = new();

    DayStat TodayStat() => new()
    {
        Day = st.Day, Spent = SpentMinutes, Gift = st.GiftMinutes, Grant = st.GrantMinutes,
        Total = DateTime.TryParse(st.Day, out var d) ? cfg.Limits[Schedule.DayIndex(d.DayOfWeek)] + st.GiftMinutes + (st.ReadDay == st.Day ? st.ReadMinutesToday : 0) : 0,
        ReadMinutes = st.ReadDay == st.Day ? st.ReadMinutesToday : 0,
        ReadPages = st.ReadDay == st.Day ? st.ReadPagesToday : 0,
        ReadWords = st.ReadDay == st.Day ? st.ReadWordsToday : 0,
        Asks = st.AsksToday, AsksGranted = st.AsksGranted,
    };

    /// Запоминаем закончившийся день (вызывается при смене даты, до обнуления счётчиков).
    void SaveHistory()
    {
        history.RemoveAll(h => h.Day == st.Day);
        history.Add(TodayStat());
        history = history.OrderBy(h => h.Day, StringComparer.Ordinal).TakeLast(60).ToList();
        try { Store.Save(Paths.HistoryFile, history); } catch (Exception e) { Log.Write("history: " + e.Message); }
    }

    static string DayKey(DateTime d) => d.ToString("yyyy-MM-dd");

    /// В воскресенье после конца разрешённых часов. Если компьютер был выключен — при следующем включении.
    void WeeklyReport(DateTime nowUtc)
    {
        if (!HasBot) return;
        var local = Local(nowUtc);
        int di = Schedule.DayIndex(local.DayOfWeek);
        var monday = local.Date.AddDays(-di);
        bool ready = di == 6 && (HoursEndTodayUtc(nowUtc) is DateTime end ? nowUtc >= end : local.Hour >= 20);
        var week = ready ? monday : monday.AddDays(-7);
        if (st.WeekReport == DayKey(week)) return;
        st.WeekReport = DayKey(week);
        SaveState();
        if (WeekText(week) is string text) QueueNotice(text);
    }

    string WeekNow()
    {
        RollDay(DateTime.UtcNow);
        var local = Local(DateTime.UtcNow);
        return WeekText(local.Date.AddDays(-Schedule.DayIndex(local.DayOfWeek))) ?? "На этой неделе пока нет данных.";
    }

    List<DayStat> WeekDays(DateTime monday)
    {
        string a = DayKey(monday), b = DayKey(monday.AddDays(7));
        var all = history.Where(h => h.Day != st.Day).ToList();
        if (st.Day.Length > 0) all.Add(TodayStat());
        return all.Where(h => string.CompareOrdinal(h.Day, a) >= 0 && string.CompareOrdinal(h.Day, b) < 0).ToList();
    }

    /// null — за эту неделю нет данных.
    string WeekText(DateTime monday)
    {
        var days = WeekDays(monday);
        if (days.Count == 0) return null;
        int spent = days.Sum(d => d.Spent);
        var sb = new StringBuilder();
        sb.Append($"📅 Неделя {monday:dd.MM}–{monday.AddDays(6):dd.MM} ({ChildName})\n\n");
        sb.Append($"⏱ За компьютером: {MinText(spent)}");
        if (days.Count > 1) sb.Append($", в среднем {MinText((int)Math.Round((double)spent / days.Count))} в день");
        sb.Append(".\n");
        var before = WeekDays(monday.AddDays(-7));
        if (before.Count == 7 && days.Count == 7)
        {
            int diff = spent - before.Sum(d => d.Spent);
            sb.Append(diff == 0 ? "Столько же, сколько неделей раньше.\n" : $"На {MinText(Math.Abs(diff))} {(diff > 0 ? "больше" : "меньше")}, чем неделей раньше.\n");
        }
        int pages = days.Sum(d => d.ReadPages);
        sb.Append(pages == 0 ? "📖 Чтения вслух не было.\n" : $"📖 Прочитано вслух: {pages} стр., {days.Sum(d => d.ReadWords)} слов, заработано {MinText(days.Sum(d => d.ReadMinutes))}.\n");
        int asks = days.Sum(d => d.Asks);
        sb.Append(asks == 0 ? "🔔 Просьб о времени не было.\n" : $"🔔 Просьб о времени: {asks}, одобрено {days.Sum(d => d.AsksGranted)}.\n");
        int gift = days.Sum(d => d.Gift), grant = days.Sum(d => d.Grant);
        if (gift > 0) sb.Append($"🎁 Добавлено вами: {MinText(gift)}.\n");
        if (grant > 0) sb.Append($"🔓 Открыто вне расписания: {MinText(grant)}.\n");
        sb.Append("\nПо дням:\n");
        foreach (var d in days)
            sb.Append($"{Schedule.Short[Schedule.DayIndex(DateTime.Parse(d.Day).DayOfWeek)]}: {MinText(d.Spent)}" + (d.ReadPages > 0 ? $", чтение {d.ReadPages} стр." : "") + "\n");
        return sb.ToString().TrimEnd();
    }

    // ---------- место в книгах ----------

    Dictionary<string, ProgressMark> marks = new();

    void SetProgress(BookInfo b, int next, bool save = true)
    {
        st.BookProgress[b.Id] = next;
        marks[b.Id] = new ProgressMark { Title = b.Title, Next = next };
        SaveMarks();
        if (save) SaveState();
    }

    void RemoveProgress(BookInfo b)
    {
        st.BookProgress.Remove(b.Id);
        marks.Remove(b.Id);
        SaveMarks();
        SaveState();
    }

    void SaveMarks()
    {
        try { Store.Save(Paths.ProgressFile, marks); } catch (Exception e) { Log.Write("progress copy: " + e.Message); }
    }

    /// При запуске сверяем место в книгах с отдельной копией. Если оно сбилось — возвращаем и пишем родителю почему.
    void CheckProgress()
    {
        marks = Store.Load<Dictionary<string, ProgressMark>>(Paths.ProgressFile);
        var state = Store.ResultOf(Paths.StateFile);
        string why = state is Store.LoadResult.Lost or Store.LoadResult.Restored
            ? "файл с данными был повреждён, обычно так бывает, когда компьютер выключают из розетки"
            : state == Store.LoadResult.Missing ? "файл с данными пропал" : "данные на диске оказались старее, чем нужно";
        var fixedBooks = new List<string>();
        foreach (var (id, m) in marks)
        {
            int cur = st.BookProgress.TryGetValue(id, out var n) ? n : 0;
            if (cur >= m.Next) continue;
            st.BookProgress[id] = m.Next;
            fixedBooks.Add($"• «{m.Title}»: сбилось на стр. {cur + 1}, вернул на стр. {m.Next + 1}");
        }
        if (fixedBooks.Count > 0)
        {
            SaveState();
            Log.Write("book places restored: " + string.Join("; ", fixedBooks));
            QueueNotice($"🔖 Место в книгах сбилось: {why}. Я всё вернул:\n" + string.Join("\n", fixedBooks));
        }
        else if (state == Store.LoadResult.Lost && marks.Count == 0 && books.Count > 0)
        {
            Log.Write("book places lost");
            QueueNotice($"❗ Место в книгах сбросилось на первую страницу: {why}. Копии не нашлось. Верните нужную страницу командой /page, например: /page 1 37");
        }
        if (Store.ResultOf(ReadingPaths.BooksIndex) == Store.LoadResult.Lost)
            QueueNotice("❗ Список книг пропал: файл был повреждён. Пришлите книги ещё раз, место в них сохранится.");

        // Первый запуск этой версии или запись, сделанная старой версией: обновляем копию.
        bool changed = false;
        foreach (var b in books)
            if (st.BookProgress.TryGetValue(b.Id, out var next) && (!marks.TryGetValue(b.Id, out var m) || m.Next != next))
            { marks[b.Id] = new ProgressMark { Title = b.Title, Next = next }; changed = true; }
        if (changed) SaveMarks();
    }

    // ---------- журнал ----------

    async Task LogCommand(long chat)
    {
        int sent = 0;
        foreach (var (file, name, what) in LogFiles())
        {
            var data = LogTail(file);
            if (data == null) continue;
            try { await tg.SendDocument(chat, name, data, what); sent++; }
            catch (Exception e) { Log.Write("send log: " + e.Message); }
        }
        if (sent == 0) await tg.Send(chat, "Не удалось отправить журнал. Попробуйте ещё раз чуть позже.");
    }

    IEnumerable<(string file, string name, string what)> LogFiles()
    {
        yield return (Paths.LogFile, "log-core.txt", $"Журнал службы, версия {Updater.CurrentText}");
        foreach (var user in cfg.ChildUsers)
            yield return (Sys.ChildLog(user), $"log-{user}.txt", $"Журнал экрана ребёнка ({user})");
    }

    /// Последние 300 КБ журнала вместе с предыдущей частью, без токена бота.
    byte[] LogTail(string file)
    {
        try
        {
            var text = "";
            foreach (var f in new[] { Paths.OldLogFile(file), file })
            {
                var info = new FileInfo(f);
                // Файл в профиле ребёнка он может подменить ссылкой — такие не читаем.
                if (!info.Exists || info.LinkTarget != null) continue;
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length > 300_000) fs.Seek(-300_000, SeekOrigin.End);
                using var r = new StreamReader(fs, Encoding.UTF8);
                text += r.ReadToEnd();
            }
            if (text.Length == 0) return null;
            if (text.Length > 300_000) text = text[^300_000..];
            if (cfg.BotToken.Length > 0) text = text.Replace(cfg.BotToken, "(токен скрыт)");
            return Encoding.UTF8.GetBytes(text);
        }
        catch (Exception e) { Log.Write("read log: " + e.Message); return null; }
    }

    // ---------- присмотр за задачами Windows ----------

    DateTime nextTaskCheck = DateTime.UtcNow.AddMinutes(3);
    bool tasksWarned;

    /// Служба следит, чтобы задачи автозапуска и обновления не удалили и не выключили;
    /// обновление в свою очередь следит, чтобы работала служба (Updater.Guard).
    void GuardTasks()
    {
        if (DateTime.UtcNow < nextTaskCheck) return;
        nextTaskCheck = DateTime.UtcNow.AddMinutes(10);
        // Первый раз — через 3 минуты после запуска: раз служба работает, версия исправна.
        try { Rescue.Keep(refresh: true); } catch (Exception e) { Log.Write("rescue copy: " + e.Message); }
        try
        {
            if (Installer.TasksHealthy()) { tasksWarned = false; return; }
            Log.Write("scheduled tasks are broken, registering again");
            Installer.RegisterTasks();
            if (!tasksWarned) QueueNotice($"🛠 На компьютере были удалены или выключены задачи автозапуска {App.Title}. Я их восстановил. Если это сделали не вы, проверьте, кто знает пароль администратора.");
            tasksWarned = true;
        }
        catch (Exception e) { Log.Write("guard tasks: " + e.Message); }
    }
}
