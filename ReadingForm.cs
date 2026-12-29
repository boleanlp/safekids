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
    List<string> words = new();
    ReadMatch.Result match = new();
    /// Что услышано на этой странице (для службы и журнала) и когда ребёнок начал её читать.
    List<RecWord> heardWords = new();
    string heardPartial = "";
    /// Нажали «Закончить», пока страница ещё отправляется.
    bool closeWhenSent;
    DateTime firstWordUtc;
    /// Просьба засчитать страницу отправлена родителю.
    bool asked;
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
            if (submitting) closeWhenSent = true;
            else if (ReadEnough) { closeWhenSent = true; Submit(); }
            else { LeavePage(); Close(); }
        };
        page.Next = () => { if (ReadEnough) Submit(); else AskParent(); };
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
        ChildPrefs.Change(p => p.ReadSize = page.Size);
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
        page.NextText = Stuck && !ReadEnough ? asked ? "Ждём родителя" : "Спросить родителя" : "Готово, дальше";
        page.NextEnabled = ReadEnough || (Stuck && !asked);
        page.Progress = match.Percent / 100f;
        var key = string.Join('|', View.GetType().Name, agent.Evening, page.Note, page.NextText, page.NextEnabled, page.Progress, rest.Left, books.Allowed, books.Note, string.Join(',', books.Books.Select(b => b.Id + b.Next)));
        if (key == shown) return;
        shown = key;
        Invalidate();
    }

    string Listening(ReadingStatus r)
    {
        if (r == null) return "Нет связи со службой. Подожди немного.";
        if (!r.Allowed) return r.Note;
        if (match.Need > 0 && match.Got == match.Need) return "Вся страница прочитана";
        if (Stuck && !ReadEnough)
            return asked ? "Родитель получил просьбу. Можно подождать или прочитать ещё раз"
                : "Я разобрал не все слова. Повтори чёрные слова или попроси родителя засчитать";
        if (r.TodayMinutes >= r.CapMinutes) return "Слушаю. Минут уже максимум, но место в книге сохранится";
        int need = r.WordsPerUnit - r.Bank - match.Count;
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
        words = pageWords.Select(p => p.word).ToList();
        match = ReadMatch.Find(words, Array.Empty<string>(), book.Names);
        page.Matched = match.Read;
        page.Reset();
        (heardWords, heardPartial) = (new(), "");
        firstWordUtc = default;
        sending = asked = false;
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
        (heardWords, heardPartial) = (finals, partial);
        if (firstWordUtc == default) firstWordUtc = DateTime.UtcNow;
        var before = match;
        match = ReadMatch.Find(words, finals.Select(f => f.W).Append(partial).SelectMany(Words.Heard).ToList(), book.Names);
        page.Matched = match.Read;
        page.Place = match.Place;
        RefreshInfo();
        if (match.Place == before.Place && match.Read.SequenceEqual(before.Read)) return;
        Invalidate();
        settle = 5;
        StartAnimation(); // плавно прокручиваем к месту, где читают
    }

    int NeedPercent => R?.MatchPercent ?? 60;

    void OnPause()
    {
        if (!ReadEnough || View != page) return;
        // Дочитал до конца страницы и сделал паузу — переходим сами.
        bool tail = match.Read.Skip(Math.Max(0, match.Read.Length - 6)).Any(v => v);
        if (match.Percent >= 90 || tail) Submit();
    }

    /// Прочитано достаточно слов, чтобы страницу можно было засчитать.
    bool ReadEnough => book != null && !sending && match.Need > 0 && match.Percent >= NeedPercent;

    /// Страницу читают уже примерно второй раз, а слов всё не хватает: распознавание не справляется.
    bool Stuck => book != null && !sending && firstWordUtc != default && match.Percent < NeedPercent
        && (DateTime.UtcNow - firstWordUtc).TotalSeconds > Math.Max(45, words.Count)
        && HeardNow().Count >= words.Count * 0.6;

    /// Всё, что услышано к этой минуте, вместе с незаконченным куском (его время — конец записи).
    List<RecWord> HeardNow()
    {
        double end = heardWords.Count == 0 ? 0 : heardWords[^1].E;
        return heardWords.Concat(Words.Heard(heardPartial).Select(w => new RecWord { W = w, S = end, E = end })).ToList();
    }

    ReadMatch.Result Match(IEnumerable<RecWord> heard) => ReadMatch.Find(words, heard.SelectMany(w => Words.Heard(w.W)).ToList(), book.Names);

    bool submitting;

    InboxRequest Request(string kind, List<RecWord> heard) =>
        new() { Kind = kind, Book = book.Id, Page = pageIndex, Words = heard.TakeLast(700).ToList(), Engine = listener?.Engine };

    async void Submit()
    {
        if (book == null || sending || listener == null) return;
        sending = submitting = true;
        sentUtc = DateTime.UtcNow;
        noticeUntil = DateTime.MinValue;
        RefreshInfo();
        var shown = HeardNow();
        var heard = await listener.Finish();
        submitting = false;
        if (IsDisposed || book == null) return;
        // В самом конце распознавание могло передумать. Если из-за этого слов стало мало, верим тому, что уже показали.
        if (Match(heard).Percent < NeedPercent) heard = shown;
        sentUtc = DateTime.UtcNow;
        bool sent = agent.SendReading(Request("read", heard));
        if (closeWhenSent) { Close(); return; }
        if (sent) return;
        ShowPage();
        Tell("Не удалось отправить страницу на проверку. Прочитай её ещё раз.");
    }

    void AskParent()
    {
        if (!Stuck || asked) return;
        asked = agent.SendReading(Request("askpage", HeardNow()));
        Tell(asked ? "Отправляю родителю…" : "Не получилось отправить.");
    }

    /// Уходим с недочитанной страницы: служба запишет в журнал, что было слышно (родитель увидит в /log).
    void LeavePage()
    {
        if (book != null && !sending && !asked && heardWords.Count >= 15) agent.SendReading(Request("heard", HeardNow()));
        (heardWords, heardPartial) = (new(), "");
    }

    /// Ответ службы: засчитана страница или нет.
    void OnAnswer(AgentEvent e)
    {
        if (book == null || e.Book != book.Id || e.Page != pageIndex) return;
        if (!sending)
        {
            // Ответ на просьбу к родителю засчитать страницу.
            if (e.Ok == true) { NextPage(); MaybeRest(); }
            else if (e.Ok == false) asked = false;
            Tell(e.Text, 12);
            return;
        }
        sending = false;
        if (e.Ok == true) { NextPage(); MaybeRest(); }
        else ShowPage();
        Tell(e.Text, 12);
    }

    void CheckTimeout()
    {
        if (!sending || submitting && (DateTime.UtcNow - sentUtc).TotalSeconds < 60 || (DateTime.UtcNow - sentUtc).TotalSeconds < 20) return;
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
