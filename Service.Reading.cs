using System.IO.Compression;
using System.Text.Json;

namespace SafeKids;

/// Чтение вслух в службе: книги, проверка страниц, начисление минут, отчёты родителю.
/// Программа ребёнка присылает распознанные слова, а решение принимается здесь,
/// поэтому подделать награду из сеанса ребёнка непросто.
public partial class CoreService
{
    List<BookInfo> books = new();
    Book bookCache;
    string modelNote = "";
    DateTime lastReadUtc = DateTime.MinValue;

    void StartReading()
    {
        try { VoskNative.Extract(); }
        catch (Exception e) { Log.Write("vosk extract: " + e.Message); }
        books = BookStore.List();
        _ = Task.Run(ModelLoop);
    }

    // ---------- модель распознавания ----------

    async Task ModelLoop()
    {
        while (!exiting)
        {
            if (cfg.ReadingEnabled && !ReadingPaths.ModelReady)
            {
                try
                {
                    modelNote = "Готовлю распознавание речи (скачивается ~45 МБ)…";
                    lastStatusKey = "";
                    await DownloadModel();
                    modelNote = "";
                    lastStatusKey = "";
                    Log.Write("speech model ready");
                    continue;
                }
                catch (Exception e)
                {
                    Log.Write("model download: " + e.Message);
                    modelNote = "Не удалось скачать распознавание речи. Проверьте интернет, попробую ещё раз позже.";
                    lastStatusKey = "";
                    await Task.Delay(TimeSpan.FromMinutes(20));
                    continue;
                }
            }
            await Task.Delay(TimeSpan.FromMinutes(1));
        }
    }

