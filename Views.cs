using System.Drawing.Drawing2D;

namespace SafeKids;

/// Экраны ребёнка по утверждённому макету «Итог». Здесь только внешний вид: данные и действия дают окна.
public abstract class View
{
    public bool Evening;
    public virtual Theme Theme => Theme.Home(Evening);
    public abstract void Paint(Painter p);
    /// Прокрутка колесом, в условных пикселях. true — экран надо перерисовать.
    public virtual bool Wheel(float delta) => false;
}

// ---------- главный экран ----------

public class HomeView : View
{
    public string Clock = "";
    public bool CanStart, HasBot, ReadOn, ReadAllowed, ReadCapReached, AskOpen, AskWait;
    public int LeftMinutes, TotalMinutes, AsksLeft, AsksPerDay, WordsPerUnit, MinutesPerUnit;
    public string UntilText = "", Info = "", ReadNote = "", Message = "", AskNote = "";
    public Action Start, Read, ToggleAsk, ToggleEvening, Parent;
    public Action<int> Ask;

    static string Times(int n) => $"{n} {Ru.Plural(n, "раз", "раза", "раз")}";

    public override void Paint(Painter p)
    {
        var t = p.T;
        Scene.Draw(p, TotalMinutes <= 0 ? 0 : (float)LeftMinutes / TotalMinutes);
        p.Line(Clock, 48, 36, 48, Fonts.Heavy, 28, t.Ink);
        var light = Evening ? "Дневной свет" : "Тёплый свет";
        float lw = p.Width(light, Fonts.Heavy, 16) + 70;
        p.TextButton("eve", new RectangleF(p.W - 48 - lw, 36, lw, 48), Look.Soft, light, 16, ToggleEvening, icon: Icons.Moon, iconSize: 20);

        float parentY = p.H - 68, rowY = parentY - 28 - 112;
        float y = 116, textW = Math.Min(700, p.W - 96);
        if (CanStart)
        {
            p.Line(Ru.Left(LeftMinutes), 48, y, 33, Fonts.Heavy, 24, t.Ink);
            p.Line(Ru.Time(LeftMinutes), 44, y + 33, 105, Fonts.Black, 100, t.Ink);
            y += 152;
            y += p.Para("Чем меньше времени, тем ниже солнце." + (UntilText.Length > 0 ? $" Сегодня можно до {UntilText}." : ""), 48, y, 400, Fonts.Text, 21, 29.4f, t.Ink);
        }
        else
        {
            // «Родитель заблокировал… Откроется завтра в 14:30» — первое предложение крупно, остальное под ним.
            int dot = Info.IndexOf(". ", StringComparison.Ordinal);
            string head = dot < 0 ? Info : Info[..dot], rest = dot < 0 ? "" : Info[(dot + 2)..];
            p.Line("Компьютер отдыхает", 48, y, 33, Fonts.Heavy, 24, t.Ink);
            float px = p.Wrap(head, Fonts.Black, 60, textW).Count <= 2 ? 60 : 44;
            y += 39 + p.Para(head, 46, y + 39, textW, Fonts.Black, px, px * 1.1f, t.Ink, maxLines: 4);
            if (rest.Length > 0) y += 10 + p.Para(rest, 48, y + 10, 480, Fonts.Text, 21, 29.4f, t.Ink);
        }

        float askW = Math.Min(460, p.W - 96), tileLeft = p.W - 48;
        if (AskOpen)
        {
            var note = p.Wrap(AskNote, Fonts.Text, 16, askW - 48, 3);
            float h = 24 + 30 + 16 + 60 + 7 + 14 + note.Count * 22.4f + 20;
            var r = new RectangleF(p.W - 48 - askW, rowY - 28 - h, askW, h);
            tileLeft = r.X - 28;
            p.Fill(r, 30, t.Card);
            p.Line("Сколько добавить?", r.X + 24, r.Y + 24, 30, Fonts.Heavy, 22, t.Ink);
            int dots = Math.Min(AsksPerDay, 10);
            for (int i = 0; i < dots; i++)
                p.Circle(r.Right - 24 - 5.5f - (dots - 1 - i) * 18, r.Y + 39, 5.5f, i < AsksLeft ? t.Acc : Color.FromArgb(56, t.Acc));
            float bw = (askW - 48 - 24) / 3;
            var asks = new[] { (15, "15 мин"), (30, "30 мин"), (60, "1 час") };
            for (int i = 0; i < 3; i++)
            {
                int m = asks[i].Item1;
                p.TextButton("ask" + m, new RectangleF(r.X + 24 + i * (bw + 12), r.Y + 70, bw, 60), Look.Soft, asks[i].Item2, 18, () => Ask(m), HasBot && AsksLeft > 0 && !AskWait);
            }
            for (int i = 0; i < note.Count; i++) p.Line(note[i], r.X + 24, r.Y + 151 + i * 22.4f, 22.4f, Fonts.Text, 16, t.Mut);
        }
        else if (Message.Length > 0)
        {
            // Ответы службы и родителя: карточка над кнопками.
            float mw = Math.Min(620, tileLeft - 48);
            var lines = p.Wrap(Message, Fonts.Text, 18, mw - 48, 3);
            float h = lines.Count * 25 + 30, wide = lines.Max(l => p.Width(l, Fonts.Text, 18)) + 48;
            var r = new RectangleF(48, rowY - 24 - h, wide, h);
            p.Fill(r, 26, t.Card);
            for (int i = 0; i < lines.Count; i++) p.Line(lines[i], r.X + 24, r.Y + 15 + i * 25, 25, Fonts.Text, 18, t.Ink);
        }

        int n = ReadOn ? 3 : 2;
        float w = (p.W - 96 - 18 * (n - 1)) / n, x = 48;
        p.BigButton("start", new RectangleF(x, rowY, w, 112), Look.Main, Icons.Play, "Начать",
            CanStart ? "Время пойдёт" : LeftMinutes > 0 ? "Сейчас закрыто" : "На сегодня всё", Start, CanStart, fillIcon: true);
        x += w + 18;
        if (ReadOn)
        {
            p.BigButton("read", new RectangleF(x, rowY, w, 112), Look.Green, Icons.Book, "Почитать",
                !ReadAllowed ? ReadNote : ReadCapReached ? "Минут уже максимум, но книга ждёт" : $"{WordsPerUnit} {Ru.Plural(WordsPerUnit, "слово", "слова", "слов")} = +{MinutesPerUnit} {Ru.Plural(MinutesPerUnit, "минута", "минуты", "минут")}", Read, ReadAllowed);
            x += w + 18;
        }
        p.BigButton("ask", new RectangleF(x, rowY, w, 112), Look.Soft, Icons.Plus, "Ещё время",
            !HasBot ? "Telegram-бот не подключён" : AsksLeft > 0 ? $"Сегодня доступно {Times(AsksLeft)}" : AsksPerDay > 0 ? $"Завтра снова {Times(AsksPerDay)}" : "Выключено родителем",
            ToggleAsk, HasBot && AsksPerDay > 0);
        float pw = p.Width("Я родитель", Fonts.Heavy, 15) + 40;
        p.TextButton("parent", new RectangleF((p.W - pw) / 2, parentY, pw, 44), Look.Soft, "Я родитель", 15, Parent);
    }
}

