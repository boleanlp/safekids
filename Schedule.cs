using System.Text.RegularExpressions;

namespace SafeKids;

/// Расписание разрешённого времени. Формат: "пн-пт 15:00-19:00, 20:00-21:00; сб,вс 10:00-20:00"
public class Schedule
{
    // 0 = понедельник ... 6 = воскресенье; интервалы в минутах от начала суток
    public readonly List<(int start, int end)>[] Days =
        Enumerable.Range(0, 7).Select(_ => new List<(int, int)>()).ToArray();

    public static readonly string[] Short = { "пн", "вт", "ср", "чт", "пт", "сб", "вс" };
    static readonly string[] Long = { "понедельник", "вторник", "среда", "четверг", "пятница", "суббота", "воскресенье" };

    public static int DayIndex(DayOfWeek d) => ((int)d + 6) % 7;

    public static Schedule Parse(string text, out string error)
    {
        error = null;
        var s = new Schedule();
        if (string.IsNullOrWhiteSpace(text)) { error = "Расписание пустое."; return null; }
        text = text.ToLowerInvariant().Replace('–', '-').Replace('—', '-').Replace('.', ':');
        foreach (var rawPart in text.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var part = rawPart.Trim();
            if (part.Length == 0) continue;
            var m = Regex.Match(part, @"^([а-яё,\-\s]+)\s+(\d.*|закрыто|нет|выходной)$");
            if (!m.Success) { error = $"Не понял часть «{part}». Пример: пн-пт 15:00-19:00"; return null; }
            var days = ParseDays(m.Groups[1].Value, out error);
            if (days == null) return null;
            var timesText = m.Groups[2].Value.Trim();
            if (timesText is "закрыто" or "нет" or "выходной") { foreach (var d in days) s.Days[d].Clear(); continue; }
            // Отрезки можно разделять запятой, пробелом или «и»: "11:00-15:00, 17:30-21:00" / "11:00-15:00 17:30-21:00"
            var rx = new Regex(@"(\d{1,2}):(\d{2})\s*-\s*(\d{1,2}):(\d{2})");
            var leftover = rx.Replace(timesText, " ").Replace(",", " ").Replace(" и ", " ").Trim();
            var found = rx.Matches(timesText);
            if (found.Count == 0 || leftover.Length > 0)
            { error = $"Не понял время «{timesText}». Пример: 15:00-19:00 или 11:00-15:00, 17:30-21:00"; return null; }
            foreach (Match tm in found)
            {
                var t = tm.Value;
                int h1 = int.Parse(tm.Groups[1].Value), m1 = int.Parse(tm.Groups[2].Value);
                int h2 = int.Parse(tm.Groups[3].Value), m2 = int.Parse(tm.Groups[4].Value);
                int a = h1 * 60 + m1, b = h2 * 60 + m2;
                if (m1 > 59 || m2 > 59 || a > 1440 || b > 1440)
                { error = $"Неверное время «{t}»."; return null; }
                if (b <= a) { error = $"«{t}»: конец должен быть позже начала (через полночь пока нельзя, используйте 24:00)."; return null; }
                foreach (var d in days) s.Days[d].Add((a, b));
            }
        }
        foreach (var d in s.Days) d.Sort();
        return s;
    }

    public static List<int> ParseDays(string text, out string error)
    {
        error = null;
        var res = new List<int>();
        text = text.Trim();
        if (text is "ежедневно" or "каждый день" or "все" or "всегда") return Enumerable.Range(0, 7).ToList();
        if (text is "будни") return Enumerable.Range(0, 5).ToList();
        if (text is "выходные") return new List<int> { 5, 6 };
        foreach (var tok in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = tok.Trim().Split('-');
            if (p.Length == 1)
            {
                int i = Day(p[0]);
                if (i < 0) { error = $"Не понял день «{p[0].Trim()}». Используйте: пн вт ср чт пт сб вс"; return null; }
                res.Add(i);
            }
            else if (p.Length == 2)
            {
                int a = Day(p[0]), b = Day(p[1]);
                if (a < 0 || b < 0) { error = $"Не понял дни «{tok.Trim()}»."; return null; }
                for (int i = a; ; i = (i + 1) % 7) { res.Add(i); if (i == b) break; }
            }
            else { error = $"Не понял дни «{tok.Trim()}»."; return null; }
        }
        return res;
    }

    static int Day(string s)
    {
        s = s.Trim();
        for (int i = 0; i < 7; i++)
            if (s == Short[i] || s == Long[i]) return i;
        return -1;
    }

    public bool IsAllowed(DateTime local)
    {
        int m = local.Hour * 60 + local.Minute;
        return Days[DayIndex(local.DayOfWeek)].Any(i => m >= i.start && m < i.end);
    }

    /// Конец текущего разрешённого окна (склеивает соседние окна, в т.ч. через полночь).
    public DateTime? CurrentWindowEnd(DateTime local)
    {
        if (!IsAllowed(local)) return null;
        var t = local;
        for (int guard = 0; guard < 50; guard++)
        {
            int m = t.Hour * 60 + t.Minute;
            var day = Days[DayIndex(t.DayOfWeek)];
            var win = day.Where(i => m >= i.start && m < i.end).OrderByDescending(i => i.end).First();
            var end = t.Date.AddMinutes(win.end);
            if (!IsAllowed(end)) return end;
            t = end;
        }
        return t;
    }

