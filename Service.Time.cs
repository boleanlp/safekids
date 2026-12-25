namespace SafeKids;

/// Общий баланс времени: разрешённые часы, тренировки (закрытые отрезки), лимит на день,
/// минуты за чтение и подарки родителя. Время тратится, только пока ребёнок нажал «Начать».
/// Сброс в полночь. «Заблокировать» из бота сильнее всего до полуночи.
public partial class CoreService
{
    /// Тренировки и другие закрытые отрезки.
    Schedule closed = new();
    /// Разрешённые часы минус тренировки: по нему и работает блокировка.
    Schedule eff = new();
    DateTime lastStateSave = DateTime.MinValue;

    void LoadTimeModel()
    {
        closed = string.IsNullOrWhiteSpace(cfg.Closed) ? new Schedule() : Schedule.Parse(cfg.Closed, out var err) ?? new Schedule();
        eff = sched.Minus(closed);
        if (cfg.Limits == null || cfg.Limits.Length != 7)
        {
            // Переход со старой версии: лимит = длина окна в расписании, но не больше 3 часов.
            cfg.Limits = Enumerable.Range(0, 7).Select(d => Math.Min(sched.Total(d), 180)).ToArray();
            try { SaveConfig(); } catch (Exception e) { Log.Write("save limits: " + e.Message); }
            Log.Write("limits migrated: " + string.Join(",", cfg.Limits));
        }
    }

    int TodayIndex(DateTime nowUtc) => Schedule.DayIndex(Local(nowUtc).DayOfWeek);
    int LimitToday(DateTime nowUtc) => cfg.Limits[TodayIndex(nowUtc)];
    int TotalToday(DateTime nowUtc) => LimitToday(nowUtc) + st.ReadMinutesToday + st.GiftMinutes;
    double LeftSeconds(DateTime nowUtc) => Math.Max(0, TotalToday(nowUtc) * 60.0 - st.SpentSeconds);
    int LeftMinutes(DateTime nowUtc) => (int)Math.Ceiling(LeftSeconds(nowUtc) / 60 - 0.01);
    int SpentMinutes => (int)Math.Round(st.SpentSeconds / 60);
    bool ForceLocked(DateTime nowUtc) => st.ForceLockUntilUtc > nowUtc;
    bool InHours(DateTime nowUtc) => eff.IsAllowed(Local(nowUtc));
    bool InTraining(DateTime nowUtc) { var l = Local(nowUtc); return closed.IsAllowed(l) && sched.IsAllowed(l); }

    /// Конец сегодняшних разрешённых часов (последний отрезок), в UTC; null — сегодня закрыто.
    DateTime? HoursEndTodayUtc(DateTime nowUtc)
    {
        int end = eff.LastEnd(TodayIndex(nowUtc));
        return end < 0 ? null : ToUtc(Local(nowUtc).Date.AddMinutes(end));
    }

    void RollDay(DateTime nowUtc)
    {
        var day = Local(nowUtc).ToString("yyyy-MM-dd");
        if (st.Day == day && st.ReadDay == day) return;
        if (st.Day != day)
        {
            if (st.Day.Length > 0) SaveHistory();
            st.Day = day;
            st.SpentSeconds = 0;
            st.GiftMinutes = 0;
            st.AsksToday = st.AsksGranted = st.GrantMinutes = 0;
            st.Session = false;
        }
        if (st.ReadDay != day)
        {
            st.ReadDay = day;
            st.ReadBank = st.ReadMinutesToday = st.ReadWordsToday = st.ReadPagesToday = 0;
        }
        SaveState();
    }

    /// Каждую секунду: считаем потраченное время и закрываем сеанс, когда пора.
    void AccountTime(DateTime nowUtc)
    {
        RollDay(nowUtc);
        if (!st.Session) return;
        var delta = (nowUtc - st.LastAccountUtc).TotalSeconds;
        st.LastAccountUtc = nowUtc;
        // Пока открыто PIN-кодом или подарком вне часов, а также во время перерыва для глаз — баланс не тратится.
        bool counting = !ForceLocked(nowUtc) && st.GrantUntilUtc <= nowUtc && nowUtc >= breakUntilUtc;
        if (counting && delta > 0 && delta < 120) st.SpentSeconds += delta; // большой разрыв = компьютер был выключен
        string end = null;
        if (ForceLocked(nowUtc)) end = "";
        else if (LeftSeconds(nowUtc) <= 0) end = "Время на сегодня закончилось. Можно почитать вслух или нажать «Ещё время».";
        else if (!InHours(nowUtc) && st.GrantUntilUtc <= nowUtc)
            end = InTraining(nowUtc) ? "Время тренировки — компьютер закрыт." : "По расписанию компьютер закрыт.";
        if (end != null)
        {
            st.Session = false;
            SaveState();
            Log.Write($"session ended, spent {SpentMinutes} min");
            if (end.Length > 0) Emit(null, end);
        }
        else if ((nowUtc - lastStateSave).TotalSeconds >= 30) { lastStateSave = nowUtc; SaveState(); }
    }