/// Дополнительные мониторы: только пейзаж.
public class SceneView : View
{
    public float Left;
    public override void Paint(Painter p) => Scene.Draw(p, Left);
}

// ---------- PIN ----------

public class PinView : View
{
    public int Length;
    public string Message = "";
    public Action<char> Key;
    public Action Delete, Back, Submit;

    public override void Paint(Painter p)
    {
        var t = p.T;
        p.G.Clear(t.Bg);
        const float kw = 92, kh = 74, gap = 16, gridW = 3 * kw + 2 * gap;
        float y = (p.H - 612) / 2, cx = p.W / 2, x0 = cx - gridW / 2;
        p.Line("PIN родителя", cx, y, 50, Fonts.Heavy, 38, t.Ink, 0.5f);
        y += 56;
        p.Line(p.Fit(Message, Fonts.Text, 17, p.W - 80), cx, y, 26, Fonts.Text, 17, t.Acc, 0.5f);
        y += 38;
        int dots = Math.Max(4, Length);
        using (var pen = new Pen(t.Ink, 2))
            for (int i = 0; i < dots; i++)
            {
                float dx = cx + (i - (dots - 1) / 2f) * (dots > 8 ? 26 : 36);
                if (i < Length) p.Circle(dx, y + 9, 9, t.Ink);
                else p.G.DrawEllipse(pen, dx - 8, y + 1, 16, 16);
            }
        y += 44;
        for (int i = 0; i < 9; i++)
        {
            char d = (char)('1' + i);
            p.TextButton("k" + d, new RectangleF(x0 + i % 3 * (kw + gap), y + i / 3 * (kh + gap), kw, kh), Look.Soft, d.ToString(), 32, () => Key(d));
        }
        y += 3 * (kh + gap);
        p.TextButton("back", new RectangleF(x0, y, kw, kh), Look.Soft, "Назад", 17, Back);
        p.TextButton("k0", new RectangleF(x0 + kw + gap, y, kw, kh), Look.Soft, "0", 32, () => Key('0'));
        p.TextButton("del", new RectangleF(x0 + 2 * (kw + gap), y, kw, kh), Look.Soft, "", 17, Delete, icon: Icons.Del, iconSize: 30);
        y += kh + 24;
        p.TextButton("ok", new RectangleF(x0, y, gridW, 64), Look.Main, "Открыть", 21, Submit, Length >= 4);
    }
}

