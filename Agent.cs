using System.Text.Json;

namespace SafeKids;

/// Работает в сеансе ребёнка: блокирует экран по расписанию и общается с Telegram-ботом.
public class AgentContext : ApplicationContext
{
    AppConfig cfg;
    DateTime cfgStamp;
    Schedule sched;
    readonly AppState st;
    Tg tg;
    string tgToken;
    bool botStarted;

    readonly List<LockForm> forms = new();
    readonly System.Windows.Forms.Timer timer;
    readonly NotifyIcon tray;
    ToastForm toast;

    public string StatusMessage = "";
    int requestCounter;
    int pendingRequest;
    DateTime lastRequestUtc = DateTime.MinValue;
    int pinFailures;
    DateTime pinBlockedUntilUtc = DateTime.MinValue;
    DateTime? warnedFor;
    bool warned5, warned1;
    bool exiting;

    public static string User => Environment.UserName;
    public bool HasBot => !string.IsNullOrWhiteSpace(cfg.BotToken) && cfg.ParentChatIds.Count > 0;
    public bool IsLocked => forms.Count > 0;

    public AgentContext(AppConfig config)
    {
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        cfg = config;
        cfgStamp = File.GetLastWriteTimeUtc(Paths.ConfigFile);
        sched = ParseScheduleOrLog(cfg.Schedule);
        st = Store.Load<AppState>(Paths.StateFile);

        tray = new NotifyIcon { Icon = SystemIcons.Shield, Text = "SafeKids", Visible = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Сколько осталось?", null, (_, _) => ShowRemaining());
        menu.Items.Add("Попросить ещё 30 минут", null, (_, _) => _ = RequestTime(30));
        menu.Items.Add("Попросить ещё 1 час", null, (_, _) => _ = RequestTime(60));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowRemaining();

        Application.ApplicationExit += (_, _) => Cleanup();
        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Log.Write("agent started");
        Tick();
    }

    static Schedule ParseScheduleOrLog(string text)
    {
        var s = Schedule.Parse(text, out var err);
        if (s == null) { Log.Write("bad schedule: " + err); s = new Schedule(); } // ошибка = всё закрыто (есть PIN)
        return s;
    }

    void SaveState()
    {
        try { Store.Save(Paths.StateFile, st); } catch (Exception e) { Log.Write("save state: " + e.Message); }
    }

    void Cleanup()
    {
        KeyboardHook.Disable();
        Sys.SetTaskManagerDisabled(false);
        tray.Visible = false;
    }

    void Quit(string why)
    {
        if (exiting) return;
        exiting = true;
        Log.Write("agent exit: " + why);
        timer.Stop();
        foreach (var f in forms) f.ForceClose();
        forms.Clear();
        Cleanup();
        ExitThread();
    }

    // ---------- состояние ----------

    /// Заблокировано ли сейчас, и до какого (местного) времени открыто, если не заблокировано.
    public (bool locked, DateTime? until) Evaluate(DateTime nowUtc)
    {
        var local = nowUtc.ToLocalTime();
        if (st.ForceLockUntilUtc > nowUtc) return (true, null);
        DateTime? end = sched.IsAllowed(local) ? sched.CurrentWindowEnd(local) : null;
        if (st.GrantUntilUtc > nowUtc)
        {
            var g = st.GrantUntilUtc.ToLocalTime();
            if (end == null || g > end) end = g;
        }
        return end == null ? (true, null) : (false, end);
    }

    public string LockedInfo()
    {
        var nowUtc = DateTime.UtcNow;
        var now = nowUtc.ToLocalTime();
        if (st.ForceLockUntilUtc > nowUtc)
            return $"Родитель заблокировал компьютер до {Schedule.When(st.ForceLockUntilUtc.ToLocalTime(), now)}";
        var next = sched.NextWindowStart(now);
        return next == null ? "В расписании нет разрешённого времени" : $"Откроется {Schedule.When(next.Value, now)}";
    }

    DateTime Grant(int minutes)
    {
        var nowUtc = DateTime.UtcNow;
        st.ForceLockUntilUtc = DateTime.MinValue;
        var (locked, until) = Evaluate(nowUtc);
        var baseUtc = !locked && until != null ? until.Value.ToUniversalTime() : nowUtc;
        st.GrantUntilUtc = baseUtc.AddMinutes(minutes);
        SaveState();
        Log.Write($"grant {minutes} min, until {st.GrantUntilUtc.ToLocalTime():HH:mm}");
        Tick();
        return Evaluate(DateTime.UtcNow).until ?? st.GrantUntilUtc.ToLocalTime();
    }

    bool ForceLock()
    {
        var nowUtc = DateTime.UtcNow;
        var (locked, until) = Evaluate(nowUtc);
        if (locked) return false;
        st.GrantUntilUtc = DateTime.MinValue;
        st.ForceLockUntilUtc = until!.Value.ToUniversalTime();
        SaveState();
        Log.Write("force lock until " + until);
        Tick();
        return true;
    }

    // ---------- главный цикл ----------

    void Tick()
    {
        if (exiting) return;
        if (File.Exists(Paths.StopFile)) { Quit("stop file"); return; }
        if (!File.Exists(Paths.ConfigFile)) { Quit("config removed"); return; }
        ReloadConfigIfChanged();
        if (exiting) return;

        if (!botStarted && !string.IsNullOrWhiteSpace(cfg.BotToken))
        {
            botStarted = true;
            _ = BotLoop();
        }

        var nowUtc = DateTime.UtcNow;
        var (locked, until) = Evaluate(nowUtc);
        if (locked) ShowLock(); else HideLock();

        if (locked)
        {
            foreach (var f in forms)
            {
                if (!f.Visible) f.Show();
                f.TopMost = true;
                f.Refresh_();
            }
            if (Form.ActiveForm is not LockForm && forms.Count > 0) forms[0].Activate();
            tray.Text = "SafeKids: заблокировано";
        }
        else if (until != null)
        {
            var left = until.Value - nowUtc.ToLocalTime();
            tray.Text = $"SafeKids: открыто до {until:HH:mm}";
            if (warnedFor != until) { warnedFor = until; warned5 = left.TotalMinutes <= 5; warned1 = left.TotalMinutes <= 1; }
            if (!warned5 && left.TotalMinutes <= 5) { warned5 = true; ShowToast($"Осталось 5 минут (до {until:HH:mm})", true); }
            if (!warned1 && left.TotalMinutes <= 1) { warned1 = true; ShowToast("Осталась 1 минута! Сохраните игру или работу.", true); }
        }
    }

    void ReloadConfigIfChanged()
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(Paths.ConfigFile);
            if (stamp == cfgStamp) return;
            cfgStamp = stamp;
            cfg = Store.Load<AppConfig>(Paths.ConfigFile);
            sched = ParseScheduleOrLog(cfg.Schedule);
            Log.Write("config reloaded");
            if (!cfg.ChildUsers.Any(u => string.Equals(u, User, StringComparison.OrdinalIgnoreCase)))
                Quit("user removed from list");
        }
        catch (Exception e) { Log.Write("reload: " + e.Message); }
    }

    void SaveConfig()
    {
        Store.Save(Paths.ConfigFile, cfg);
        cfgStamp = File.GetLastWriteTimeUtc(Paths.ConfigFile);
    }

    void ShowLock()
    {
        if (forms.Count > 0) return;
        toast?.Close();
        StatusMessage = "";
        bool first = true;
        foreach (var screen in Screen.AllScreens.OrderByDescending(s => s.Primary))
        {
            var f = new LockForm(this, screen, first);
            first = false;
            forms.Add(f);
            f.Show();
        }
        KeyboardHook.Enable();
        Sys.SetTaskManagerDisabled(true);
        Log.Write("locked");
    }

    void HideLock()
    {
        if (forms.Count == 0) return;
        foreach (var f in forms) f.ForceClose();
        forms.Clear();
        KeyboardHook.Disable();
        Sys.SetTaskManagerDisabled(false);
        Log.Write("unlocked");
    }

    void ShowToast(string text, bool withRequest)
    {
        if (IsLocked) { StatusMessage = text; return; }
        toast?.Close();
        toast = new ToastForm(this, text, withRequest);
        toast.Show();
    }

    void ShowRemaining()
    {
        var (locked, until) = Evaluate(DateTime.UtcNow);
        if (locked || until == null) return;
        var left = until.Value - DateTime.Now;
        ShowToast($"Компьютер открыт до {until:HH:mm} (осталось {(int)Math.Ceiling(left.TotalMinutes)} мин)", true);
    }

    // ---------- действия ребёнка ----------

    public async Task RequestTime(int minutes)
    {
        if (!HasBot) { SetStatus("Telegram-бот не настроен. Попросите родителя ввести PIN."); return; }
        if ((DateTime.UtcNow - lastRequestUtc).TotalSeconds < 60) { SetStatus("Запрос уже отправлен. Подождите ответа."); return; }
        lastRequestUtc = DateTime.UtcNow;
        int id = ++requestCounter;
        pendingRequest = id;
        var (locked, until) = Evaluate(DateTime.UtcNow);
        string now = locked ? "сейчас компьютер заблокирован" : $"сейчас открыто до {until:HH:mm}";
        string text = $"🔔 {User} просит ещё {minutes} мин ({now}).";
        var kb = new
        {
            inline_keyboard = new[]
            {
                new[] { Tg.Btn("+15 мин", $"g:15:{id}"), Tg.Btn("+30 мин", $"g:30:{id}"), Tg.Btn("+1 час", $"g:60:{id}") },
                new[] { Tg.Btn("❌ Отказать", $"d:{id}") }
            }
        };
        SetStatus("Отправляю запрос…");
        int sent = 0;
        foreach (var chat in cfg.ParentChatIds.ToList())
        {
            try { await tg.Send(chat, text, kb); sent++; }
            catch (Exception e) { Log.Write("request send: " + e.Message); }
        }
        if (sent > 0) SetStatus("Запрос отправлен родителю. Ждём ответа…");
        else { lastRequestUtc = DateTime.MinValue; SetStatus("Не удалось отправить запрос. Проверьте интернет."); }
    }

    public string TryPin(string pin)
    {
        if (DateTime.UtcNow < pinBlockedUntilUtc) return "Слишком много попыток. Подождите 5 минут.";
        if (Pin.Check(cfg, pin))
        {
            pinFailures = 0;
            var until = Grant(cfg.PinUnlockMinutes);
            _ = NotifyParents($"🔑 Компьютер {User} открыт PIN-кодом до {until:HH:mm}.");
            return null;
        }
        pinFailures++;
        Log.Write("wrong pin");
        if (pinFailures >= 5)
        {
            pinFailures = 0;
            pinBlockedUntilUtc = DateTime.UtcNow.AddMinutes(5);
            _ = NotifyParents($"⚠️ Кто-то 5 раз ввёл неверный PIN на компьютере {User}.");
            return "Неверный PIN. Ввод заблокирован на 5 минут.";
        }
        return "Неверный PIN.";
    }

    void SetStatus(string s)
    {
        StatusMessage = s;
        if (!IsLocked && !string.IsNullOrEmpty(s)) ShowToast(s, false);
        foreach (var f in forms) f.Refresh_();
    }

    async Task NotifyParents(string text)
    {
        if (!HasBot) return;
        foreach (var chat in cfg.ParentChatIds.ToList())
        {
            try { await tg.Send(chat, text); } catch (Exception e) { Log.Write("notify: " + e.Message); }
        }
    }

    // ---------- Telegram ----------

    async Task BotLoop()
    {
        while (!exiting)
        {
            try
            {
                if (tg == null || tgToken != cfg.BotToken)
                {
                    tgToken = cfg.BotToken; tg = new Tg(cfg.BotToken);
                    if (!string.IsNullOrWhiteSpace(cfg.BotToken))
                        try { await tg.SetCommands(); } catch (Exception e) { Log.Write("setMyCommands: " + e.Message); }
                }
                if (string.IsNullOrWhiteSpace(cfg.BotToken)) { await Task.Delay(10000); continue; }
                var updates = await tg.GetUpdates(st.TelegramOffset, 25);
                foreach (var u in updates.EnumerateArray())
                {
                    st.TelegramOffset = u.Long("update_id") + 1;
                    SaveState();
                    try { await Handle(u); } catch (Exception e) { Log.Write("handle: " + e.Message); }
                }
            }
            catch (Exception e)
            {
                Log.Write("bot: " + e.Message);
                await Task.Delay(15000);
            }
        }
    }

    bool IsParent(long chat) => cfg.ParentChatIds.Contains(chat);

    async Task Handle(JsonElement u)
    {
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
                var until = Grant(min);
                if (rid == pendingRequest) pendingRequest = 0;
                SetStatus("");
                if (!IsLocked) ShowToast($"Родитель разрешил ещё {min} мин. Открыто до {until:HH:mm}.", false);
                await tg.Answer(cqId, "Готово");
                await tg.Edit(chat, msgId, $"{original}\n✅ Разрешено +{min} мин, открыто до {until:HH:mm}");
            }
            else if (p[0] == "d" && p.Length == 2 && int.TryParse(p[1], out int rid2))
            {
                if (rid2 == pendingRequest) { pendingRequest = 0; SetStatus("Родитель отказал."); }
                await tg.Answer(cqId, "Отказано");
                await tg.Edit(chat, msgId, $"{original}\n❌ Отказано");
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
        await Command(from, text, msg.Long("message_id"));
    }

    async Task Command(long chat, string text, long messageId)
    {
        string lower = text.ToLowerInvariant();
        string cmd = lower.Split(' ', 2)[0];
        string arg = text.Contains(' ') ? text.Split(' ', 2)[1].Trim() : "";
        if (cmd.Contains('@')) cmd = cmd[..cmd.IndexOf('@')];

        if (lower.StartsWith("📊") || cmd == "/status")
            await tg.Send(chat, StatusText(), Tg.ParentKeyboard);
        else if (lower.StartsWith("🔓") || cmd == "/open")
        {
            int min = 60;
            if (cmd == "/open" && arg.Length > 0 && (!int.TryParse(arg, out min) || min <= 0 || min > 24 * 60))
            { await tg.Send(chat, "Укажите минуты, например: /open 30"); return; }
            var until = Grant(min);
            if (!IsLocked) ShowToast($"Родитель открыл компьютер до {until:HH:mm}.", false);
            await tg.Send(chat, $"🔓 Компьютер {User} открыт до {until:HH:mm}.", Tg.ParentKeyboard);
        }
        else if (lower.StartsWith("🔒") || cmd == "/lock")
        {
            if (!ForceLock()) await tg.Send(chat, "Компьютер уже заблокирован.", Tg.ParentKeyboard);
            else await tg.Send(chat, $"🔒 Компьютер {User} заблокирован. {LockedInfo()}.", Tg.ParentKeyboard);
        }
        else if (lower.StartsWith("📅") || cmd == "/schedule")
        {
            awaitingTimes.Remove(chat);
            // Кнопка «📅 Расписание» присылает текст с словом «Расписание» — это не новое расписание.
            if (cmd != "/schedule" || arg.Length == 0)
            {
                await tg.Send(chat, ScheduleText("Расписание (когда компьютер открыт):") + "\n\nКакие дни изменить?", DaysKeyboard());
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
            await tg.Send(chat, $"✅ PIN изменён (заканчивается на {arg[^2..]}). Сообщение с PIN я удалил.", Tg.ParentKeyboard);
        }
        else if (cmd == "/update")
        {
            try { File.WriteAllText(Updater.RequestFile, DateTime.UtcNow.ToString("o")); }
            catch (Exception e) { await tg.Send(chat, "Не удалось запросить обновление: " + e.Message); return; }
            await tg.Send(chat, $"🔄 Сейчас версия {Updater.CurrentText}. Проверяю обновления, ответ придёт в течение 10 минут.", Tg.ParentKeyboard);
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
                "SafeKids — управление компьютером " + User + ".\n\n" +
                "📊 /status — что сейчас\n" +
                "🔓 /open 30 — открыть на 30 минут\n" +
                "🔒 /lock — заблокировать до конца текущего времени\n" +
                "📅 /schedule — посмотреть или изменить расписание\n" +
                "🔑 /pin 1234 — сменить PIN родителя\n" +
                "🔄 /update — проверить обновление программы\n\n" +
                "Когда ребёнок попросит время, здесь появятся кнопки.", Tg.ParentKeyboard);
        }
    }

    // ---------- расписание из бота ----------

    readonly Dictionary<long, int> awaitingTimes = new();

    string ScheduleText(string title) => title + "\n" + sched.Describe();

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
        Log.Write("schedule set via telegram: " + cfg.Schedule);
        Tick();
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
        var today = sched.DayText(Schedule.DayIndex(DateTime.Now.DayOfWeek));
        if (locked) return $"🔒 {User}: компьютер заблокирован.\n{LockedInfo()}.\nСегодня по расписанию: {today}\nВерсия {Updater.CurrentText}";
        var left = (int)Math.Ceiling((until!.Value - nowUtc.ToLocalTime()).TotalMinutes);
        return $"🔓 {User}: открыто до {until:HH:mm} (осталось {left} мин).\nСегодня по расписанию: {today}\nВерсия {Updater.CurrentText}";
    }
}