    public DateTime? NextWindowStart(DateTime local)
    {
        var t = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0);
        for (int d = 0; d <= 7; d++)
        {
            var date = t.Date.AddDays(d);
            foreach (var w in Days[DayIndex(date.DayOfWeek)])
            {
                var st = date.AddMinutes(w.start);
                if (st > local) return st;
            }
        }
        return null;
    }

    /// Обратно в текст для config.json (соседние дни с одинаковым временем склеиваются).
    public string ToText()
    {
        var parts = new List<string>();
        int i = 0;
        while (i < 7)
        {
            int j = i;
            while (j + 1 < 7 && Days[j + 1].SequenceEqual(Days[i])) j++;
            if (Days[i].Count > 0)
            {
                var days = i == j ? Short[i] : $"{Short[i]}-{Short[j]}";
                parts.Add(days + " " + string.Join(", ", Days[i].Select(w => $"{Hm(w.start)}-{Hm(w.end)}")));
            }
            i = j + 1;
        }
        return parts.Count == 0 ? "пн-вс закрыто" : string.Join("; ", parts);
    }

    /// Часы минус закрытые отрезки (тренировки).
    public Schedule Minus(Schedule closed)
    {
        var r = new Schedule();
        for (int d = 0; d < 7; d++)
            foreach (var w in Days[d])
            {
                var parts = new List<(int, int)> { w };
                foreach (var c in closed.Days[d])
                    parts = parts.SelectMany(p => c.end <= p.Item1 || c.start >= p.Item2
                        ? new[] { p }
                        : new[] { (p.Item1, c.start), (c.end, p.Item2) }.Where(x => x.Item2 > x.Item1).ToArray()).ToList();
                r.Days[d].AddRange(parts);
            }
        foreach (var d in r.Days) d.Sort();
        return r;
    }

    /// Сумма разрешённых минут в день.
    public int Total(int d) => Days[d].Sum(w => w.end - w.start);

    /// Конец последнего отрезка дня (минуты) или -1.
    public int LastEnd(int d) => Days[d].Count == 0 ? -1 : Days[d].Max(w => w.end);

    public Schedule Clone()
    {
        var c = new Schedule();
        for (int d = 0; d < 7; d++) c.Days[d].AddRange(Days[d]);
        return c;
    }

    /// Ставит одинаковые интервалы на дни из маски (бит 0 = пн ... бит 6 = вс).
    public void SetDays(int mask, IEnumerable<(int start, int end)> windows)
    {
        var list = windows.ToList();
        for (int d = 0; d < 7; d++)
            if ((mask & (1 << d)) != 0) { Days[d].Clear(); Days[d].AddRange(list); Days[d].Sort(); }
    }

    /// Разбирает только время, например "15:00-19:00, 20:00-21:00" или "закрыто".
    public static List<(int start, int end)> ParseTimes(string text, out string error)
    {
        var s = Parse("пн " + text.Trim(), out error);
        return s?.Days[0];
    }

    public static string MaskText(int mask) => mask switch
    {
        127 => "все дни",
        31 => "будни (пн–пт)",
        96 => "выходные (сб, вс)",
        _ => string.Join(", ", Enumerable.Range(0, 7).Where(d => (mask & (1 << d)) != 0).Select(d => Short[d]))
    };

    public static string Hm(int m) => $"{m / 60:00}:{m % 60:00}";

    public string DayText(int d) =>
        Days[d].Count == 0 ? "закрыто" : string.Join(", ", Days[d].Select(w => $"{Hm(w.start)}–{Hm(w.end)}"));

    public string Describe() =>
        string.Join("\n", Enumerable.Range(0, 7).Select(d => $"{Short[d]}: {DayText(d)}"));

    public static string When(DateTime target, DateTime now)
    {
        if (target.Date == now.Date) return $"сегодня в {target:HH:mm}";
        if (target.Date == now.Date.AddDays(1)) return $"завтра в {target:HH:mm}";
        string[] acc = { "в понедельник", "во вторник", "в среду", "в четверг", "в пятницу", "в субботу", "в воскресенье" };
        return $"{acc[DayIndex(target.DayOfWeek)]} в {target:HH:mm}";
    }
}

/// Предупреждения «осталось 5 минут» и «осталась 1 минута»: каждое один раз.
public class TimeWarning
{
    DateTime until;
    bool five, one;

    /// Текст, если предупреждать пора; иначе null.
    public string Next(DateTime untilUtc, DateTime nowUtc, string untilText)
    {
        var left = (untilUtc - nowUtc).TotalMinutes;
        // Пока идёт время, расчётный конец каждую секунду сдвигается на доли секунды: это то же самое время.
        // Начинаем сначала, только если его заметно прибавили или убавили.
        if (Math.Abs((untilUtc - until).TotalMinutes) > 1) { until = untilUtc; five = left <= 5; one = left <= 1; }
        if (!one && left <= 1) { five = one = true; return "Осталась 1 минута! Сохрани игру или работу."; }
        if (!five && left <= 5) { five = true; return $"Осталось 5 минут (до {untilText})"; }
        return null;
    }
}