// ---------- выбор книги ----------

public class BooksView : View
{
    public override Theme Theme => Theme.Book(Evening);
    public List<BookInfo> Books = new();
    public bool Allowed;
    public string Note = "";
    public Action Back;
    public Action<BookInfo> Open;
    float scroll, maxScroll;

    static readonly Color[] Covers = { Theme.C(0x8E3B2E), Theme.C(0x5E7A3A), Theme.C(0x2F6C8F), Theme.C(0xB4772B), Theme.C(0x6B4A86), Theme.C(0x2F7F74) };

    public override bool Wheel(float delta)
    {
        float to = Math.Clamp(scroll - delta, 0, maxScroll);
        if (to == scroll) return false;
        scroll = to;
        return true;
    }

    public override void Paint(Painter p)
    {
        var t = p.T;
        p.G.Clear(t.Bg);
        float w = Math.Min(796, p.W - 64), x = (p.W - w) / 2, y = 40;
        p.TextButton("back", new RectangleF(x, y, 52, 52), Look.Soft, "", 16, Back, icon: Icons.Back, iconSize: 26);
        p.Line("Что почитаем?", x + 72, y, 52, t.Head, 40, t.Ink);
        y += 84;
        var note = Books.Count == 0 ? "Книг пока нет. Родитель может прислать книгу через Telegram-бот." : Allowed ? "" : Note;
        if (note.Length > 0) y += p.Para(note, x, y, w, Fonts.Text, 19, 27, t.Mut) + 18;

        // Прокрутка: рисуем список в своей области, нажатия вне её не принимаем.
        float top = y, view = p.H - top - 8, step = 124 + 25;
        maxScroll = Math.Max(0, Books.Count * step + 16 - view);
        scroll = Math.Clamp(scroll, 0, maxScroll);
        var clip = p.G.Save();
        p.G.SetClip(new RectangleF(x - 10, top - 4, w + 20, view + 12), CombineMode.Intersect);
        for (int i = 0; i < Books.Count; i++)
        {
            var b = Books[i];
            var r = new RectangleF(x, top + i * step - scroll, w, 124);
            if (r.Bottom + 7 < top || r.Y > p.H) continue;
            bool done = b.Next >= b.Pages;
            int cover = b.Id.Aggregate(0, (a, c) => a * 31 + c) & 0x7fffffff;
            p.Button("b" + b.Id, r, Look.Tile, Allowed && !done && r.Y > top - 60, () => Open(b), (q, f, ink) =>
            {
                q.Fill(new RectangleF(f.X + 26, f.Y + 23, 56, 78), 7, Covers[cover % Covers.Length]);
                q.Fill(new RectangleF(f.X + 26, f.Y + 23, 6, 78), 2, Color.FromArgb(50, 0, 0, 0));
                q.Line(q.Fit(b.Title, Fonts.ReadBold, 25, f.Width - 140), f.X + 106, f.Y + 27, 36, Fonts.ReadBold, 25, ink);
                q.Line(done ? "Прочитана" : $"Страница {b.Next + 1} из {b.Pages}", f.X + 106, f.Y + 68, 26, Fonts.Text, 17, t.Mut);
            });
        }
        p.G.Restore(clip);
    }
}

// ---------- страница книги ----------