    static async Task DownloadModel()
    {
        Directory.CreateDirectory(ReadingPaths.ModelsDir);
        var zip = Path.Combine(Paths.PrivateDir, "model.zip");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
        using (var resp = await http.GetAsync(ReadingPaths.ModelUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(zip);
            await resp.Content.CopyToAsync(fs);
        }
        var tmp = Path.Combine(ReadingPaths.ModelsDir, "tmp");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        ZipFile.ExtractToDirectory(zip, tmp);
        File.Delete(zip);
        var root = Directory.GetFiles(tmp, "final.mdl", SearchOption.AllDirectories)
            .Select(f => Path.GetDirectoryName(Path.GetDirectoryName(f)))
            .FirstOrDefault() ?? throw new Exception("в архиве нет модели");
        if (Directory.Exists(ReadingPaths.ModelDir)) Directory.Delete(ReadingPaths.ModelDir, true);
        Directory.Move(root!, ReadingPaths.ModelDir);
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        File.WriteAllText(Path.Combine(ReadingPaths.ModelDir, "ready"), DateTime.UtcNow.ToString("o"));
    }

    // ---------- состояние ----------

    void RollReadingDay()
    {
        var day = Local(DateTime.UtcNow).ToString("yyyy-MM-dd");
        if (st.ReadDay == day) return;
        st.ReadDay = day;
        st.ReadBank = st.ReadMinutesToday = st.ReadWordsToday = st.ReadPagesToday = st.ReadSavedMinutes = 0;
        SaveState();
    }

    /// Сегодняшний срок для чтения и копилки (по умолчанию 22:00), в UTC.
    DateTime DeadlineUtc()
    {
        int m = ParseHm(cfg.ReadUntil) ?? 22 * 60;
        return ToUtc(Local(DateTime.UtcNow).Date.AddMinutes(m));
    }

    static int? ParseHm(string s)
    {
        var p = (s ?? "").Trim().Replace('.', ':').Split(':');
        if (p.Length == 2 && int.TryParse(p[0], out int h) && int.TryParse(p[1], out int mm) && h is >= 0 and <= 24 && mm is >= 0 and < 60 && h * 60 + mm <= 1440)
            return h * 60 + mm;
        return null;
    }

    bool BeforeDeadline() => DateTime.UtcNow < DeadlineUtc();
    string UntilText => Schedule.Hm(ParseHm(cfg.ReadUntil) ?? 22 * 60);

    /// Почему сейчас нельзя читать за время; null — можно.
    string ReadingBlocker()
    {
        if (!cfg.ReadingEnabled) return "Чтение за время выключено родителем.";
        if (!VoskNative.Ready) return "Распознавание речи не установлено. Переустановите SafeKids.";
        if (!ReadingPaths.ModelReady) return modelNote.Length > 0 ? modelNote : "Готовлю распознавание речи…";
        if (st.ForceLockUntilUtc > DateTime.UtcNow) return "Родитель заблокировал компьютер до конца дня. Сегодня чтение за время не работает.";
        if (!BeforeDeadline()) return $"Читать за время можно до {UntilText}. Приходи завтра!";
        if (st.ReadMinutesToday >= cfg.ReadDailyCapMinutes) return $"Сегодня уже заработано {cfg.ReadDailyCapMinutes} мин — это максимум на день.";
        if (books.Count == 0) return "Книг пока нет. Попроси родителя отправить книгу в Telegram-бот.";
        return null;
    }

    /// Почему сейчас нельзя тратить копилку; null — можно.
    string SpendBlocker()
    {
        if (st.ReadSavedMinutes <= 0) return "В копилке пока пусто.";
        if (!cfg.ReadSpendDuringLock && st.ForceLockUntilUtc > DateTime.UtcNow)
            return "Родитель заблокировал компьютер до конца дня, копилку сегодня не потратить.";
        if (!BeforeDeadline()) return $"Копилку можно тратить до {UntilText}.";
        return null;
    }

    ReadingStatus ReadingStatusNow()
    {
        RollReadingDay();
        var blocker = ReadingBlocker();
        var spend = SpendBlocker();
        return new ReadingStatus
        {
            Enabled = cfg.ReadingEnabled,
            Allowed = blocker == null,
            Note = blocker ?? "",
            ModelReady = ReadingPaths.ModelReady,
            TodayMinutes = st.ReadMinutesToday,
            CapMinutes = cfg.ReadDailyCapMinutes,
            WordsPerUnit = cfg.ReadWordsPerUnit,
            MinutesPerUnit = cfg.ReadMinutesPerUnit,
            Bank = st.ReadBank,
            MatchPercent = cfg.ReadMatchPercent,
            SavedMinutes = st.ReadSavedMinutes,
            CanSpend = spend == null,
            SpendNote = spend ?? "",
            Books = books.Select(b => new BookInfo
            {
                Id = b.Id, Title = b.Title, Pages = b.Pages, Words = b.Words,
                Next = st.BookProgress.TryGetValue(b.Id, out var n) ? n : 0
            }).ToList(),
        };
    }

    // ---------- страница от ребёнка ----------

    void Answer(string user, InboxRequest req, bool ok, string text)
    {
        events.Add(new AgentEvent { Id = ++eventId, User = user, Text = text, Book = req.Book, Page = req.Page, Ok = ok });
        if (events.Count > 30) events.RemoveAt(0);
        lastStatusKey = "";
    }

    async Task HandleReading(InboxRequest req)
    {
        RollReadingDay();
        var info = books.FirstOrDefault(b => b.Id == req.Book);
        if (info == null) { Answer(req.User, req, false, "Этой книги больше нет."); return; }
        Book book;
        try { book = bookCache?.Id == info.Id ? bookCache : bookCache = Book.Load(info.Id); }
        catch (Exception e) { Log.Write("book load: " + e.Message); Answer(req.User, req, false, "Не удалось открыть книгу."); return; }
        if (req.Page < 0 || req.Page >= book.Pages.Count) return;
        int progress = st.BookProgress.TryGetValue(info.Id, out var p) ? p : 0;

        if (req.Kind == "skip")
        {
            if (req.Page >= progress) { st.BookProgress[info.Id] = req.Page + 1; SaveState(); }
            Log.Write($"reading: {req.User} skipped page {req.Page + 1} of {info.Title}");
            return;
        }

        var blocker = ReadingBlocker();
        if (blocker != null) { Answer(req.User, req, false, blocker); return; }
        if (req.Page < progress) { Answer(req.User, req, false, "Эта страница уже засчитана раньше."); return; }
        if ((DateTime.UtcNow - lastReadUtc).TotalSeconds < 5) { Answer(req.User, req, false, "Слишком быстро. Читай страницу целиком."); return; }

        var heard = (req.Words ?? new()).Take(3000).ToList();
        var pageWords = Words.Of(book.Pages[req.Page]);
        var m = Words.Match(pageWords, heard.Select(w => Words.Norm(w.W ?? "")).ToList());
        int matched = m.Count(v => v);
        int pct = pageWords.Count == 0 ? 0 : 100 * matched / pageWords.Count;
        if (pct < cfg.ReadMatchPercent)
        {
            Answer(req.User, req, false, $"Страница не засчитана: я разобрал только {pct}% слов. Прочитай её ещё раз, громко и чётко.");
            return;
        }
        // Темп: ребёнок 10 лет читает примерно 60–140 слов в минуту. Слишком быстро — похоже на запись или аудиокнигу.
        double duration = heard.Count == 0 ? 0 : heard.Max(w => w.E) - heard.Min(w => w.S);
        double wpm = duration > 0 ? heard.Count / duration * 60 : 9999;
        if (duration < pageWords.Count * 0.25 || wpm > 220)
        {
            Log.Write($"reading: too fast {wpm:0} wpm, {duration:0.0}s for {pageWords.Count} words");
            Answer(req.User, req, false, "Страница не засчитана: слишком быстро. Читай спокойно, своим голосом.");
            return;
        }

        lastReadUtc = DateTime.UtcNow;
        st.BookProgress[info.Id] = req.Page + 1;
        st.ReadPagesToday++;
        st.ReadWordsToday += pageWords.Count;
        st.ReadBank += pageWords.Count;
        int earned = 0;
        int unit = Math.Max(20, cfg.ReadWordsPerUnit);
        while (st.ReadBank >= unit && st.ReadMinutesToday + earned < cfg.ReadDailyCapMinutes)
        {
            st.ReadBank -= unit;
            earned += Math.Min(cfg.ReadMinutesPerUnit, cfg.ReadDailyCapMinutes - st.ReadMinutesToday - earned);
        }
        st.ReadMinutesToday += earned;
        st.ReadSavedMinutes += earned;
        if (st.ReadMinutesToday >= cfg.ReadDailyCapMinutes) st.ReadBank = 0;
        SaveState();
        Log.Write($"reading: {req.User} page {req.Page + 1} of {info.Title}: {pct}%, {wpm:0} wpm, +{earned} min");

        if (earned == 0)
        {
            Answer(req.User, req, true, $"✅ Страница засчитана! До +{cfg.ReadMinutesPerUnit} мин осталось {unit - st.ReadBank} слов.");
            return;
        }
        Answer(req.User, req, true, $"✅ Страница засчитана! +{earned} мин в копилку, там уже {st.ReadSavedMinutes} мин.");
        await NotifyParents($"📖 {req.User} читает «{info.Title}» (стр. {req.Page + 1} из {book.Pages.Count}): +{earned} мин в копилку.\n" +
                            $"Сегодня: {st.ReadMinutesToday} из {cfg.ReadDailyCapMinutes} мин, {st.ReadPagesToday} стр., {st.ReadWordsToday} слов. В копилке {st.ReadSavedMinutes} мин.");
    }

    // ---------- копилка ----------

    async Task Spend(string user, int requested)
    {
        RollReadingDay();
        var blocker = SpendBlocker();
        if (blocker != null) { Emit(user, blocker); return; }
        int want = requested <= 0 ? st.ReadSavedMinutes : Math.Min(requested, st.ReadSavedMinutes);
        // Не дальше срока (22:00): считаем от того места, куда Grant добавит минуты.
        var (locked, until) = Evaluate(DateTime.UtcNow);
        var baseUtc = !locked && until != null ? until.Value : DateTime.UtcNow;
        int room = (int)Math.Floor((DeadlineUtc() - baseUtc).TotalMinutes);
        int minutes = Math.Min(want, room);
        if (minutes <= 0) { Emit(user, $"Компьютер и так открыт до {UntilText} или дольше. Копилку сейчас не потратить."); return; }
        st.ReadSavedMinutes -= minutes;
        var end = Grant(minutes); // сохраняет состояние
        Log.Write($"reading: {user} spent {minutes} min from savings, {st.ReadSavedMinutes} left");
        Emit(user, $"🐷 Из копилки +{minutes} мин. Компьютер открыт до {Hm(end)}. В копилке осталось {st.ReadSavedMinutes} мин.");
        await NotifyParents($"🐷 {user} потратил(а) {minutes} мин из копилки за чтение. Открыто до {Hm(end)}, в копилке осталось {st.ReadSavedMinutes} мин.");
    }

    // ---------- бот ----------

    async Task ReadCommand(long chat, string arg)
    {
        RollReadingDay();
        var a = arg.Trim().ToLowerInvariant();
        if (a is "on" or "вкл" or "включить") { cfg.ReadingEnabled = true; SaveConfig(); }
        else if (a is "off" or "выкл" or "выключить") { cfg.ReadingEnabled = false; SaveConfig(); }
        else if (a.StartsWith("до ") || a.StartsWith("until"))
        {
            var t = arg.Trim().Split(' ', 2).ElementAtOrDefault(1) ?? "";
            if (ParseHm(t) == null) { await tg.Send(chat, "Напишите, например: /read до 22:00"); return; }
            cfg.ReadUntil = t.Trim().Replace('.', ':'); SaveConfig();
        }
        else if (a.Length > 0)
        {
            var n = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var v) ? v : -1).ToArray();
            if (n.Length != 3 || n[0] < 20 || n[0] > 5000 || n[1] < 1 || n[1] > 120 || n[2] < 0 || n[2] > 600)
            {
                await tg.Send(chat, "Чтобы изменить награду, напишите три числа: слов, минут, лимит в день.\nНапример: /read 200 5 60 — за каждые 200 слов 5 минут, не больше 60 минут в день.");
                return;
            }
            (cfg.ReadWordsPerUnit, cfg.ReadMinutesPerUnit, cfg.ReadDailyCapMinutes) = (n[0], n[1], n[2]);
            SaveConfig();
        }
        lastStatusKey = "";
        var state = !cfg.ReadingEnabled ? "выключено"
            : !ReadingPaths.ModelReady ? "включено, но распознавание речи ещё готовится" + (modelNote.Length > 0 ? $" ({modelNote})" : "")
            : "включено";
        await tg.Send(chat,
            $"📖 Чтение вслух: {state}.\n\n" +
            $"Сегодня: заработано {st.ReadMinutesToday} из {cfg.ReadDailyCapMinutes} мин, {st.ReadPagesToday} стр., {st.ReadWordsToday} слов. В копилке {st.ReadSavedMinutes} мин.\n" +
            $"Награда: {cfg.ReadMinutesPerUnit} мин в копилку за каждые {cfg.ReadWordsPerUnit} слов. Читать и тратить копилку можно до {UntilText}, в полночь копилка обнуляется.\n" +
            $"Книг: {books.Count} (/books).\n\n" +
            "Изменить:\n/read 200 5 60 — слов, минут, лимит в день\n/read до 22:00 — до скольких можно читать и тратить\n/read off или /read on",
            Tg.ParentKeyboard);
    }

    async Task BooksCommand(long chat)
    {
        if (books.Count == 0)
        {
            await tg.Send(chat, "📚 Книг пока нет. Пришлите сюда файл книги (.txt, .fb2 или .epub), и она появится на компьютере.");
            return;
        }
        await tg.Send(chat, "📚 Книги на компьютере. Новую книгу пришлите файлом.", BooksKeyboard());
    }

    object BooksKeyboard() => new
    {
        inline_keyboard = books.Select(b =>
        {
            int next = st.BookProgress.TryGetValue(b.Id, out var n) ? n : 0;
            var label = $"{b.Title} · {Math.Min(next, b.Pages)}/{b.Pages} стр.";
            if (label.Length > 40) label = label[..39] + "…";
            return new[] { Tg.Btn(label, "bk:x"), Tg.Btn("↺", $"bk:r:{b.Id}"), Tg.Btn("🗑", $"bk:d:{b.Id}") };
        }).ToArray()
    };

    async Task BookCallback(long chat, long msgId, string[] p)
    {
        if (p.Length < 3) return;
        var b = books.FirstOrDefault(x => x.Id == p[2]);
        if (b == null) return;
        if (p[1] == "d")
        {
            books.Remove(b);
            BookStore.Save(books);
            try { File.Delete(ReadingPaths.BookFile(b.Id)); } catch { }
            st.BookProgress.Remove(b.Id);
            SaveState();
            Log.Write("book deleted: " + b.Title);
        }
        else if (p[1] == "r")
        {
            st.BookProgress.Remove(b.Id);
            SaveState();
        }
        lastStatusKey = "";
        if (books.Count == 0) await tg.Edit(chat, msgId, "📚 Книг больше нет. Пришлите файл книги, чтобы добавить.");
        else await tg.Edit(chat, msgId, p[1] == "d" ? $"Удалено: «{b.Title}».\n📚 Книги:" : $"«{b.Title}» начнётся с первой страницы.\n📚 Книги:", BooksKeyboard());
    }

    async Task ImportBook(long chat, JsonElement doc)
    {
        var name = doc.Str("file_name") ?? "book.txt";
        if (!BookImport.Extensions.Contains(Path.GetExtension(name).ToLowerInvariant()))
        { await tg.Send(chat, "Подходят книги в файлах .txt, .fb2 или .epub."); return; }
        if (doc.Long("file_size") > 15_000_000) { await tg.Send(chat, "Файл слишком большой (больше 15 МБ)."); return; }
        if (books.Count >= 50) { await tg.Send(chat, "Уже 50 книг. Удалите лишние в /books."); return; }
        try
        {
            var data = await tg.Download(doc.Str("file_id"));
            var (title, text) = BookImport.Parse(name, data);
            var id = BookImport.MakeId(text);
            if (books.Any(b => b.Id == id)) { await tg.Send(chat, $"Книга «{title}» уже есть."); return; }
            Directory.CreateDirectory(ReadingPaths.BooksDir);
            File.WriteAllText(ReadingPaths.BookFile(id), text, new System.Text.UTF8Encoding(false));
            var pages = Book.Paginate(text);
            var info = new BookInfo { Id = id, Title = title, Pages = pages.Count, Words = Words.Of(text).Count };
            books.Add(info);
            BookStore.Save(books);
            lastStatusKey = "";
            Log.Write($"book added: {title}, {info.Pages} pages");
            await tg.Send(chat, $"📚 Добавлена книга «{title}»: {info.Pages} стр., около {info.Words} слов.\n" +
                                $"Начало: «{Short(pages.FirstOrDefault() ?? "")}»\n\nЕсли начало выглядит странно (оглавление, предисловие), ребёнок может пропустить страницы.", Tg.ParentKeyboard);
        }
        catch (Exception e)
        {
            Log.Write("import book: " + e.Message);
            await tg.Send(chat, "Не удалось прочитать книгу: " + e.Message);
        }
    }

    static string Short(string s) => s.Length <= 120 ? s : s[..120].TrimEnd() + "…";
}
