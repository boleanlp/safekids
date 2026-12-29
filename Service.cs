using System.Text.Json;

namespace SafeKids;

/// Служба SafeKids. Работает от имени SYSTEM: хранит настройки, решает, когда блокировать,
/// общается с Telegram и запускает программу блокировки в сеансе ребёнка.
/// Ребёнок не может ни остановить её, ни прочитать или изменить её файлы.
public partial class CoreService
{
    AppConfig cfg;
    DateTime cfgStamp;
    Schedule sched;
    AppState st;
    TimeZoneInfo tz = TimeZoneInfo.Local;
    Tg tg;
    string tgToken;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly List<AgentEvent> events = new();
    long eventId = DateTime.UtcNow.Ticks / 10_000_000; // растёт и после перезапуска службы
    readonly Dictionary<string, DateTime> lastRequest = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, string> pendingRequests = new();
    int requestCounter;
    int pinFailures;
    DateTime pinBlockedUntilUtc = DateTime.MinValue;
    readonly Dictionary<int, DateTime> lastLaunch = new();
    DateTime lastAgentCheck = DateTime.MinValue;
    string lastStatusKey = "";
    DateTime lastStatusWrite = DateTime.MinValue;
    string tzWarnedFor;
    volatile bool exiting;

    bool HasBot => !string.IsNullOrWhiteSpace(cfg.BotToken) && cfg.ParentChatIds.Count > 0;

    public void Run()
    {
        using var mutex = new Mutex(true, @"Global\SafeKidsCore", out bool first);
        if (!first) return;
        try { Installer.MigrateData(); } catch (Exception e) { Log.Write("migrate: " + e.Message); }
        if (File.Exists(Paths.StopFile) || !Store.Recover<AppConfig>(Paths.ConfigFile)) return;
        LoadConfig();
        st = Store.Load<AppState>(Paths.StateFile);
        Log.Write($"core started {Updater.CurrentText}, tz {tz.Id}");
        StartCare();
        StartReading();
        _ = Task.Run(BotLoop);
        _ = Task.Run(NoticeLoop);
        while (!exiting)
        {
            try { Tick().GetAwaiter().GetResult(); }
            catch (Exception e) { Log.Write("core tick: " + e); }
            Thread.Sleep(1000);
        }
        try { File.Delete(Paths.RunningFile); } catch { }
        Log.Write("core stopped");
    }

    void LoadConfig()
    {
        cfgStamp = File.GetLastWriteTimeUtc(Paths.ConfigFile);
        cfg = Store.Load<AppConfig>(Paths.ConfigFile);
        sched = Schedule.Parse(cfg.Schedule, out var err);
        if (sched == null) { Log.Write("bad schedule: " + err); sched = new Schedule(); } // ошибка = всё закрыто (есть PIN)
        if (string.IsNullOrEmpty(cfg.TimeZoneId))
        {
            TimeZoneInfo.ClearCachedData();
            cfg.TimeZoneId = TimeZoneInfo.Local.Id;
            try { SaveConfig(); } catch (Exception e) { Log.Write("save tz: " + e.Message); }
        }
        try { tz = TimeZoneInfo.FindSystemTimeZoneById(cfg.TimeZoneId); }
        catch { tz = TimeZoneInfo.Local; }
        LoadTimeModel();
    }

    void SaveConfig()
    {
        Store.Save(Paths.ConfigFile, cfg);
        cfgStamp = File.GetLastWriteTimeUtc(Paths.ConfigFile);
    }

    void SaveState()
    {
        try { Store.Save(Paths.StateFile, st); } catch (Exception e) { Log.Write("save state: " + e.Message); }
    }

    // ---------- время (в часовом поясе из настроек, а не текущем поясе Windows) ----------

    DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);

    DateTime ToUtc(DateTime local)
    {
        try { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz); }
        catch { return DateTime.SpecifyKind(local - tz.BaseUtcOffset, DateTimeKind.Utc); }
    }

    string Hm(DateTime utc) => Local(utc).ToString("HH:mm");

    // ---------- состояние ----------

    (bool locked, DateTime? untilUtc) Evaluate(DateTime nowUtc)
    {
        if (st.ForceLockUntilUtc > nowUtc) return (true, null);
        var local = Local(nowUtc);
        DateTime? end = null;
        // Открыто, только пока ребёнок «играет»: до конца разрешённых часов или до конца баланса.
        if (st.Session && eff.IsAllowed(local))
        {
            var hoursEnd = ToUtc(eff.CurrentWindowEnd(local)!.Value);
            var balanceEnd = nowUtc.AddSeconds(LeftSeconds(nowUtc));
            if (balanceEnd > nowUtc) end = balanceEnd < hoursEnd ? balanceEnd : hoursEnd;
        }
        if (st.GrantUntilUtc > nowUtc && (end == null || st.GrantUntilUtc > end)) end = st.GrantUntilUtc;
        return end == null ? (true, null) : (false, end);
    }

    string LockedInfo()
    {
        var nowUtc = DateTime.UtcNow;
        var now = Local(nowUtc);
        // После ручной блокировки дальше действует обычное расписание: показываем, когда оно снова откроет.
        var from = st.ForceLockUntilUtc > nowUtc ? Local(st.ForceLockUntilUtc).AddSeconds(-1) : now;
        var next = eff.NextWindowStart(from);
        if (st.ForceLockUntilUtc > nowUtc)
            return next == null ? "Родитель заблокировал компьютер до конца дня" : $"Родитель заблокировал компьютер до конца дня. Откроется {Schedule.When(next.Value, now)}";
        return HoursLockedInfo(nowUtc);
    }

    DateTime Grant(int minutes)
    {
        var nowUtc = DateTime.UtcNow;
        st.ForceLockUntilUtc = DateTime.MinValue;
        var (locked, until) = Evaluate(nowUtc);
        var baseUtc = !locked && until != null ? until.Value : nowUtc;
        st.GrantUntilUtc = baseUtc.AddMinutes(minutes);
        st.GrantMinutes += minutes;
        SaveState();
        Log.Write($"grant {minutes} min, until {Hm(st.GrantUntilUtc)}");
        lastStatusKey = "";
        return Evaluate(DateTime.UtcNow).untilUtc ?? st.GrantUntilUtc;
    }

    /// Ручная блокировка из бота: до конца сегодняшнего дня (полночь по поясу из настроек),
    /// даже если по расписанию сегодня ещё есть время. Со следующего дня — снова по расписанию.
    DateTime ForceLock()
    {
        var nowUtc = DateTime.UtcNow;
        var endUtc = ToUtc(Local(nowUtc).Date.AddDays(1));
        st.GrantUntilUtc = DateTime.MinValue;
        st.ForceLockUntilUtc = endUtc;
        st.Session = false;
        SaveState();
        Log.Write("force lock until " + endUtc.ToString("o"));
        lastStatusKey = "";
        return endUtc;
    }

    static readonly object UnlockButton = new { inline_keyboard = new[] { new[] { Tg.Btn("🔓 Снять блокировку", "ul") } } };

    /// Снимает ручную блокировку, ничего не добавляя: дальше действуют расписание и остаток минут.
    string Unlock()
    {
        var nowUtc = DateTime.UtcNow;
        RollDay(nowUtc);
        if (!ForceLocked(nowUtc)) return "Блокировки сейчас нет.";
        st.ForceLockUntilUtc = DateTime.MinValue;
        SaveState();
        lastStatusKey = "";
        Log.Write("force lock removed via telegram");
        Emit(null, "Родитель снял блокировку.");
        var left = $"Осталось на сегодня {LeftMinutes(nowUtc)} мин";
        return "🔓 Блокировка снята, минуты не добавлены. " +
            (!InHours(nowUtc) ? $"Сейчас закрыто по расписанию. {HoursLockedInfo(nowUtc)}. {left}."
             : LeftSeconds(nowUtc) > 0 ? $"{left}: ребёнок может нажать «Начать»."
             : "Но время на сегодня закончилось: добавить можно через /give 30.");
    }

    void Emit(string user, string text)
    {
        events.Add(new AgentEvent { Id = ++eventId, User = user, Text = text });
        if (events.Count > 30) events.RemoveAt(0);
        lastStatusKey = "";
    }

    // ---------- главный цикл ----------

    async Task Tick()
    {
        await gate.WaitAsync();
        try
        {
            if (File.Exists(Paths.StopFile) || !Store.Recover<AppConfig>(Paths.ConfigFile)) { exiting = true; return; }
            if (File.GetLastWriteTimeUtc(Paths.ConfigFile) != cfgStamp) { LoadConfig(); Log.Write("config reloaded"); lastStatusKey = ""; }
            CheckTimeZone();
            AccountTime(DateTime.UtcNow);
            await ProcessInbox();
            await CheckShutdown();
            EveningReport(DateTime.UtcNow);
            WeeklyReport(DateTime.UtcNow);
            WriteStatus();
        }
        finally { gate.Release(); }

        if ((DateTime.UtcNow - lastAgentCheck).TotalSeconds >= 3)
        {
            lastAgentCheck = DateTime.UtcNow;
            EnsureAgents();
        }
        GuardTasks();
    }

    void CheckTimeZone()
    {
        TimeZoneInfo.ClearCachedData();
        var current = TimeZoneInfo.Local.Id;
        if (current == cfg.TimeZoneId || current == tzWarnedFor) return;
        tzWarnedFor = current;
        Log.Write($"time zone changed in Windows: {current} (schedule uses {cfg.TimeZoneId})");
        QueueNotice($"⚠️ На компьютере сменили часовой пояс на «{TimeZoneInfo.Local.DisplayName}». На расписание это не влияет: {App.Title} считает время по поясу «{tz.DisplayName}». Если вы переехали, откройте настройки {App.Title} на компьютере и нажмите «Сохранить».");
    }

    void WriteStatus()
    {
        var nowUtc = DateTime.UtcNow;
        var (locked, until) = Evaluate(nowUtc);
        var status = new AgentStatus
        {
            ChildUsers = cfg.ChildUsers,
            Locked = locked,
            Info = locked ? LockedInfo() : "",
            UntilUtc = until,
            UntilText = until == null ? "" : Hm(until.Value),
            HasBot = HasBot,
            Version = Updater.CurrentText,
            Events = events,
            Reading = ReadingStatusNow(),
            LeftMinutes = LeftMinutes(nowUtc),
            Session = st.Session && !locked,
            CanStart = locked && StartBlocker(nowUtc) == null,
            TotalMinutes = TotalToday(nowUtc),
            HoursUntilText = eff.CurrentWindowEnd(Local(nowUtc))?.ToString("HH:mm") ?? "",
            AsksLeft = Math.Max(0, cfg.AsksPerDay - st.AsksToday),
            AsksPerDay = cfg.AsksPerDay,
            BreakEveryMinutes = cfg.BreakEveryMinutes,
            NightLight = cfg.NightLight,
            NightFromMinutes = ParseHm(cfg.NightFrom) ?? 19 * 60,
        };
        var key = JsonSerializer.Serialize(status);
        if (key == lastStatusKey && (nowUtc - lastStatusWrite).TotalSeconds < 5) return;
        status.UpdatedUtc = nowUtc;
        try
        {
            Store.SaveQuick(Paths.StatusFile, status);
            lastStatusKey = key;
            lastStatusWrite = nowUtc;
        }
        catch (Exception e) { Log.Write("status: " + e.Message); }
    }

    /// Если ребёнок закрыл программу блокировки (или она упала) — запускаем её снова в его сеансе.
    void EnsureAgents()
    {
        if (!File.Exists(Paths.InstalledExe)) return;
        try
        {
            foreach (var (session, user) in Sessions.Active())
            {
                if (!cfg.ChildUsers.Contains(user, StringComparer.OrdinalIgnoreCase)) continue;
                if (Sessions.AgentRunning(session)) continue;
                if (lastLaunch.TryGetValue(session, out var t) && (DateTime.UtcNow - t).TotalSeconds < 10) continue;
                lastLaunch[session] = DateTime.UtcNow;
                bool ok = Sessions.Launch(session, Paths.InstalledExe, "--agent");
                Log.Write($"agent missing in session {session} ({user}), launched: {ok}");
            }
        }
        catch (Exception e) { Log.Write("ensure agents: " + e.Message); }
    }

    async Task ProcessInbox()
    {
        if (!Directory.Exists(Paths.InboxDir)) return;
        var files = new DirectoryInfo(Paths.InboxDir).GetFiles().OrderBy(f => f.CreationTimeUtc).ToList();
        int handled = 0;
        foreach (var f in files)
        {
            InboxRequest req = null;
            try
            {
                if (handled < 20 && f.Length < 64 * 1024 && f.Extension == ".json")
                    req = JsonSerializer.Deserialize<InboxRequest>(File.ReadAllText(f.FullName));
            }
            catch (Exception e) { Log.Write("inbox read: " + e.Message); }
            try { f.Delete(); } catch { }
            if (req == null) continue;
            handled++;
            if (!cfg.ChildUsers.Contains(req.User ?? "", StringComparer.OrdinalIgnoreCase)) continue;
            if (req.Kind == "time") await RequestTime(req.User, req.Minutes is 15 or 30 or 60 ? req.Minutes : 30);
            else if (req.Kind == "pin") TryPin(req.User, req.Pin ?? "");
            else if (req.Kind == "read") HandleReading(req);
            else if (req.Kind is "askpage" or "heard") await HandlePageAsk(req, req.Kind == "askpage");
            else if (req.Kind == "start") StartSession(req.User);
            else if (req.Kind == "stop") StopSession(req.User);
            else if (req.Kind == "break") StartBreak();
            else if (req.Kind == "shutdown") await ShuttingDown();
        }
    }

    // ---------- запросы ребёнка ----------

    async Task RequestTime(string user, int minutes)
    {
        if (!HasBot) { Emit(user, "Telegram-бот не настроен. Компьютер может открыть родитель по PIN."); return; }
        if (lastRequest.TryGetValue(user, out var last) && (DateTime.UtcNow - last).TotalSeconds < 60)
        { Emit(user, "Уже отправлено родителю. Ждём ответа…"); return; }
        RollDay(DateTime.UtcNow);
        if (st.AsksToday >= cfg.AsksPerDay) { Emit(user, AsksOverText()); return; }
        lastRequest[user] = DateTime.UtcNow;
        int id = ++requestCounter;
        pendingRequests[id] = user;
        var (locked, until) = Evaluate(DateTime.UtcNow);
        string now = (locked ? "сейчас заблокировано" : $"сейчас открыто до {Hm(until!.Value)}") + $", баланс {LeftMinutes(DateTime.UtcNow)} мин";
        string text = $"🔔 {user} просит ещё {minutes} мин ({now}). Просьба {st.AsksToday + 1} из {cfg.AsksPerDay} за день.";
        var kb = new
        {
            inline_keyboard = new[]
            {
                new[] { Tg.Btn("+15 мин", $"g:15:{id}"), Tg.Btn("+30 мин", $"g:30:{id}"), Tg.Btn("+1 час", $"g:60:{id}") },
                new[] { Tg.Btn("❌ Отказать", $"d:{id}") }
            }
        };
        if (await SendNow(text, kb))
        {
            st.AsksToday++;
            SaveState();
            Emit(user, "Отправлено родителю. Ждём ответа…");
        }
        else { lastRequest.Remove(user); Emit(user, "Не получилось отправить. Проверь интернет."); }
    }

    void TryPin(string user, string pin)
    {
        if (DateTime.UtcNow < pinBlockedUntilUtc) { Emit(user, "Слишком много попыток. Подождите 5 минут."); return; }
        if (Pin.Check(cfg, pin))
        {
            pinFailures = 0;
            var until = Grant(cfg.PinUnlockMinutes);
            Emit(user, $"Открыто PIN-кодом до {Hm(until)}.");
            QueueNotice($"🔑 Компьютер {user} открыт PIN-кодом до {Hm(until)}.");
            return;
        }
        pinFailures++;
        Log.Write("wrong pin from " + user);
        if (pinFailures >= 5)
        {
            pinFailures = 0;
            pinBlockedUntilUtc = DateTime.UtcNow.AddMinutes(5);
            Emit(user, "Неверный PIN. Ввод заблокирован на 5 минут.");
            QueueNotice($"⚠️ Кто-то 5 раз ввёл неверный PIN на компьютере {user}.");
            return;
        }
        Emit(user, "Неверный PIN.");
    }

    /// Отправляет всем родителям сразу и ждёт результата. true — дошло хотя бы до одного.
    /// Служба в это время стоит, поэтому обычные сообщения идут через QueueNotice.
    async Task<bool> SendNow(string text, object markup = null)
    {
        if (!HasBot) return false;
        var bot = Bot();
        var sent = await Task.WhenAll(cfg.ParentChatIds.Select(async chat =>
        {
            try { await (markup == null ? bot.Send(chat, text) : bot.Send(chat, text, markup)); return true; }
            catch (Exception e) { Log.Write("send now: " + e.Message); return false; }
        }));
        return sent.Contains(true);
    }

    // ---------- Telegram ----------

    Tg Bot()
    {
        if (tg == null || tgToken != cfg.BotToken) { tgToken = cfg.BotToken; tg = new Tg(cfg.BotToken); commandsSet = false; }
        return tg;
    }

    bool commandsSet;

    static bool Pairing()
    {
        try { return File.Exists(Paths.PairingFile) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(Paths.PairingFile)).TotalMinutes < 15; }
        catch { return false; }
    }

    async Task BotLoop()
    {
        while (!exiting)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(cfg.BotToken) || Pairing()) { await Task.Delay(3000); continue; }
                var bot = Bot();
                if (!commandsSet)
                {
                    try { await bot.SetCommands(); commandsSet = true; }
                    catch (Exception e) when (e is not (HttpRequestException or TaskCanceledException)) { Log.Write("setMyCommands: " + e.Message); commandsSet = true; }
                }
                var updates = await bot.GetUpdates(st.TelegramOffset, Returning() ? 0 : 25);
                await gate.WaitAsync();
                try
                {
                    if (Returning()) { await WelcomeBack(bot, updates); MarkSeen(); continue; }
                    MarkSeen();
                    foreach (var u in updates.EnumerateArray())
                    {
                        st.TelegramOffset = u.Long("update_id") + 1;
                        SaveState();
                        try { await Handle(u); } catch (Exception e) { Log.Write("handle: " + e.Message); }
                    }
                }
                finally { gate.Release(); }
            }
            catch (Exception e)
            {
                Log.Write("bot: " + e.Message);
                await Task.Delay(15000);
            }
        }
    }

    bool IsParent(long chat) => cfg.ParentChatIds.Contains(chat);
    string ChildName => cfg.ChildUsers.Count == 0 ? "ребёнка" : string.Join(", ", cfg.ChildUsers);

    async Task Handle(JsonElement u)
    {
        tg = Bot();
        if (u.TryGetProperty("callback_query", out var cq))
        {
            long chat = cq.Long("message", "chat", "id");
            long msgId = cq.Long("message", "message_id");
            string cqId = cq.Str("id");
            string data = cq.Str("data") ?? "";
            string original = cq.Str("message", "text") ?? "";
            if (!IsParent(chat)) { await tg.Answer(cqId, "Нет доступа"); return; }
            var p = data.Split(':');
            if (p[0] == "g" && p.Length == 3 && int.TryParse(p[1], out int min) && int.TryParse(p[2], out int rid))
            {
                if (pendingRequests.Remove(rid, out var user)) st.AsksGranted++; // SaveState — внутри Gift
                var res = Gift(min, true, user);
                Emit(user, $"Родитель добавил {min} мин. {res}");
                await tg.Answer(cqId, "Готово");
                await tg.Edit(chat, msgId, $"{original}\n✅ +{min} мин. {res}");
            }
            else if (p[0] == "d" && p.Length == 2 && int.TryParse(p[1], out int rid2))
            {
                if (pendingRequests.Remove(rid2, out var user)) Emit(user, "В этот раз родитель ответил «нет».");
                await tg.Answer(cqId, "Отказано");
                await tg.Edit(chat, msgId, $"{original}\n❌ Отказано");
            }
            else if (p[0] == "ul")
            {
                var res = Unlock();
                await tg.Answer(cqId, "Готово");
                await tg.Edit(chat, msgId, $"{original}\n\n{res}");
            }
            else if (p[0] == "pg") await PageAskCallback(chat, msgId, cqId, original, p);
            else if (p[0] == "bk")
            {
                await tg.Answer(cqId, "");
                await BookCallback(chat, msgId, p);
            }
            else if (p[0] is "sd" or "st" or "sc" or "su" or "sb")
            {
                await tg.Answer(cqId, "");
                await ScheduleCallback(chat, msgId, p);
            }
            else await tg.Answer(cqId, "");
            return;
        }

        if (!u.TryGetProperty("message", out var msg)) return;
        long from = msg.Long("chat", "id");
        string text = (msg.Str("text") ?? "").Trim();
        if (!IsParent(from))
        {
            await tg.Send(from, "Этот бот уже подключён к другому родителю.");
            return;
        }
        if (msg.TryGetProperty("document", out var document)) { await ImportBook(from, document); return; }
        await Command(from, text, msg.Long("message_id"));
    }

    async Task Command(long chat, string text, long messageId)
    {
        string lower = text.ToLowerInvariant();
        string cmd = lower.Split(' ', 2)[0];
        string arg = text.Contains(' ') ? text.Split(' ', 2)[1].Trim() : "";
        if (cmd.Contains('@')) cmd = cmd[..cmd.IndexOf('@')];

        if (lower.StartsWith("📊") || cmd == "/status")
            await tg.Send(chat, StatusText(), ForceLocked(DateTime.UtcNow) ? UnlockButton : Tg.ParentKeyboard);
        else if (cmd == "/unlock") await tg.Send(chat, Unlock(), Tg.ParentKeyboard);
        else if (lower.StartsWith("🔓") || cmd == "/open")
        {
            int min = 60;
            if (cmd == "/open" && arg.Length > 0 && (!int.TryParse(arg, out min) || min <= 0 || min > 24 * 60))
            { await tg.Send(chat, "Укажите минуты, например: /open 30"); return; }
            var res = Gift(min, true, null);
            Emit(null, $"Родитель открыл компьютер: +{min} мин. {res}");
            await tg.Send(chat, $"🔓 {ChildName}: +{min} мин. {res}", Tg.ParentKeyboard);
        }
        else if (cmd == "/give")
        {
            if (!int.TryParse(arg.Replace("мин", "").Trim(), out int min) || min <= 0 || min > 24 * 60)
            { await tg.Send(chat, "Укажите минуты, например: /give 30 — добавит 30 минут к сегодняшнему балансу."); return; }
            var res = Gift(min, false, null);
            Emit(null, $"Родитель добавил {min} мин. {res}");
            await tg.Send(chat, $"🎁 {ChildName}: +{min} мин. {res}", Tg.ParentKeyboard);
        }
        else if (cmd == "/limit") await LimitCommand(chat, arg);
        else if (cmd is "/closed" or "/training") await ClosedCommand(chat, arg);
        else if (cmd == "/readcap") await ReadCapCommand(chat, arg);
        else if (lower.StartsWith("🔒") || cmd == "/lock")
        {
            ForceLock();
            Emit(null, "Родитель заблокировал компьютер до конца дня.");
            var next = eff.NextWindowStart(Local(st.ForceLockUntilUtc).AddSeconds(-1));
            var when = next == null ? "" : $"\nДальше всё по расписанию: откроется {Schedule.When(next.Value, Local(DateTime.UtcNow))}.";
            await tg.Send(chat, $"🔒 Компьютер {ChildName} заблокирован до конца дня.{when}\n\nКниги вслух читать можно: место сохранится, а минуты за чтение заработают, только если вы сегодня снимете блокировку.\n" +
                "«Снять блокировку» вернёт всё как было, без новых минут. «🔓 Открыть на 1 час» снимет её и добавит час.", UnlockButton);
        }
        else if (lower.StartsWith("📅") || cmd is "/schedule" or "/hours")
        {
            awaitingTimes.Remove(chat);
            // Кнопка «📅 Расписание» присылает текст со словом «Расписание» — это не новое расписание.
            if (!cmd.StartsWith("/") || arg.Length == 0)
            {
                await tg.Send(chat, RulesText() + "\n\nКакие дни изменить в разрешённых часах? (лимит: /limit, тренировки: /closed)", DaysKeyboard());
                return;
            }
            await ReplaceSchedule(chat, arg);
        }
        else if (cmd == "/pin")
        {
            // Сообщение с PIN удаляем из переписки, чтобы его не увидели на телефоне.
            try { await tg.Delete(chat, messageId); } catch (Exception e) { Log.Write("delete pin msg: " + e.Message); }
            if (arg.Length < 4 || arg.Length > 12 || !arg.All(char.IsDigit))
            { await tg.Send(chat, "Отправьте новый PIN цифрами, от 4 до 12, например: /pin 4826"); return; }
            (cfg.PinHash, cfg.PinSalt) = Pin.Make(arg);
            try { SaveConfig(); }
            catch (Exception e) { await tg.Send(chat, "Не удалось сохранить PIN: " + e.Message); return; }
            Log.Write("pin changed via telegram");
            await tg.Send(chat, "✅ PIN изменён. Сообщение с PIN я удалил.", Tg.ParentKeyboard);
        }
        else if (lower.StartsWith("📖") || cmd == "/read")
            await ReadCommand(chat, cmd == "/read" ? arg : "");
        else if (cmd == "/books")
            await BooksCommand(chat);
        else if (cmd == "/page")
            await PageCommand(chat, arg);
        else if (cmd is "/week" or "/report") await tg.Send(chat, WeekNow(), Tg.ParentKeyboard);
        else if (cmd is "/asks" or "/requests") await AsksCommand(chat, arg);
        else if (cmd is "/eyes" or "/eye") await EyesCommand(chat, arg);
        else if (cmd == "/log") await LogCommand(chat);
        else if (cmd == "/update")
        {
            try { File.WriteAllText(Updater.RequestFile, DateTime.UtcNow.ToString("o")); }
            catch (Exception e) { await tg.Send(chat, "Не удалось запросить обновление: " + e.Message); return; }
            // Запускаем проверку сразу, не дожидаясь 10-минутного расписания.
            _ = Task.Run(() => { try { Sys.Run("schtasks.exe", "/Run /TN SafeKidsUpdate"); } catch (Exception e) { Log.Write("run update task: " + e.Message); } });
            await tg.Send(chat, $"🔄 Сейчас версия {Updater.CurrentText}. Проверяю обновления, ответ придёт через минуту-другую.", Tg.ParentKeyboard);
        }
        else if (awaitingTimes.TryGetValue(chat, out int mask) && !text.StartsWith("/"))
        {
            var times = Schedule.ParseTimes(text, out var err);
            if (times == null)
            {
                await tg.Send(chat, "❗ Не понял время. Напишите, например: 15:00-19:00 или 14:00-16:00, 18:00-20:00. Или «закрыто».");
                return;
            }
            awaitingTimes.Remove(chat);
            var ns = sched.Clone();
            ns.SetDays(mask, times);
            if (!await SaveSchedule(chat, ns)) return;
            await tg.Send(chat, ScheduleText("✅ Сохранено. Расписание:") + "\n\nИзменить ещё?", DaysKeyboard());
        }
        else if (!text.StartsWith("/") && Schedule.Parse(text, out _) != null)
        {
            await ReplaceSchedule(chat, text);
        }
        else
        {
            await tg.Send(chat,
                App.Title + " — управление компьютером " + ChildName + ".\n\n" +
                "📊 /status — что сейчас и сколько осталось\n" +
                "🎁 /give 30 — добавить 30 минут к сегодняшнему балансу\n" +
                "🔓 /open 30 — открыть прямо сейчас (+30 мин)\n" +
                "🔒 /lock — наказание: заблокировать до конца дня\n" +
                "🔓 /unlock — снять эту блокировку, не добавляя минут\n" +
                "📅 /hours — разрешённые часы (когда вообще можно)\n" +
                "⏳ /limit 3ч — сколько можно в день (/limit будни 3ч; выходные 4ч)\n" +
                "🏃 /closed вт,чт 17:00-18:30 — тренировки, компьютер закрыт\n" +
                "📖 /readcap 60 — максимум минут за чтение в день\n" +
                "🔑 /pin 1234 — сменить PIN родителя\n" +
                "📖 /read — чтение вслух: сколько прочитано, настройки\n" +
                "📚 /books — книги (новую книгу просто пришлите файлом .txt, .fb2 или .epub)\n" +
                "🔖 /page — с какой страницы продолжить книгу\n" +
                $"🔔 /asks {cfg.AsksPerDay} — сколько просьб о времени можно в день\n" +
                "👀 /eyes — перерывы для глаз и тёплый свет вечером\n" +
                "📅 /week — отчёт за неделю (сам приходит в воскресенье вечером)\n" +
                "🗒 /log — прислать журнал программы\n" +
                "🔄 /update — проверить обновление программы\n\n" +
                "Время тратится, только пока ребёнок нажал «Начать». Вечером придёт один отчёт за день.\n" +
                "Когда ребёнок попросит время, здесь появятся кнопки.", Tg.ParentKeyboard);
        }
    }

    // ---------- расписание из бота ----------

    readonly Dictionary<long, int> awaitingTimes = new();

    string ScheduleText(string title) => title.Replace("Расписание", "Разрешённые часы") + "\n" + sched.Describe() + $"\n\n⏳ Лимит: {LimitsText()}\n🏃 Тренировки: {ClosedText()}";

    static object DaysKeyboard()
    {
        object B(string t, int mask) => Tg.Btn(t, $"sd:{mask}");
        return new
        {
            inline_keyboard = new[]
            {
                new[] { B("пн", 1), B("вт", 2), B("ср", 4), B("чт", 8), B("пт", 16) },
                new[] { B("сб", 32), B("вс", 64) },
                new[] { B("Будни", 31), B("Выходные", 96), B("Все дни", 127) },
            }
        };
    }

    static object TimesKeyboard(int mask)
    {
        object T(string label, int a, int b) => Tg.Btn(label, $"st:{mask}:{a}:{b}");
        return new
        {
            inline_keyboard = new[]
            {
                new[] { T("15:00–19:00", 900, 1140), T("16:00–20:00", 960, 1200) },
                new[] { T("10:00–20:00", 600, 1200), T("09:00–21:00", 540, 1260) },
                new[] { T("Весь день", 0, 1440), Tg.Btn("🚫 Закрыто", $"sc:{mask}") },
                new[] { Tg.Btn("✏️ Своё время", $"su:{mask}"), Tg.Btn("⬅️ Назад", "sb") },
            }
        };
    }

    async Task ScheduleCallback(long chat, long msgId, string[] p)
    {
        int mask = p.Length > 1 && int.TryParse(p[1], out var m) ? m & 127 : 0;
        switch (p[0])
        {
            case "sb":
                awaitingTimes.Remove(chat);
                await tg.Edit(chat, msgId, ScheduleText("Расписание (когда компьютер открыт):") + "\n\nКакие дни изменить?", DaysKeyboard());
                break;
            case "sd" when mask != 0:
                await tg.Edit(chat, msgId, $"Дни: {Schedule.MaskText(mask)}.\nСейчас: {sched.DayText(Enumerable.Range(0, 7).First(d => (mask & (1 << d)) != 0))}\n\nКогда компьютер будет открыт?", TimesKeyboard(mask));
                break;
            case "su" when mask != 0:
                awaitingTimes[chat] = mask;
                await tg.Edit(chat, msgId, $"Дни: {Schedule.MaskText(mask)}.\nНапишите время сообщением, например:\n15:00-19:00\nили два отрезка: 14:00-16:00, 18:00-20:00\nили слово «закрыто».");
                break;
            case "st" when mask != 0 && ValidRange(p):
            case "sc" when mask != 0:
            {
                var ns = sched.Clone();
                if (p[0] == "sc") ns.SetDays(mask, Array.Empty<(int, int)>());
                else ns.SetDays(mask, new[] { (int.Parse(p[2]), int.Parse(p[3])) });
                awaitingTimes.Remove(chat);
                if (!await SaveSchedule(chat, ns)) return;
                await tg.Edit(chat, msgId, ScheduleText("✅ Сохранено. Расписание:") + "\n\nИзменить ещё?", DaysKeyboard());
                break;
            }
        }
    }

    static bool ValidRange(string[] p) =>
        p.Length == 4 && int.TryParse(p[2], out int a) && int.TryParse(p[3], out int b) && a >= 0 && b <= 1440 && a < b;

    async Task<bool> SaveSchedule(long chat, Schedule ns)
    {
        var old = cfg.Schedule;
        cfg.Schedule = ns.ToText();
        try { SaveConfig(); }
        catch (Exception e)
        {
            cfg.Schedule = old;
            await tg.Send(chat, "Не удалось сохранить расписание: " + e.Message);
            return false;
        }
        sched = ns;
        eff = sched.Minus(closed);
        lastStatusKey = "";
        Log.Write("schedule set via telegram: " + cfg.Schedule);
        return true;
    }

    async Task ReplaceSchedule(long chat, string text)
    {
        var s = Schedule.Parse(text, out var err);
        if (s == null) { await tg.Send(chat, "❗ " + err); return; }
        if (!await SaveSchedule(chat, s)) return;
        await tg.Send(chat, ScheduleText("✅ Новое расписание:") + "\n\nИзменить ещё?", DaysKeyboard());
    }

    string StatusText()
    {
        var nowUtc = DateTime.UtcNow;
        var (locked, until) = Evaluate(nowUtc);
        RollDay(nowUtc);
        int d = TodayIndex(nowUtc);
        var today = eff.DayText(d);
        var balance = $"Сегодня: использовано {SpentMinutes} из {TotalToday(nowUtc)} мин (лимит {LimitToday(nowUtc)}, чтение +{st.ReadMinutesToday}" +
                      (st.GiftMinutes > 0 ? $", подарено +{st.GiftMinutes}" : "") + $"). Осталось {LeftMinutes(nowUtc)} мин.";
        var hours = $"Разрешено сегодня: {today}" + (closed.Days[d].Count > 0 ? $" (тренировка {closed.DayText(d)})" : "");
        if (locked) return $"🔒 {ChildName}: {LockedInfo()}.\n{balance}\n{hours}\nВерсия {Updater.CurrentText}";
        return $"🔓 {ChildName}: открыто до {Hm(until!.Value)}.\n{balance}\n{hours}\nВерсия {Updater.CurrentText}";
    }
}