public class ReadView : View
{
    public override Theme Theme => Theme.Book(Evening);
    public string Title = "", Note = "", Text = "";
    /// Слова страницы с местом в тексте и какие из них уже услышаны.
    public List<(string word, int start, int length)> Words = new();
    public bool[] Matched = Array.Empty<bool>();
    public float Size = 32, Progress, Level;
    public bool NextEnabled;
    public string NextText = "Готово, дальше";
    /// Слово, до которого дошёл ребёнок: за ним и прокручивается страница.
    public int Place = -1;
    public Action Finish, Smaller, Larger, ToggleEvening, Next;
    public RectangleF MicArea;

    record Piece(string Text, float X, float Y, int Word);
    List<Piece> pieces = new();
    (string, float, float) layoutKey;
    float contentH, viewH, scroll, scrollTo;
    int lastPlace = -1;
    float LineH => (float)Math.Round(Size * 1.62f);

    public bool Animating => Math.Abs(scrollTo - scroll) > 0.5f;
    public void Animate() => scroll = Math.Abs(scrollTo - scroll) < 1 ? scrollTo : scroll + (scrollTo - scroll) * 0.22f;

    public void Reset() { scroll = scrollTo = 0; lastPlace = Place = -1; }

    public override bool Wheel(float delta)
    {
        float to = Math.Clamp(scrollTo - delta, 0, Math.Max(0, contentH - viewH));
        if (to == scrollTo) return false;
        scroll = scrollTo = to;
        return true;
    }

    /// Раскладывает текст по строкам. Каждый кусок — слово вместе со знаками вокруг него.
    void Layout(Painter p, float width)
    {
        if (layoutKey == (Text, Size, width)) return;
        if (layoutKey.Item1 == Text) lastPlace = -1; // сменили размер букв: находим место чтения заново
        layoutKey = (Text, Size, width);
        pieces = new List<Piece>();
        float x = 0, y = 0, space = p.Width(" ", Fonts.Read, Size);
        int i = 0, word = 0;
        while (i < Text.Length)
        {
            if (Text[i] == '\n') { x = 0; y += LineH * 1.25f; i++; continue; }
            if (Text[i] == ' ') { i++; continue; }
            int end = i;
            while (end < Text.Length && Text[end] is not (' ' or '\n')) end++;
            // «что-то» — два слова в одном куске текста: красим их отдельно, но не разрываем строку между ними.
            var parts = new List<(string s, int w)>();
            int from = i;
            while (word < Words.Count && Words[word].start < end)
            {
                int to = word + 1 < Words.Count && Words[word + 1].start < end ? Words[word + 1].start : end;
                parts.Add((Text[from..to], word));
                from = to;
                word++;
            }
            if (parts.Count == 0) parts.Add((Text[i..end], word - 1)); // тире и числа — как слово перед ними
            var widths = parts.Select(q => p.Width(q.s, Fonts.Read, Size)).ToList();
            if (x > 0 && x + widths.Sum() > width) { x = 0; y += LineH; }
            for (int k = 0; k < parts.Count; k++) { pieces.Add(new Piece(parts[k].s, x, y, parts[k].w)); x += widths[k]; }
            x += space;
            i = end;
        }
        contentH = y + LineH;
    }