    /// Почему сейчас нельзя начать; null — можно.
    string StartBlocker(DateTime nowUtc)
    {
        if (ForceLocked(nowUtc)) return "Родитель заблокировал компьютер до конца дня.";
        if (!InHours(nowUtc)) return InTraining(nowUtc) ? "Сейчас время тренировки." : "Сейчас компьютер по расписанию закрыт.";
        if (LeftSeconds(nowUtc) <= 0) return "На сегодня время закончилось.";
        return null;
    }

    void StartSession(string user)
    {
        var nowUtc = DateTime.UtcNow;
        RollDay(nowUtc);
        if (st.Session) return;
        var why = StartBlocker(nowUtc);
        if (why != null) { Emit(user, why); return; }
        st.Session = true;
        st.LastAccountUtc = nowUtc;
        SaveState();
        var until = Evaluate(nowUtc).untilUtc;
        Log.Write($"session started by {user}, left {LeftMinutes(nowUtc)} min");
        Emit(user, $"Время пошло. Осталось {LeftMinutes(nowUtc)} мин" + (until == null ? "." : $", не позже {Hm(until.Value)}."));
    }

    void StopSession(string user)
    {
        var nowUtc = DateTime.UtcNow;
        if (!st.Session) return;
        AccountTime(nowUtc);
        if (!st.Session) return;
        st.Session = false;
        SaveState();
        Log.Write($"session paused by {user}, spent {SpentMinutes} min");
        Emit(user, $"Пауза. На сегодня осталось {LeftMinutes(nowUtc)} мин.");
    }

    /// Подарок родителя. В разрешённые часы — добавляется к балансу; вне часов (или в тренировку) —
    /// сразу открывает компьютер на эти минуты. Снимает ручную блокировку.
    string Gift(int minutes, bool startNow, string user)
    {
        var nowUtc = DateTime.UtcNow;
        RollDay(nowUtc);
        st.ForceLockUntilUtc = DateTime.MinValue;
        if (InHours(nowUtc))
        {
            st.GiftMinutes += minutes;
            SaveState();
            Log.Write($"gift {minutes} min to balance");
            lastStatusKey = "";
            if (startNow && !st.Session) StartSession(user);
            return $"+{minutes} мин к балансу. Осталось на сегодня {LeftMinutes(nowUtc)} мин" + (st.Session ? $", открыто до {Hm(Evaluate(nowUtc).untilUtc ?? nowUtc)}." : ".");
        }
        var until = Grant(minutes);
        return $"Открыто вне расписания до {Hm(until)}.";
    }

    /// Минуты за чтение уже лежат в st.ReadMinutesToday, они входят в баланс автоматически.
    string BalanceNow()
    {
        var nowUtc = DateTime.UtcNow;
        return $"На сегодня осталось {LeftMinutes(nowUtc)} мин.";
    }

    string HoursLockedInfo(DateTime nowUtc)
    {
        var now = Local(nowUtc);
        if (InHours(nowUtc))
            return LeftSeconds(nowUtc) > 0
                ? $"На сегодня осталось {LeftMinutes(nowUtc)} мин. Нажми «Начать», когда захочешь"
                : "Время на сегодня закончилось";
        var next = eff.NextWindowStart(now);
        var when = next == null ? "" : $"Откроется {Schedule.When(next.Value, now)}";
        if (InTraining(nowUtc)) return "Время тренировки. " + when;
        return next == null ? "В расписании нет разрешённого времени" : when;
    }

    /// Один отчёт в день, после конца разрешённых часов.
    async Task EveningReport(DateTime nowUtc)
    {
        if (!HasBot) return;
        var day = Local(nowUtc).ToString("yyyy-MM-dd");
        if (st.ReportDay == day) return;
        var end = HoursEndTodayUtc(nowUtc);
        if (end == null || nowUtc < end.Value || Local(end.Value).Date != Local(nowUtc).Date) return;
        st.ReportDay = day;
        SaveState();
        var text = $"📋 Итог дня ({ChildName}): за компьютером {SpentMinutes} мин из {TotalToday(nowUtc)}.\n" +
                   $"Лимит {LimitToday(nowUtc)} мин, за чтение +{st.ReadMinutesToday}" + (st.GiftMinutes > 0 ? $", подарено +{st.GiftMinutes}" : "") + ".";
        if (st.ReadPagesToday > 0) text += $"\n📖 Прочитано {st.ReadPagesToday} стр., {st.ReadWordsToday} слов.";
        if (st.AsksToday > 0) text += $"\n🔔 Просьб о времени: {st.AsksToday}, одобрено {st.AsksGranted}.";
        if (ForceLocked(nowUtc)) text += "\n🔒 Сегодня был заблокирован вами.";
        await NotifyParents(text);
    }

    // ---------- бот: лимит, тренировки, чтение ----------

    static string MinText(int m) => m % 60 == 0 ? $"{m / 60} ч" : m >= 60 ? $"{m / 60} ч {m % 60} мин" : $"{m} мин";

