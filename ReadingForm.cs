namespace SafeKids;

/// Экран чтения вслух: выбор книги, страница крупным шрифтом, прочитанные слова меняют цвет.
/// Сама программа только показывает прогресс; засчитывает страницу и даёт минуты служба.
public class ReadingForm : CanvasForm
{
    readonly AgentContext agent;
    readonly BooksView books = new();
    readonly ReadView page = new();
    readonly BreakView rest = new();
    readonly ChildPrefs.Data prefs = ChildPrefs.Load();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };

    SpeechListener listener;
    Book book;
    int pageIndex;
    List<(string word, int start, int length)> pageWords = new();
    bool[] matched = Array.Empty<bool>();
    int matchedCount;
    bool sending;
    DateTime sentUtc;
    /// Что сказать вместо обычного «Слушаю…», и до какого времени.
    string notice = "";
    DateTime noticeUntil;
    string problem = "";
    DateTime restUntil, lastRest = DateTime.UtcNow;

    public ReadingForm(AgentContext agent) : base(Screen.PrimaryScreen!.Bounds)
    {
        this.agent = agent;
        page.Size = prefs.ReadSize;
        books.Back = Close;
        books.Open = b => _ = OpenBook(b);
        page.Finish = () =>
        {
            // Страница уже прочитана, но ещё не отправлена — не теряем её.
            if (ReadEnough) Submit();
            Close();
        };
        page.Next = Submit;
        page.Smaller = () => Resize_(-3);
        page.Larger = () => Resize_(3);
        page.ToggleEvening = agent.ToggleEvening;
        rest.Done = EndRest;
        timer.Tick += (_, _) => { CheckTimeout(); TickRest(); RefreshInfo(); };
        timer.Start();
        agent.ReadingAnswer += OnAnswer;
        ShowBooks();
    }

    void Resize_(float d)
    {
        page.Size = prefs.ReadSize = Math.Clamp(page.Size + d, 20, 44);
        ChildPrefs.Save(prefs);
        Invalidate();
    }

    ReadingStatus R => agent.Reading;

    void Tell(string text, int seconds = 8) { notice = text; noticeUntil = DateTime.UtcNow.AddSeconds(seconds); RefreshInfo(); }

    int settle;
    string shown = "";

    /// Обновляет подписи; перерисовывает, только если что-то изменилось.
    public void RefreshInfo()
    {
        View.Evening = agent.Evening;
        var r = R;
        if (View == books)
        {
            books.Books = r?.Books ?? new();
            books.Allowed = r != null && r.Allowed;
            books.Note = r?.Note ?? "Нет связи со службой. Подожди немного.";
        }
        page.Note = DateTime.UtcNow < noticeUntil ? notice : problem.Length > 0 ? problem : sending ? "Проверяю страницу…" : Listening(r);
        page.NextEnabled = ReadEnough;
        page.Progress = pageWords.Count == 0 ? 0 : (float)matchedCount / pageWords.Count;
        var key = string.Join('|', View.GetType().Name, agent.Evening, page.Note, page.NextEnabled, page.Progress, rest.Left, books.Allowed, books.Note, string.Join(',', books.Books.Select(b => b.Id + b.Next)));
        if (key == shown) return;
        shown = key;
        Invalidate();
    }

    string Listening(ReadingStatus r)
    {
        if (r == null) return "Нет связи со службой. Подожди немного.";
        if (!r.Allowed) return r.Note;
        if (matchedCount == pageWords.Count) return "Вся страница прочитана";
        if (r.TodayMinutes >= r.CapMinutes) return "Слушаю. Минут уже максимум, но место в книге сохранится";
        int need = r.WordsPerUnit - r.Bank - matchedCount;
        return need > 0 ? $"Слушаю. До +{r.MinutesPerUnit} минут: {need} {Ru.Plural(need, "слово", "слова", "слов")}" : $"Слушаю. +{r.MinutesPerUnit} минут уже есть, дочитай страницу";
    }

    protected override bool AnimateView()
    {
        if (View != page) return false;
        if (page.Animating) { page.Animate(); return true; }
        return settle-- > 0; // куда прокручивать, выясняется при рисовании, ждём его
    }

    // ---------- выбор книги ----------

    void ShowBooks()
    {
        StopListening();
        book = null;
        View = books;
        RefreshInfo();
    }

    async Task OpenBook(BookInfo info)
    {
        try { book = Book.Load(info.Id); }
        catch (Exception e) { Log.Write("book open: " + e.Message); book = null; return; }
        pageIndex = Math.Min(info.Next, book.Pages.Count - 1);
        View = page;
        ShowPage();
        if (listener != null) return;
        problem = "Включаю микрофон…";
        RefreshInfo();
        try
        {
            var l = await SpeechListener.Start(SynchronizationContext.Current!);
            if (IsDisposed || book == null) { l.Dispose(); return; } // успели закрыть, пока загружалось распознавание
            listener = l;
            listener.Heard += OnHeard;
            listener.Level += v => { page.Level = v; if (View == page) InvalidateView(page.MicArea); };
            listener.Pause += OnPause;
            problem = "";
            Tell("Читай вслух: услышанные слова поменяют цвет");
        }
        catch (Exception e)
        {
            Log.Write("speech start: " + e);
            problem = e.Message.Contains("икрофон") ? e.Message : "Не получилось включить распознавание речи. Закрой чтение и открой снова.";
        }
        RefreshInfo();
    }

    void ShowPage()
    {
        page.Title = $"{agent.Reading?.Books.FirstOrDefault(b => b.Id == book.Id)?.Title}, страница {pageIndex + 1} из {book.Pages.Count}";
        page.Text = book.Pages[pageIndex];
        page.Words = pageWords = Words.WithPos(page.Text);
        page.Matched = matched = new bool[pageWords.Count];
        page.Reset();
        matchedCount = 0;
        sending = false;
        listener?.Restart();
        RefreshInfo();
        Invalidate();
    }

    // ---------- перерыв для глаз ----------

    /// После засчитанной страницы, если с прошлого перерыва прошло достаточно времени.
    void MaybeRest()
    {
        int every = agent.Status.BreakEveryMinutes;
        if (every <= 0 || (DateTime.UtcNow - lastRest).TotalMinutes < every) return;
        rest.Left = BreakView.Seconds;
        restUntil = DateTime.UtcNow.AddSeconds(BreakView.Seconds);
        agent.BreakStarted();
        View = rest;
    }

    void TickRest()
    {
        if (View == rest) rest.Left = Math.Max(0, (int)Math.Ceiling((restUntil - DateTime.UtcNow).TotalSeconds));
    }

    void EndRest()
    {
        lastRest = DateTime.UtcNow;
        if (book == null) { ShowBooks(); return; }
        View = page;
        listener?.Restart(); // что говорили во время перерыва, к странице не относится
        RefreshInfo();
    }

    // ---------- распознавание ----------

    void OnHeard(List<RecWord> finals, string partial)
    {
        if (book == null || sending || View != page) return;
        var heard = finals.Select(f => Words.Norm(f.W)).Concat(Words.Of(partial)).ToList();
        var m = Words.Match(pageWords.Select(p => p.word).ToList(), heard);
        bool changed = !m.SequenceEqual(matched);
        page.Matched = matched = m;
        matchedCount = m.Count(v => v);
        RefreshInfo();
        if (!changed) return;
        Invalidate();
        settle = 5;
        StartAnimation(); // плавно прокручиваем к месту, где читают
    }

    void OnPause()
    {
        if (book == null || sending || View != page || pageWords.Count == 0) return;
        double pct = 100.0 * matchedCount / pageWords.Count;
        // Дочитал до конца страницы и сделал паузу — переходим сами.
        bool tail = matched.Skip(Math.Max(0, matched.Length - 6)).Any(v => v);
        if (pct >= 90 || (pct >= (R?.MatchPercent ?? 60) && tail)) Submit();
    }

    /// Прочитано достаточно слов, чтобы страницу можно было засчитать.
    bool ReadEnough => book != null && !sending && pageWords.Count > 0 && 100.0 * matchedCount / pageWords.Count >= (R?.MatchPercent ?? 60);

    void Submit()
    {
        if (book == null || sending || listener == null) return;
        sending = true;
        sentUtc = DateTime.UtcNow;
        var words = listener.Finish();
        if (!agent.SendReading(new InboxRequest { Kind = "read", Book = book.Id, Page = pageIndex, Words = words }))
        {
            sending = false;
            Tell("Не удалось отправить страницу на проверку. Нажми «Готово, дальше» ещё раз.");
            return;
        }
        noticeUntil = DateTime.MinValue;
        RefreshInfo();
    }

    /// Ответ службы: засчитана страница или нет.
    void OnAnswer(AgentEvent e)
    {
        if (book == null || !sending || e.Book != book.Id || e.Page != pageIndex) return;
        sending = false;
        if (e.Ok == true) { NextPage(); MaybeRest(); }
        else ShowPage();
        Tell(e.Text, 12);
    }

    void CheckTimeout()
    {
        if (!sending || (DateTime.UtcNow - sentUtc).TotalSeconds < 20) return;
        sending = false;
        ShowPage();
        Tell("Служба не ответила. Прочитай страницу ещё раз.", 12);
    }

    void NextPage()
    {
        // Родитель мог переставить книгу вперёд командой /page.
        int to = Math.Max(pageIndex + 1, R?.Books.FirstOrDefault(b => b.Id == book.Id)?.Next ?? 0);
        if (to >= book.Pages.Count)
        {
            ShowBooks();
            return;
        }
        pageIndex = to;
        ShowPage();
    }

    void StopListening()
    {
        listener?.Dispose();
        listener = null;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Stop();
        agent.ReadingAnswer -= OnAnswer;
        StopListening();
        base.OnFormClosed(e);
    }
}