    public override void Paint(Painter p)
    {
        var t = p.T;
        p.G.Clear(t.Bg);
        float w = Math.Min(1000, p.W - 80), x = (p.W - w) / 2, y = 24;

        p.TextButton("finish", new RectangleF(x, y, 164, 48), Look.Soft, "Закончить", 17, Finish, icon: Icons.Back, iconSize: 22);
        float right = x + w;
        p.TextButton("eve", new RectangleF(right - 52, y, 52, 48), Look.Soft, "", 16, ToggleEvening, icon: Icons.Moon, iconSize: 22);
        p.TextButton("larger", new RectangleF(right - 116, y, 52, 48), Look.Soft, "А", 25, Larger, Size < 44);
        p.TextButton("smaller", new RectangleF(right - 180, y, 52, 48), Look.Soft, "А", 16, Smaller, Size > 22);
        p.Line(p.Fit(Title, Fonts.Heavy, 17, w - 164 - 180 - 40), (x + 164 + right - 180) / 2, y, 48, Fonts.Heavy, 17, t.Ink, 0.5f);

        float footY = p.H - 26 - 7 - 64;
        float top = y + 48 + 18, bottom = footY - 18;
        viewH = bottom - top - 32;
        float tw = Math.Min(860, w - 96), tx = (p.W - tw) / 2;
        Layout(p, tw);

        // Следим за чтением: двигаем страницу, только когда строка уходит из верхней половины экрана.
        if (Place != lastPlace)
        {
            lastPlace = Place;
            var piece = pieces.FirstOrDefault(q => q.Word == Place);
            float at = piece == null ? 0 : piece.Y - scrollTo;
            if (piece != null && (at < viewH * 0.08f || at + LineH > viewH * 0.55f)) scrollTo = piece.Y - viewH * 0.3f;
        }
        scrollTo = Math.Clamp(scrollTo, 0, Math.Max(0, contentH - viewH));
        scroll = Math.Clamp(scroll, 0, Math.Max(0, contentH - viewH));

        var clip = p.G.Save();
        p.G.SetClip(new RectangleF(tx - 10, top, tw + 20, bottom - top), CombineMode.Intersect);
        var visible = p.G.VisibleClipBounds;
        foreach (var q in pieces)
        {
            float py = top + 16 + q.Y - scroll;
            if (py + LineH < visible.Top || py > visible.Bottom) continue;
            bool read = q.Word >= 0 && q.Word < Matched.Length && Matched[q.Word];
            p.Line(q.Text, tx + q.X, py, LineH, Fonts.Read, Size, read ? t.Accent : t.Ink);
        }
        p.G.Restore(clip);
        if (contentH > viewH + 1)
        {
            float h = bottom - top, bar = Math.Max(40, h * viewH / contentH);
            p.Fill(new RectangleF(right - 8, top, 8, h), 4, t.Track);
            p.Fill(new RectangleF(right - 8, top + (h - bar) * scroll / (contentH - viewH), 8, bar), 4, t.Mut);
        }

        // Микрофон: круг вокруг него растёт от громкости голоса.
        float cy = footY + 32;
        MicArea = new RectangleF(x - 14, cy - 46, 92, 92);
        p.Circle(x + 28, cy, 28 + 16 * Math.Min(1, Level * 3), t.Halo);
        p.Circle(x + 28, cy, 28, t.Ok);
        p.Icon(Icons.Mic, x + 15, cy - 13, 26, t.OnOk);
        const float nw = 214;
        float bx = x + 80, bw = w - 80 - nw - 24;
        if (p.Width(Note, Fonts.Heavy, 18) <= bw) p.Line(Note, bx, footY + 6, 26, Fonts.Heavy, 18, t.Ink);
        else p.Para(Note, bx, footY - 8, bw, Fonts.Heavy, 16, 21, t.Ink, maxLines: 2);
        p.Fill(new RectangleF(bx, footY + 42, bw, 12), 6, t.Track);
        if (Progress > 0) p.Fill(new RectangleF(bx, footY + 42, Math.Max(12, bw * Math.Min(1, Progress)), 12), 6, t.Ok);
        p.TextButton("next", new RectangleF(right - nw, footY, nw, 64), Look.Main, NextText, NextText.Length > 15 ? 18 : 20, Next, NextEnabled);
    }
}

// ---------- перерыв для глаз ----------

public class BreakView : View
{
    public const int Seconds = 20;
    public override Theme Theme => Theme.Book(Evening);
    public int Left = Seconds;
    public Action Done;

    public override void Paint(Painter p)
    {
        var t = p.T;
        p.G.Clear(t.Bg);
        float cx = p.W / 2, y = (p.H - 514) / 2;
        p.Ring(cx, y + 120, 104, 15.5f, (float)Left / Seconds, t.Track, t.Ok);
        p.Line(Left.ToString(), cx, y, 240, Fonts.Heavy, 76, t.Ink, 0.5f);
        y += 266;
        p.Line("Посмотри в окно", cx, y, 62, t.Head, 50, t.Ink, 0.5f);
        y += 80;
        y += p.Para("Найди что-нибудь далеко и смотри туда 20 секунд. Глаза отдохнут, а время на паузе.", cx - 240, y, 480, Fonts.Text, 21, 31.5f, t.Mut, 0.5f) + 26;
        p.TextButton("done", new RectangleF(cx - 130, y, 260, 68), Look.Main, "Вернуться", 21, Done, Left <= 0);
    }
}

// ---------- окошко на рабочем столе ----------

public class PanelView : View
{
    public enum Mode { Full, Pill, Message }
    public Mode Show;
    public int LeftMinutes;
    /// Компьютер открыт подарком или PIN, баланс не тратится.
    public string OpenUntil = "";
    public bool Session;
    public string Message = "";
    /// Кнопки под сообщением: «ещё время» или «перерыв».
    public bool OfferTime, OfferBreak;
    public Action Stop, Break, Collapse, Expand, Close;
    public Action<int> Ask;

