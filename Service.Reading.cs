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
        books = BookStore.List();
        CheckProgress();
        _ = Task.Run(ModelLoop);
    }

    // ---------- модель распознавания ----------

    static bool VoskReady => VoskNative.Ready && ReadingPaths.ModelReady;
    /// Хватает одного распознавания: TinyASR основное, Vosk запасное.
    static bool SpeechReady => TinyNative.Ready || VoskReady;

    async Task ModelLoop()
    {
        bool placed = false; // библиотеку TinyASR из новой версии программы кладём один раз за запуск
        while (!exiting)
        {
            if (!cfg.ReadingEnabled || (placed && TinyNative.Ready && VoskReady)) { await Task.Delay(TimeSpan.FromMinutes(1)); continue; }
            SetModelNote(SpeechReady ? "" : "Готовлю распознавание речи (скачивается около 35 МБ)…");
            bool ok = await Fetch("tinyasr", TinyNative.Download);
            placed |= ok;
            SetModelNote(SpeechReady ? "" : "Готовлю запасное распознавание речи (скачивается около 60 МБ)…");
            ok &= await Fetch("vosk", async () =>
            {
                await VoskNative.Download();
                if (!ReadingPaths.ModelReady) await DownloadModel();
            });
            SetModelNote(SpeechReady ? "" : "Не удалось скачать распознавание речи. Проверьте интернет, попробую ещё раз позже.");
            if (!ok) await Task.Delay(TimeSpan.FromMinutes(20));
        }
    }

    void SetModelNote(string text) { modelNote = text; lastStatusKey = ""; }

    static async Task<bool> Fetch(string what, Func<Task> download)
    {
        try { await download(); Log.Write(what + " ready"); return true; }
        catch (Exception e) { Log.Write($"{what} download: {e.Message}"); return false; }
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

    static int? ParseHm(string s)
    {
        var p = (s ?? "").Trim().Replace('.', ':').Split(':');
        if (p.Length == 2 && int.TryParse(p[0], out int h) && int.TryParse(p[1], out int mm) && h is >= 0 and <= 24 && mm is >= 0 and < 60 && h * 60 + mm <= 1440)
            return h * 60 + mm;
        return null;
    }

    /// Читать за время можно до конца сегодняшних разрешённых часов.
    string UntilText => HoursEndTodayUtc(DateTime.UtcNow) is DateTime e ? Hm(e) : "конца разрешённых часов";

    /// Почему сейчас нельзя читать за время; null — можно.
    string ReadingBlocker()
    {
        if (!cfg.ReadingEnabled) return "Чтение за время выключено родителем.";
        if (!SpeechReady) return modelNote.Length > 0 ? modelNote : "Готовлю распознавание речи…";
        if (HoursEndTodayUtc(DateTime.UtcNow) is not DateTime end) return "Сегодня компьютер по расписанию закрыт, читать за время нельзя.";
        if (DateTime.UtcNow >= end) return $"Читать за время можно до {UntilText}. Приходи завтра!";
        if (books.Count == 0) return "Книг пока нет. Родитель может прислать книгу через Telegram-бот.";
        return null;
    }

    ReadingStatus ReadingStatusNow()
    {
        RollDay(DateTime.UtcNow);
        var blocker = ReadingBlocker();
        return new ReadingStatus
        {
            Enabled = cfg.ReadingEnabled,
            Allowed = blocker == null,
            Note = blocker ?? "",
            TodayMinutes = st.ReadMinutesToday,
            CapMinutes = cfg.ReadDailyCapMinutes,
            WordsPerUnit = cfg.ReadWordsPerUnit,
            MinutesPerUnit = cfg.ReadMinutesPerUnit,
            Bank = st.ReadBank,
            MatchPercent = cfg.ReadMatchPercent,
            Books = books.Select(b => new BookInfo
            {
                Id = b.Id, Title = b.Title, Pages = b.Pages, Words = b.Words,
                Next = st.BookProgress.TryGetValue(b.Id, out var n) ? n : 0
            }).ToList(),
        };
    }

    // ---------- страница от ребёнка ----------

    void Answer(string user, InboxRequest req, bool? ok, string text)
    {
        events.Add(new AgentEvent { Id = ++eventId, User = user, Text = text, Book = req.Book, Page = req.Page, Ok = ok });
        if (events.Count > 30) events.RemoveAt(0);
        lastStatusKey = "";
    }

    void HandleReading(InboxRequest req)
    {
        RollDay(DateTime.UtcNow);
        var info = books.FirstOrDefault(b => b.Id == req.Book);
        if (info == null) { Answer(req.User, req, false, "Этой книги больше нет."); return; }
        Book book;
        try { book = bookCache?.Id == info.Id ? bookCache : bookCache = Book.Load(info.Id); }
        catch (Exception e) { Log.Write("book load: " + e.Message); Answer(req.User, req, false, "Не удалось открыть книгу."); return; }
        if (req.Page < 0 || req.Page >= book.Pages.Count) return;
        int progress = st.BookProgress.TryGetValue(info.Id, out var p) ? p : 0;

        var blocker = ReadingBlocker();
        if (blocker != null) { Answer(req.User, req, false, blocker); return; }
        if (req.Page < progress) { Answer(req.User, req, true, "Эта страница уже засчитана раньше, читай дальше."); return; }
        if ((DateTime.UtcNow - lastReadUtc).TotalSeconds < 5) { Answer(req.User, req, false, "Слишком быстро. Читай страницу целиком."); return; }

        var heard = (req.Words ?? new()).Take(3000).ToList();
        var pageWords = Words.Of(book.Pages[req.Page]);
        var m = ReadMatch.Find(pageWords, heard.SelectMany(w => Words.Heard(w.W)).ToList(), book.Names);
        int pct = m.Percent;
        LogHeard(req, info, m, pageWords, heard);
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

        Credit(req, info, book, pageWords.Count, $"{pct}%, {wpm:0} wpm");
    }

    /// Засчитывает страницу: место в книге и минуты.
    void Credit(InboxRequest req, BookInfo info, Book book, int count, string how)
    {
        lastReadUtc = DateTime.UtcNow;
        SetProgress(info, req.Page + 1, save: false);
        st.ReadPagesToday++;
        st.ReadWordsToday += count;
        st.ReadBank += count;
        int earned = 0;
        int unit = Math.Max(20, cfg.ReadWordsPerUnit);
        while (st.ReadBank >= unit && st.ReadMinutesToday + earned < cfg.ReadDailyCapMinutes)
        {
            st.ReadBank -= unit;
            earned += Math.Min(cfg.ReadMinutesPerUnit, cfg.ReadDailyCapMinutes - st.ReadMinutesToday - earned);
        }
        st.ReadMinutesToday += earned;
        if (st.ReadMinutesToday >= cfg.ReadDailyCapMinutes) st.ReadBank = 0;
        SaveState();
        Log.Write($"reading: {req.User} page {req.Page + 1} of {info.Title}: {how}, +{earned} min");

        if (earned == 0)
        {
            // После дневного максимума страницы идут в зачёт книги, но минут больше не дают.
            if (st.ReadMinutesToday >= cfg.ReadDailyCapMinutes)
            {
                Answer(req.User, req, true, "Страница засчитана! Минут на сегодня уже максимум, но место в книге сохранено.");
                return;
            }
            Answer(req.User, req, true, $"Страница засчитана! До +{cfg.ReadMinutesPerUnit} мин осталось {unit - st.ReadBank} слов.");
            return;
        }
        // Минуты уже в st.ReadMinutesToday: это часть общего баланса (Service.Time.cs).
        bool locked = ForceLocked(DateTime.UtcNow);
        Answer(req.User, req, true, locked ? $"Страница засчитана, +{earned} мин! Они пригодятся, если родитель сегодня снимет блокировку."
            : $"Страница засчитана, +{earned} мин! На сегодня осталось {LeftMinutes(DateTime.UtcNow)} мин.");
        QueueNotice($"📖 {req.User} читает «{info.Title}» (стр. {req.Page + 1} из {book.Pages.Count}): +{earned} мин.\n" +
                            $"Сегодня за чтение: {st.ReadMinutesToday} из {cfg.ReadDailyCapMinutes} мин, {st.ReadPagesToday} стр., {st.ReadWordsToday} слов." +
                            (locked ? "\n🔒 Компьютер заблокирован: этими минутами можно будет воспользоваться, только если вы сегодня снимете блокировку." : ""));
    }

    /// Что услышала программа: по журналу (/log) видно, каких слов не хватило и почему.
    static void LogHeard(InboxRequest req, BookInfo info, ReadMatch.Result m, List<string> page, List<RecWord> heard)
    {
        static string Cut(string s) => s.Length <= 1500 ? s : s[..1500] + "…";
        Log.Write($"heard ({(req.Engine is "tiny" or "vosk" ? req.Engine : "?")}) page {req.Page + 1} of {info.Title}, {m.Got}/{m.Need} words\r\n" +
                  $"    missing: {Cut(string.Join(' ', page.Where((_, i) => !m.Read[i])))}\r\n" +
                  $"    heard: {Cut(string.Join(' ', heard.Select(w => (w.W ?? "").Replace('\r', ' ').Replace('\n', ' '))))}");
    }

    // ---------- страница, которую программа не разобрала ----------

    const int PageAsksPerDay = 10;
    readonly Dictionary<int, InboxRequest> pageAsks = new();
    DateTime lastPageAsk = DateTime.MinValue;
    string pageAskDay = "";
    int pageAsksToday;

    /// ask = false: ребёнок просто ушёл со страницы, только записываем услышанное.
    async Task HandlePageAsk(InboxRequest req, bool ask)
    {
        RollDay(DateTime.UtcNow);
        var info = books.FirstOrDefault(b => b.Id == req.Book);
        if (info == null) return;
        Book book;
        try { book = Book.Load(info.Id); } catch (Exception e) { Log.Write("book load: " + e.Message); return; }
        if (req.Page < 0 || req.Page >= book.Pages.Count) return;
        var heard = (req.Words ?? new()).Take(3000).ToList();
        var pageWords = Words.Of(book.Pages[req.Page]);
        var m = ReadMatch.Find(pageWords, heard.SelectMany(w => Words.Heard(w.W)).ToList(), book.Names);
        LogHeard(req, info, m, pageWords, heard);
        if (!ask) return;

        if (ReadingBlocker() is string blocker) { Answer(req.User, req, false, blocker); return; }
        int progress = st.BookProgress.TryGetValue(info.Id, out var p) ? p : 0;
        if (req.Page < progress) { Answer(req.User, req, true, "Эта страница уже засчитана раньше, читай дальше."); return; }
        if (!HasBot) { Answer(req.User, req, false, "Telegram-бот не подключён. Прочитай страницу ещё раз."); return; }
        if (pageAsks.Values.Any(q => q.Book == req.Book && q.Page == req.Page && q.User == req.User)) { Answer(req.User, req, null, "Просьба уже у родителя."); return; }
        if (pageAskDay != st.Day) { pageAskDay = st.Day; pageAsksToday = 0; }
        if (pageAsksToday >= PageAsksPerDay || (DateTime.UtcNow - lastPageAsk).TotalSeconds < 30)
        { Answer(req.User, req, false, pageAsksToday >= PageAsksPerDay ? "Сегодня уже много таких просьб. Прочитай страницу ещё раз." : "Подожди полминуты и попроси снова."); return; }
        lastPageAsk = DateTime.UtcNow;

        int id = ++requestCounter;
        var kb = new { inline_keyboard = new[] { new[] { Tg.Btn("✅ Засчитать", $"pg:y:{id}"), Tg.Btn("❌ Прочитать ещё раз", $"pg:n:{id}") } } };
        var text = $"📖 {req.User} просит засчитать стр. {req.Page + 1} из {book.Pages.Count}, «{info.Title}». " +
                   $"Страницу читали дольше обычного, но программа разобрала только {m.Percent}% слов (нужно {cfg.ReadMatchPercent}%).\n" +
                   $"Начало страницы: «{Short(book.Pages[req.Page])}»\n\nЧто услышала программа, можно посмотреть в /log.";
        if (!await SendNow(text, kb)) { Answer(req.User, req, false, "Не получилось отправить. Проверь интернет."); return; }
        pageAsksToday++;
        req.Words = null;
        pageAsks[id] = req;
        Answer(req.User, req, null, "Отправлено родителю. Подожди ответа или прочитай ещё раз.");
    }

    async Task PageAskCallback(long chat, long msgId, string cqId, string original, string[] p)
    {
        if (p.Length != 3 || !int.TryParse(p[2], out int id) || !pageAsks.Remove(id, out var req))
        {
            await tg.Answer(cqId, "Эта просьба уже неактуальна");
            await tg.Edit(chat, msgId, original + "\n(просьба уже неактуальна)");
            return;
        }
        RollDay(DateTime.UtcNow);
        var info = books.FirstOrDefault(b => b.Id == req.Book);
        int progress = info != null && st.BookProgress.TryGetValue(info.Id, out var v) ? v : 0;
        string result;
        if (info == null) result = "Этой книги больше нет.";
        else if (req.Page < progress) result = "Страница уже засчитана: ребёнок прочитал её ещё раз.";
        else if (p[1] == "y")
        {
            var book = Book.Load(info.Id);
            Credit(req, info, book, Words.Of(book.Pages[req.Page]).Count, "approved by parent");
            result = "✅ Засчитано.";
        }
        else
        {
            Answer(req.User, req, false, "Родитель просит прочитать страницу ещё раз.");
            result = "❌ Попросил прочитать ещё раз.";
        }
        await tg.Answer(cqId, "Готово");
        await tg.Edit(chat, msgId, $"{original}\n{result}");
    }

    // ---------- бот ----------

    async Task ReadCommand(long chat, string arg)
    {
        RollDay(DateTime.UtcNow);
        var a = arg.Trim().ToLowerInvariant();
        if (a is "on" or "вкл" or "включить") { cfg.ReadingEnabled = true; SaveConfig(); }
        else if (a is "off" or "выкл" or "выключить") { cfg.ReadingEnabled = false; SaveConfig(); }
        else if (a.StartsWith("до ") || a.StartsWith("until"))
        {
            await tg.Send(chat, "Теперь читать за время можно до конца разрешённых часов (/hours).");
            return;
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
            : !SpeechReady ? "включено, но распознавание речи ещё готовится" + (modelNote.Length > 0 ? $" ({modelNote})" : "")
            : "включено";
        await tg.Send(chat,
            $"📖 Чтение вслух: {state}.\n\n" +
            $"Сегодня: заработано {st.ReadMinutesToday} из {cfg.ReadDailyCapMinutes} мин, {st.ReadPagesToday} стр., {st.ReadWordsToday} слов.\n" +
            $"Награда: {cfg.ReadMinutesPerUnit} мин за каждые {cfg.ReadWordsPerUnit} слов. Читать за время можно до {UntilText}.\n" +
            $"Книг: {books.Count} (/books).\n\n" +
            "Изменить:\n/read 200 5 60 — слов, минут, лимит в день\n/readcap 60 — только лимит в день\n/read off или /read on",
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

    /// /page — список книг с номерами; /page 1 37 — первую книгу продолжить с 37-й страницы.
    async Task PageCommand(long chat, string arg)
    {
        if (books.Count == 0) { await BooksCommand(chat); return; }
        var n = arg.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var v) ? v : -1).ToArray();
        if (n.Length != 2 || n[0] < 1 || n[0] > books.Count)
        {
            var list = string.Join("\n", books.Select((b, i) =>
            {
                int next = st.BookProgress.TryGetValue(b.Id, out var v) ? v : 0;
                return $"{i + 1}. {b.Title} — " + (next >= b.Pages ? "прочитана" : $"стр. {next + 1} из {b.Pages}");
            }));
            await tg.Send(chat, $"🔖 С какой страницы продолжить:\n{list}\n\nЧтобы изменить, напишите номер книги и страницу, например: /page 1 37");
            return;
        }
        var book = books[n[0] - 1];
        if (n[1] < 1 || n[1] > book.Pages) { await tg.Send(chat, $"В книге «{book.Title}» страницы от 1 до {book.Pages}."); return; }
        int before = st.BookProgress.TryGetValue(book.Id, out var old) ? old : 0;
        SetProgress(book, n[1] - 1);
        if (n[1] - 1 < before) QueueNotice($"🔖 «{book.Title}» вернули со стр. {before + 1} на стр. {n[1]} командой /page.", except: chat);
        lastStatusKey = "";
        Log.Write($"page set via telegram: {book.Title}, {n[1]}");
        await tg.Send(chat, $"✅ «{book.Title}» продолжится со стр. {n[1]} из {book.Pages}. Если книга сейчас открыта на компьютере, пусть ребёнок закроет её и откроет снова.", Tg.ParentKeyboard);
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
            RemoveProgress(b);
            QueueNotice($"🗑 Книгу «{b.Title}» удалили через бота, место в ней тоже удалено.", except: chat);
            Log.Write("book deleted: " + b.Title);
        }
        else if (p[1] == "r")
        {
            RemoveProgress(b);
            Log.Write("book restarted via telegram: " + b.Title);
            QueueNotice($"🔖 «{b.Title}» начнётся с первой страницы: книгу сбросили кнопкой ↺ в /books.", except: chat);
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
            var same = books.FirstOrDefault(b => string.Equals(b.Title, title, StringComparison.OrdinalIgnoreCase));
            var info = new BookInfo { Id = id, Title = title, Pages = pages.Count, Words = Words.Of(text).Count };
            books.Add(info);
            BookStore.Save(books);
            lastStatusKey = "";
            Log.Write($"book added: {title}, {info.Pages} pages");
            await tg.Send(chat, $"📚 Добавлена книга «{title}»: {info.Pages} стр., около {info.Words} слов.\n" +
                                $"Начало: «{Short(pages.FirstOrDefault() ?? "")}»\n\nЕсли начало выглядит странно (оглавление, предисловие), начните книгу с нужной страницы командой /page." +
                                (same == null ? "" : $"\n\n🔖 Книга с таким названием уже была, но её текст отличается, поэтому новая начнётся с первой страницы. Старая остаётся в /books, место в ней сохранено."), Tg.ParentKeyboard);
        }
        catch (Exception e)
        {
            Log.Write("import book: " + e.Message);
            await tg.Send(chat, "Не удалось прочитать книгу: " + e.Message);
        }
    }

    static string Short(string s) => s.Length <= 120 ? s : s[..120].TrimEnd() + "…";
}