    string LimitsText()
    {
        var parts = new List<string>();
        int i = 0;
        while (i < 7)
        {
            int j = i;
            while (j + 1 < 7 && cfg.Limits[j + 1] == cfg.Limits[i]) j++;
            parts.Add((i == j ? Schedule.Short[i] : $"{Schedule.Short[i]}–{Schedule.Short[j]}") + " " + MinText(cfg.Limits[i]));
            i = j + 1;
        }
        return string.Join(", ", parts);
    }

    string ClosedText() => string.IsNullOrWhiteSpace(cfg.Closed) ? "нет" :
        string.Join("; ", Enumerable.Range(0, 7).Where(d => closed.Days[d].Count > 0).Select(d => $"{Schedule.Short[d]} {closed.DayText(d)}"));

    string RulesText() =>
        "🕒 Разрешённые часы:\n" + sched.Describe() +
        $"\n\n⏳ Лимит в день: {LimitsText()}\n🏃 Тренировки (закрыто): {ClosedText()}\n📖 За чтение: до +{cfg.ReadDailyCapMinutes} мин в день";

    static int? ParseMinutes(string s)
    {
        s = s.Trim().ToLowerInvariant().Replace(',', '.');
        if (s.EndsWith("мин")) s = s[..^3].Trim();
        double mul = 1;
        if (s.EndsWith("ч")) { s = s[..^1].Trim(); mul = 60; }
        if (s.Contains(':') && mul == 1)
        {
            var p = s.Split(':');
            if (p.Length == 2 && int.TryParse(p[0], out int h) && int.TryParse(p[1], out int m) && m < 60) return h * 60 + m;
            return null;
        }
        if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
        var r = (int)Math.Round(v * mul);
        return r is >= 0 and <= 1440 ? r : null;
    }

    async Task LimitCommand(long chat, string arg)
    {
        const string help = "Примеры:\n/limit 3ч — все дни\n/limit будни 3ч; выходные 4ч\n/limit пн-пт 180; сб,вс 240 (в минутах)";
        if (arg.Length == 0) { await tg.Send(chat, $"⏳ Лимит в день: {LimitsText()}.\n\n{help}", Tg.ParentKeyboard); return; }
        var limits = (int[])cfg.Limits.Clone();
        foreach (var raw in arg.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = raw.Trim();
            int sp = part.LastIndexOf(' ');
            var days = sp < 0 ? Enumerable.Range(0, 7).ToList() : Schedule.ParseDays(part[..sp].Trim().ToLowerInvariant(), out _);
            var min = ParseMinutes(sp < 0 ? part : part[(sp + 1)..]);
            if (days == null || min == null) { await tg.Send(chat, $"❗ Не понял «{part}».\n{help}"); return; }
            foreach (var d in days) limits[d] = min.Value;
        }
        var old = cfg.Limits;
        cfg.Limits = limits;
        try { SaveConfig(); } catch (Exception e) { cfg.Limits = old; await tg.Send(chat, "Не удалось сохранить: " + e.Message); return; }
        lastStatusKey = "";
        Log.Write("limits set: " + string.Join(",", limits));
        await tg.Send(chat, $"✅ Лимит в день: {LimitsText()}.", Tg.ParentKeyboard);
    }

    async Task ClosedCommand(long chat, string arg)
    {
        const string help = "Примеры:\n/closed вт,чт 17:00-18:30 — тренировки\n/closed вт,чт 17:00-18:30; сб 11:00-13:00\n/closed нет — убрать все";
        if (arg.Length == 0) { await tg.Send(chat, $"🏃 Тренировки (компьютер закрыт): {ClosedText()}.\n\n{help}", Tg.ParentKeyboard); return; }
        var a = arg.Trim().ToLowerInvariant();
        string text = a is "нет" or "убрать" or "очистить" or "off" ? "" : arg.Trim();
        Schedule c = new();
        if (text.Length > 0)
        {
            c = Schedule.Parse(text, out var err);
            if (c == null) { await tg.Send(chat, "❗ " + err + "\n\n" + help); return; }
            text = c.ToText();
        }
        var old = cfg.Closed;
        cfg.Closed = text;
        try { SaveConfig(); } catch (Exception e) { cfg.Closed = old; await tg.Send(chat, "Не удалось сохранить: " + e.Message); return; }
        closed = c;
        eff = sched.Minus(closed);
        lastStatusKey = "";
        Log.Write("closed set: " + text);
        await tg.Send(chat, $"✅ Тренировки (компьютер закрыт): {ClosedText()}.", Tg.ParentKeyboard);
    }

    async Task ReadCapCommand(long chat, string arg)
    {
        if (arg.Length == 0 || ParseMinutes(arg) is not int m || m > 600)
        { await tg.Send(chat, $"📖 За чтение сейчас можно заработать до {cfg.ReadDailyCapMinutes} мин в день.\nИзменить: /readcap 60"); return; }
        cfg.ReadDailyCapMinutes = m;
        SaveConfig();
        lastStatusKey = "";
        await tg.Send(chat, $"✅ За чтение можно заработать до {m} мин в день.", Tg.ParentKeyboard);
    }
}