    /// Поля вокруг карточки под тень.
    public const float Pad = 14;
    public SizeF Size = new(400, 200);

    string Small => Session ? Ru.Left(LeftMinutes).ToLowerInvariant() : "";

    /// Считает нужный размер (без полей). Вызывается перед созданием картинки.
    public void Measure(Painter p)
    {
        Size = Show switch
        {
            Mode.Pill => new SizeF(p.Width(PillText, Fonts.Heavy, 18) + 66, 46),
            Mode.Message => new SizeF(400, 24 + 20 + 6 + p.Wrap(Message, Fonts.Text, 18, 352, 6).Count * 25 + (OfferTime || OfferBreak ? 16 + 52 + 7 : 0) + 22),
            _ => new SizeF(400, 24 + 24 + 52 + 16 + (Session ? 60 + 7 + 14 : 0) + 52 + 7 + 22),
        };
    }

    string PillText => Session ? LeftMinutes < 60 ? $"{LeftMinutes} мин" : LeftMinutes % 60 == 0 ? $"{LeftMinutes / 60} ч" : $"{LeftMinutes / 60} ч {LeftMinutes % 60} мин" : $"до {OpenUntil}";

    public override void Paint(Painter p)
    {
        var t = p.T;
        var r = new RectangleF(Pad, Pad, Size.Width, Size.Height);
        float rad = Show == Mode.Pill ? 23 : 30;
        for (int i = 5; i > 0; i--) p.Fill(RectangleF.Inflate(new RectangleF(r.X, r.Y + 3, r.Width, r.Height), i * 1.8f, i * 1.8f), rad + i * 1.8f, Color.FromArgb(9, 0, 20, 40));
        p.Fill(r, rad, t.Card);
        if (Show == Mode.Pill)
        {
            p.Hits.Add(new Hit { Id = "pill", R = r, Enabled = true, Click = Expand });
            p.Circle(r.X + 26, r.Y + 23, 13, t.Glow);
            p.Circle(r.X + 26, r.Y + 23, 9, t.Sun);
            p.Line(PillText, r.X + 47, r.Y, r.Height, Fonts.Heavy, 18, t.Ink);
            return;
        }
        float x = r.X + 24, y = r.Y + 24, w = r.Width - 48;
        var corner = new RectangleF(r.Right - 52, r.Y + 14, 38, 38);
        bool msg = Show == Mode.Message;
        p.Hits.Add(new Hit { Id = "corner", R = corner, Enabled = true, Click = msg ? Close : Collapse });
        p.Icon(msg ? Icons.Cross : Icons.Down, corner.X + 8, corner.Y + 8, 22, t.Mut);
        if (msg)
        {
            p.Line(App.Title, x, y, 20, Fonts.Heavy, 14, t.Mut);
            y += 26;
            y += p.Para(Message, x, y, 352, Fonts.Text, 18, 25, t.Ink, maxLines: 6) + 16;
            float half = (w - 12) / 2;
            if (OfferTime)
            {
                p.TextButton("a30", new RectangleF(x, y, half, 52), Look.Soft, "Ещё 30 мин", 17, () => Ask(30));
                p.TextButton("a60", new RectangleF(x + half + 12, y, half, 52), Look.Soft, "Ещё 1 час", 17, () => Ask(60));
            }
            else if (OfferBreak)
            {
                p.TextButton("break", new RectangleF(x, y, w - 112, 52), Look.Main, "Перерыв", 17, Break, icon: Icons.Eye, iconSize: 22);
                p.TextButton("later", new RectangleF(x + w - 100, y, 100, 52), Look.Soft, "Позже", 17, Close);
            }
            return;
        }
        p.Line(Session ? "Время идёт, " + Small : "Компьютер открыт", x, y, 24, Fonts.Text, 16, t.Mut);
        p.Line(Session ? Ru.Time(LeftMinutes) : "до " + OpenUntil, x - 1, y + 24, 52, Fonts.Heavy, 40, t.Ink);
        y += 92;
        if (Session)
        {
            p.TextButton("stop", new RectangleF(x, y, w, 60), Look.Main, "Закончить и сохранить", 19, Stop, icon: Icons.Pause);
            y += 81;
        }
        p.TextButton("break", new RectangleF(x, y, w, 52), Look.Soft, "Перерыв для глаз", 17, Break, icon: Icons.Eye, iconSize: 22);
    }
}
