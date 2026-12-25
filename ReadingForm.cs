namespace SafeKids;

/// Экран чтения вслух: выбор книги, страница крупным шрифтом, подсветка прочитанных слов.
/// Сама программа только показывает прогресс; засчитывает страницу и даёт минуты служба.
public class ReadingForm : Form
{
    static readonly Color Bg = Color.FromArgb(24, 28, 40);
    static readonly Color Fg = Color.FromArgb(235, 238, 245);
    static readonly Color Muted = Color.FromArgb(150, 160, 180);
    static readonly Color Done = Color.FromArgb(120, 220, 140);
    static readonly Color Accent = Color.FromArgb(76, 130, 255);

    readonly AgentContext agent;
    readonly Label header = new(), today = new(), status = new(), message = new();
    readonly RichTextBox page = new();
    readonly Panel bar = new(), barFill = new(), level = new(), levelFill = new();
    readonly Button next = new(), skip = new(), close = new();
    readonly FlowLayoutPanel books = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };

    SpeechListener listener;
    Book book;
    int pageIndex;
    List<(string word, int start, int length)> pageWords = new();
    bool[] matched = Array.Empty<bool>();
    int matchedCount;
    bool sending;
    DateTime sentUtc;
    DateTime pageStartedUtc;
    bool closing;

    public ReadingForm(AgentContext agent)
    {
        this.agent = agent;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.PrimaryScreen!.Bounds;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Bg;
        ForeColor = Fg;
        Text = "SafeKids — чтение";
        BuildUi();
        timer.Tick += (_, _) => { RefreshInfo(); CheckTimeout(); };
        timer.Start();
        agent.Message += OnMessage;
        agent.ReadingAnswer += OnAnswer;
        ShowBooks();
    }

    void BuildUi()
    {
        int w = Math.Min(1200, ClientSize.Width - 80);
        int x = (ClientSize.Width - w) / 2;
        int y = 30;

        Lbl(header, "", 20, Fg, x, y, w - 220, 44, ContentAlignment.MiddleLeft, FontStyle.Bold);
        Btn(close, "✕ Закончить", Color.FromArgb(60, 66, 85), x + w - 200, y, 200, 44);
        close.Click += (_, _) =>
        {
            // Страница уже прочитана, но ещё не отправлена — не теряем её.
            if (ReadEnough) Submit();
            Close();
        };
        y += 50;
        Lbl(today, "", 13, Muted, x, y, w, 30, ContentAlignment.MiddleLeft);
        y += 40;

        int pageH = ClientSize.Height - y - 230;
        page.SetBounds(x, y, w, pageH);
        page.ReadOnly = true;
        page.BorderStyle = BorderStyle.None;
        page.BackColor = Bg;
        page.ForeColor = Fg;
        page.Font = new Font("Segoe UI", 26);
        page.ScrollBars = RichTextBoxScrollBars.Vertical;
        page.TabStop = false;
        page.Cursor = Cursors.Arrow;
        page.Enter += (_, _) => next.Focus();
        Controls.Add(page);

        books.SetBounds(x, y, w, pageH);
        books.FlowDirection = FlowDirection.TopDown;
        books.WrapContents = false;
        books.AutoScroll = true;
        Controls.Add(books);
        y += pageH + 16;

        bar.SetBounds(x, y, w, 14);
        bar.BackColor = Color.FromArgb(50, 56, 75);
        barFill.SetBounds(0, 0, 0, 14);
        barFill.BackColor = Done;
        bar.Controls.Add(barFill);
        Controls.Add(bar);
        y += 24;

        level.SetBounds(x, y + 12, 24, 40);
        level.BackColor = Color.FromArgb(50, 56, 75);
        levelFill.BackColor = Accent;
        level.Controls.Add(levelFill);
        Controls.Add(level);
        Lbl(status, "", 15, Fg, x + 40, y, w - 40 - 520, 64, ContentAlignment.MiddleLeft);
        Btn(skip, "Пропустить страницу", Color.FromArgb(60, 66, 85), x + w - 510, y + 6, 240, 52);
        skip.Visible = false;
        Btn(next, "Готово, дальше ▶", Accent, x + w - 250, y + 6, 250, 52);
        next.Click += (_, _) => Submit();
        y += 74;
        Lbl(message, "", 14, Color.FromArgb(255, 210, 120), x, y, w, 50, ContentAlignment.MiddleLeft);
    }

    void Lbl(Label l, string text, float size, Color color, int x, int y, int w, int h, ContentAlignment align, FontStyle style = FontStyle.Regular)
    {
        l.Text = text; l.Font = new Font("Segoe UI", size, style); l.ForeColor = color;
        l.AutoSize = false; l.TextAlign = align; l.SetBounds(x, y, w, h);
        Controls.Add(l);
    }

    void Btn(Button b, string text, Color bg, int x, int y, int w, int h)
    {
        b.Text = text; b.Font = new Font("Segoe UI", 13); b.FlatStyle = FlatStyle.Flat;
        b.BackColor = bg; b.ForeColor = Color.White; b.Cursor = Cursors.Hand;
        b.FlatAppearance.BorderSize = 0; b.SetBounds(x, y, w, h);
        Controls.Add(b);
    }

    ReadingStatus R => agent.Reading;

    void RefreshInfo()
    {
        var r = R;
        if (r == null) return;
        int left = Math.Max(0, r.WordsPerUnit - r.Bank);
        today.Text = $"Сегодня заработано {r.TodayMinutes} из {r.CapMinutes} мин. "
                     + (r.TodayMinutes < r.CapMinutes ? $"До следующих +{r.MinutesPerUnit} мин осталось прочитать {left} слов." : "Лимит на сегодня набран.");
        if (!r.Allowed && book != null && !sending) status.Text = r.Note;
    }

    void OnMessage(string text) => message.Text = text;

    // ---------- выбор книги ----------

    void ShowBooks()
    {
        StopListening();
        book = null;
        header.Text = "📖 Выбери книгу";
        page.Visible = false;
        books.Visible = true;
        next.Visible = skip.Visible = bar.Visible = level.Visible = false;
        books.Controls.Clear();
        var r = R;
        RefreshInfo();
        if (r == null || r.Books.Count == 0)
        {
            status.Text = "Книг пока нет. Попроси родителя отправить книгу в Telegram-бот.";
            return;
        }
        status.Text = r.Allowed ? "" : r.Note;
        foreach (var b in r.Books)
        {
            bool finished = b.Next >= b.Pages;
            var btn = new Button
            {
                Text = $"{b.Title}    ·    {(finished ? "прочитана ✓" : $"стр. {b.Next + 1} из {b.Pages}")}",
                Font = new Font("Segoe UI", 16), FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft,
                BackColor = Color.FromArgb(40, 46, 64), ForeColor = finished ? Muted : Fg, Cursor = Cursors.Hand,
                Width = books.Width - 30, Height = 64, Margin = new Padding(0, 0, 0, 10), Enabled = !finished && r.Allowed,
            };
            btn.FlatAppearance.BorderSize = 0;
            var info = b;
            btn.Click += async (_, _) => await OpenBook(info);
            books.Controls.Add(btn);
        }
    }

    async Task OpenBook(BookInfo info)
    {
        try { book = Book.Load(info.Id); }
        catch (Exception e) { status.Text = "Не удалось открыть книгу: " + e.Message; return; }
        pageIndex = Math.Min(info.Next, book.Pages.Count - 1);
        books.Visible = false;
        page.Visible = true;
        next.Visible = bar.Visible = level.Visible = true;
        skip.Visible = false; // пропуск страниц убран: так можно было пролистать всю книгу
        ShowPage();
        if (listener == null)
        {
            status.Text = "Включаю микрофон…";
            try
            {
                listener = await SpeechListener.Start(SynchronizationContext.Current!);
                listener.Heard += OnHeard;
                listener.Level += v => levelFill.SetBounds(0, (int)(40 * (1 - Math.Min(1, v * 3))), 24, 40);
                listener.Pause += OnPause;
                status.Text = "🎤 Читай вслух. Слова, которые я услышал, станут зелёными.";
            }
            catch (Exception e)
            {
                Log.Write("speech start: " + e);
                status.Text = "Не получилось включить распознавание речи: " + e.Message;
            }
        }
    }

    void ShowPage()
    {
        header.Text = $"📖 {agent.Reading?.Books.FirstOrDefault(b => b.Id == book.Id)?.Title} — стр. {pageIndex + 1} из {book.Pages.Count}";
        page.Text = book.Pages[pageIndex];
        page.SelectAll();
        page.SelectionColor = Fg;
        page.Select(0, 0);
        pageWords = Words.WithPos(page.Text);
        matched = new bool[pageWords.Count];
        matchedCount = 0;
        pageStartedUtc = DateTime.UtcNow;
        sending = false;
        listener?.Restart();
        UpdateProgress();
    }

    // ---------- распознавание ----------

    void OnHeard(List<RecWord> finals, string partial)
    {
        if (book == null || sending) return;
        var heard = finals.Select(f => Words.Norm(f.W)).Concat(Words.Of(partial)).ToList();
        var m = Words.Match(pageWords.Select(p => p.word).ToList(), heard);
        page.SuspendLayout();
        for (int i = 0; i < m.Length; i++)
        {
            if (m[i] == matched[i]) continue;
            page.Select(pageWords[i].start, pageWords[i].length);
            page.SelectionColor = m[i] ? Done : Fg;
        }
        page.Select(0, 0);
        page.ResumeLayout();
        matched = m;
        matchedCount = m.Count(v => v);
        UpdateProgress();
    }

    void OnPause()
    {
        if (book == null || sending || pageWords.Count == 0) return;
        double pct = 100.0 * matchedCount / pageWords.Count;
        // Дочитал до конца страницы и сделал паузу — переходим сами.
        bool tail = matched.Skip(Math.Max(0, matched.Length - 6)).Any(v => v);
        if (pct >= 90 || (pct >= (R?.MatchPercent ?? 60) && tail)) Submit();
    }

    void UpdateProgress()
    {
        double pct = pageWords.Count == 0 ? 0 : (double)matchedCount / pageWords.Count;
        barFill.Width = (int)(bar.Width * pct);
        next.Enabled = ReadEnough;
    }

    /// Прочитано достаточно слов, чтобы страницу можно было засчитать.
    bool ReadEnough => book != null && !sending && pageWords.Count > 0 && 100.0 * matchedCount / pageWords.Count >= (R?.MatchPercent ?? 60);

    void Submit()
    {
        if (book == null || sending || listener == null) return;
        sending = true;
        sentUtc = DateTime.UtcNow;
        next.Enabled = skip.Enabled = false;
        var words = listener.Finish();
        if (!agent.SendReading(new InboxRequest { Kind = "read", Book = book.Id, Page = pageIndex, Words = words }))
        {
            status.Text = "Не удалось отправить страницу на проверку.";
            sending = false;
            skip.Enabled = true;
            return;
        }
        status.Text = "Проверяю страницу…";
    }

    /// Ответ службы: засчитана страница или нет.
    void OnAnswer(AgentEvent e)
    {
        if (book == null || !sending || e.Book != book.Id || e.Page != pageIndex) return;
        sending = false;
        skip.Enabled = true;
        message.Text = e.Text;
        if (e.Ok == true) NextPage();
        else
        {
            ShowPage();
            status.Text = "Попробуй эту страницу ещё раз.";
        }
    }

    void CheckTimeout()
    {
        if (!sending || (DateTime.UtcNow - sentUtc).TotalSeconds < 20) return;
        sending = false;
        skip.Enabled = true;
        ShowPage();
        status.Text = "Служба SafeKids не ответила. Прочитай страницу ещё раз.";
    }

    void Skip()
    {
        if (book == null || sending) return;
        agent.SendReading(new InboxRequest { Kind = "skip", Book = book.Id, Page = pageIndex });
        NextPage();
    }

    void NextPage()
    {
        // Родитель мог переставить книгу вперёд командой /page.
        int to = Math.Max(pageIndex + 1, R?.Books.FirstOrDefault(b => b.Id == book.Id)?.Next ?? 0);
        if (to >= book.Pages.Count)
        {
            message.Text = "🎉 Книга закончилась! Выбери другую.";
            ShowBooks();
            return;
        }
        pageIndex = to;
        ShowPage();
        status.Text = "🎤 Читай дальше.";
    }

    void StopListening()
    {
        listener?.Dispose();
        listener = null;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        closing = true;
        timer.Stop();
        agent.Message -= OnMessage;
        agent.ReadingAnswer -= OnAnswer;
        StopListening();
        base.OnFormClosed(e);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80; // не показывать в Alt+Tab
            return cp;
        }
    }

    public bool IsClosing => closing;
}
