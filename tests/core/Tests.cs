using System.Net;
using System.Text;
using System.Text.Json;

namespace SafeKids;

/// Поддельный сервер Telegram: отдаёт заготовленные сообщения и запоминает всё, что прислал бот.
class FakeTelegram
{
    readonly HttpListener http = new();
    public readonly List<(string method, string body)> Calls = new();
    public readonly List<string> Updates = new();
    public bool Down;
    /// Через сколько запросов getUpdates пропадёт связь; сколько отправок подряд ответить ошибкой 502; задержка ответа.
    public int DownAfterUpdates = -1, Errors, SlowMs;
    int id = 100;

    public FakeTelegram()
    {
        http.Prefixes.Add("http://127.0.0.1:18099/");
        http.Start();
        Tg.Api = "http://127.0.0.1:18099";
        _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (true)
        {
            var c = await http.GetContextAsync();
            _ = Task.Run(async () =>
            {
                var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
                var method = c.Request.Url!.AbsolutePath.Split('/').Last();
                string res = "{\"ok\":true,\"result\":{}}";
                if (method == "getUpdates" && DownAfterUpdates >= 0 && DownAfterUpdates-- == 0) { c.Response.Abort(); return; }
                if (Down) { c.Response.Abort(); return; }
                if (method == "sendMessage")
                {
                    if (SlowMs > 0) await Task.Delay(SlowMs);
                    if (Errors > 0) { Errors--; c.Response.StatusCode = 502; c.Response.Close(); return; }
                }
                if (method == "getUpdates")
                {
                    var q = JsonDocument.Parse(body).RootElement;
                    long offset = q.Long("offset"), wait = q.Long("timeout");
                    List<string> list;
                    for (int i = 0; ; i++)
                    {
                        lock (Updates) list = Updates.Where(u => JsonDocument.Parse(u).RootElement.Long("update_id") >= offset).ToList();
                        if (list.Count > 0 || i >= Math.Min(wait, 1) * 10) break;
                        await Task.Delay(100);
                    }
                    res = "{\"ok\":true,\"result\":[" + string.Join(",", list) + "]}";
                }
                else lock (Calls) Calls.Add((method, body.Length < 100000 ? DecodeJson(body) : body));
                var b = Encoding.UTF8.GetBytes(res);
                try { c.Response.OutputStream.Write(b); c.Response.Close(); } catch { }
            });
        }
    }

    static string DecodeJson(string s) => System.Text.RegularExpressions.Regex.Unescape(s.Replace("\\\"", "'"));

    public void Text(string text, int minutesAgo = 0, long chat = 1)
    {
        long date = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToUnixTimeSeconds();
        lock (Updates) Updates.Add(JsonSerializer.Serialize(new { update_id = ++id, message = new { message_id = id, date, chat = new { id = chat }, text } }));
    }

    public void Press(string data)
    {
        lock (Updates) Updates.Add(JsonSerializer.Serialize(new { update_id = ++id, callback_query = new { id = "q" + id, data, message = new { message_id = 5, date = 1, chat = new { id = 1 }, text = "просьба" } } }));
    }

    public string All { get { lock (Calls) return string.Join("\n", Calls.Select(c => c.method + " " + c.body)); } }
    public void Clear() { lock (Calls) Calls.Clear(); }
}

public partial class CoreService
{
    static FakeTelegram fake;
    static int failed, passed;

    static void Check(string what, bool ok, string details = "")
    {
        if (ok) { passed++; Console.WriteLine("  ok  " + what); return; }
        failed++;
        Console.WriteLine($"FAIL  {what}\n{details}");
    }

    static void Fresh()
    {
        if (Directory.Exists(Paths.DataDir)) Directory.Delete(Paths.DataDir, true);
        Directory.CreateDirectory(Paths.PrivateDir);
        Directory.CreateDirectory(Paths.InboxDir);
        // Настройки такими, какими их сохраняла 0.5.1: без новых полей.
        File.WriteAllText(Paths.ConfigFile, """
        {"BotToken":"111:SECRET","ParentChatIds":[1],"PinHash":"x","PinSalt":"y","ChildUsers":["Миша"],"Schedule":"пн-вс 00:00-24:00",
         "Closed":"","Limits":[180,180,180,180,180,180,180],"TimeZoneId":"UTC","ReadWordsPerUnit":150,"ReadMinutesPerUnit":5,"ReadDailyCapMinutes":10}
        """);
        Directory.CreateDirectory(Path.Combine(ReadingPaths.ModelDir, "am"));
        File.WriteAllText(Path.Combine(ReadingPaths.ModelDir, "am", "final.mdl"), "");
        File.WriteAllText(Path.Combine(ReadingPaths.ModelDir, "ready"), "");
        var text = string.Join(" ", Enumerable.Range(0, 400).Select(i => $"Мама мыла раму номер{(char)('а' + i % 30)} утром."));
        Directory.CreateDirectory(ReadingPaths.BooksDir);
        File.WriteAllText(ReadingPaths.BookFile("b1"), text);
        BookStore.Save(new List<BookInfo> { new() { Id = "b1", Title = "Каштанка", Pages = Book.Paginate(text).Count, Words = 1600 } });
        Store.Results.Clear();
        fake.Clear();
        lock (fake.Updates) fake.Updates.Clear();
    }

    /// Служба без главного цикла: проверка сама вызывает нужные шаги.
    static CoreService Make(bool afterCrash = false)
    {
        if (!afterCrash) File.Delete(Paths.RunningFile);
        var c = new CoreService();
        c.LoadConfig();
        c.Bot();
        c.st = Store.Load<AppState>(Paths.StateFile);
        c.StartCare();
        c.books = BookStore.List();
        c.CheckProgress();
        c.RollDay(DateTime.UtcNow);
        return c;
    }

    string LastEvent => events.Count == 0 ? "" : events[^1].Text;

    void ReadPage(int page)
    {
        lastReadUtc = DateTime.MinValue;
        var words = Words.Of(Book.Load("b1").Pages[page]).Select((w, i) => new RecWord { W = w, S = i * 0.5, E = i * 0.5 + 0.4 }).ToList();
        HandleReading(new InboxRequest { Kind = "read", User = "Миша", Book = "b1", Page = page, Words = words });
    }

    static async Task Main()
    {
        fake = new FakeTelegram();
        await Asks();
        await ReadingCap();
        await Returning_();
        await ShutdownNotice();
        await LostPlaces();
        await Week();
        await LogAndCrash();
        await Eyes();
        await WholeLoop();
        await BadConnection();
        Warnings();
        Matching();
        await PageAsk();
        await LockAndRead();
        await ConfigLost();
        Console.WriteLine($"\n{passed} ok, {failed} failed");
        Environment.Exit(failed == 0 ? 0 : 1);
    }

    static async Task Asks()
    {
        Console.WriteLine("Просьбы: 3 в день");
        Fresh();
        var c = Make();
        for (int i = 0; i < 4; i++) { c.lastRequest.Clear(); await c.RequestTime("Миша", 30); }
        Check("ушло ровно 3 сообщения", fake.Calls.Count(x => x.method == "sendMessage") == 3, fake.All);
        Check("четвёртая не прошла", c.LastEvent.Contains("Завтра снова будет 3 раза"), c.LastEvent);
        fake.Press("g:30:1");
        var u = JsonDocument.Parse(fake.Updates[0]).RootElement;
        await c.Handle(u);
        Check("одобрение засчитано", c.st.AsksGranted == 1 && c.st.GiftMinutes == 30);
        await c.Command(1, "/asks 5", 1);
        c.lastRequest.Clear();
        await c.RequestTime("Миша", 15);
        Check("после /asks 5 снова можно", c.st.AsksToday == 4);
        fake.Down = true;
        c.lastRequest.Clear();
        await c.RequestTime("Миша", 15);
        fake.Down = false;
        Check("без интернета попытка не тратится", c.st.AsksToday == 4, c.LastEvent);
        c.st.Day = "2020-01-01";
        c.RollDay(DateTime.UtcNow);
        Check("на новый день счётчик обнулился", c.st.AsksToday == 0);
    }

    static async Task ReadingCap()
    {
        Console.WriteLine("Чтение после дневного максимума");
        Fresh();
        var c = Make();
        for (int i = 0; i < 6; i++) c.ReadPage(i);
        Check("минут не больше максимума", c.st.ReadMinutesToday == 10, c.st.ReadMinutesToday.ToString());
        Check("страницы засчитаны все", c.st.BookProgress["b1"] == 6 && c.st.ReadPagesToday == 6, c.LastEvent);
        Check("ребёнку сказали про максимум", c.LastEvent.Contains("максимум"), c.LastEvent);
        Check("чтение не закрыто", c.ReadingStatusNow().Allowed);
    }

    static async Task Returning_()
    {
        Console.WriteLine("Команды, пришедшие без компьютера");
        Fresh();
        Store.Save(Paths.SeenFile, new SeenInfo { LastUtc = DateTime.UtcNow.AddHours(-5) });
        fake.Text("/give 30", 200);
        fake.Text("/pin 4826", 100);
        fake.Text("привет", 90, chat: 77);
        fake.Press("g:60:9");
        fake.Text("/lock", 30);
        fake.Text("/status");
        var c = Make();
        Check("перерыв в связи замечен", c.Returning());
        var bot = c.Bot();
        await c.WelcomeBack(bot, await bot.GetUpdates(0, 0));
        c.MarkSeen();
        await c.FlushNotices();
        Check("старые команды не выполнены", c.st.GiftMinutes == 0 && c.st.ForceLockUntilUtc == default && c.cfg.PinHash == "x");
        Check("родителю пришёл список", fake.All.Contains("снова на связи") && fake.All.Contains("/give 30") && fake.All.Contains("/lock") && fake.All.Contains("+60 мин"), fake.All);
        Check("PIN не показан, сообщение удалено", !fake.All.Contains("4826") && fake.All.Contains("deleteMessage"), fake.All);
        Check("чужое сообщение не попало в список", !fake.All.Contains("привет"));
        Check("свежая команда выполнена", fake.All.Contains("Сегодня: использовано"), fake.All);
        Check("5 часов названы", fake.All.Contains("5 ч"), fake.All);
        Check("больше не считается вернувшимся", !c.Returning());
        Console.WriteLine(fake.Calls.First(x => x.body.Contains("снова на связи")).body);
    }

    static async Task ShutdownNotice()
    {
        Console.WriteLine("Выключение");
        Fresh();
        Store.Save(Paths.SeenFile, new SeenInfo { LastUtc = DateTime.UtcNow.AddSeconds(-10) });
        var c = Make();
        File.WriteAllText(Path.Combine(Paths.InboxDir, "a.json"), JsonSerializer.Serialize(new InboxRequest { Kind = "shutdown", User = "Миша" }));
        await c.Tick();
        await c.ShuttingDown();
        Check("одно сообщение о выключении", fake.Calls.Count(x => x.body.Contains("выключается")) == 1, fake.All);
        var d = Make();
        Check("после быстрой перезагрузки тоже напишет", d.Returning());
        await d.WelcomeBack(d.Bot(), await d.Bot().GetUpdates(0, 0));
        await d.FlushNotices();
        Check("написал «Был выключен»", fake.All.Contains("Был выключен 1 мин"), fake.All);
        Fresh();
        Check("первый запуск новой версии молчит", !Make().Returning());
    }

    static async Task LostPlaces()
    {
        Console.WriteLine("Место в книгах");
        Fresh();
        Store.Save(Paths.StateFile, new AppState { BookProgress = new() { ["b1"] = 7 } });
        var c = Make();
        Check("при обновлении копия создана, сообщений нет", c.notices.Count == 0 && c.marks["b1"].Next == 7);
        File.WriteAllBytes(Paths.StateFile, new byte[500]);
        File.WriteAllBytes(Paths.StateFile + ".bak", new byte[500]);
        c = Make();
        await c.FlushNotices();
        Check("место вернулось из копии", c.st.BookProgress["b1"] == 7);
        Check("родителю сказано почему", fake.All.Contains("вернул на стр. 8") && fake.All.Contains("из розетки"), fake.All);
        fake.Clear();
        File.WriteAllBytes(Paths.StateFile, new byte[500]);
        File.WriteAllBytes(Paths.StateFile + ".bak", new byte[500]);
        File.Delete(Paths.ProgressFile); File.Delete(Paths.ProgressFile + ".bak");
        c = Make();
        await c.FlushNotices();
        Check("если копии нет, родитель узнаёт о сбросе", fake.All.Contains("сбросилось на первую страницу"), fake.All);
        await c.Command(1, "/page 1 9", 1);
        await c.Command(1, "/page 1 3", 1);
        c = Make();
        Check("страница, выбранная родителем, не «чинится» обратно", c.st.BookProgress["b1"] == 2 && c.notices.Count == 0);
    }

    static async Task Week()
    {
        Console.WriteLine("Отчёт за неделю");
        Fresh();
        var c = Make();
        var monday = DateTime.UtcNow.Date.AddDays(-Schedule.DayIndex(DateTime.UtcNow.DayOfWeek));
        for (int i = 14; i >= 1; i--)
        {
            var day = monday.AddDays(-i);
            c.st.Day = c.st.ReadDay = DayKey(day);
            c.st.SpentSeconds = (i > 7 ? 60 : 90) * 60; c.st.ReadPagesToday = 2; c.st.ReadMinutesToday = 5; c.st.ReadWordsToday = 200; c.st.AsksToday = 1;
            c.SaveHistory();
        }
        c.st.Day = "";
        c.RollDay(DateTime.UtcNow);
        c.st.WeekReport = "";
        c.WeeklyReport(DateTime.UtcNow);
        c.WeeklyReport(DateTime.UtcNow);
        await c.FlushNotices();
        Check("пришёл один раз", fake.Calls.Count(x => x.body.Contains("📅 Неделя") || x.body.Contains("Неделя")) == 1, fake.All);
        var text = c.WeekText(monday.AddDays(-7));
        Check("итоги верные", text.Contains("10 ч 30 мин") && text.Contains("1 ч 30 мин в день") && text.Contains("На 3 ч 30 мин больше") && text.Contains("14 стр."), text);
        Console.WriteLine(text);
        Fresh();
        c = Make();
        c.WeeklyReport(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
        Check("без данных отчёта нет", c.notices.Count == 0);
    }

    static async Task LogAndCrash()
    {
        Console.WriteLine("Журнал и сбои");
        Fresh();
        var c = Make();
        Log.Write("ошибка с токеном 111:SECRET внутри");
        await c.Command(1, "/log", 1);
        var doc = fake.Calls.FirstOrDefault(x => x.method == "sendDocument").body ?? "";
        Check("журнал отправлен без токена", doc.Contains("ошибка с токеном") && !doc.Contains("SECRET"), doc);
        Check("после штатной работы сбоя нет", c.notices.Count == 0);
        c = Make(afterCrash: true); // файл running остался, компьютер не перезагружался
        Check("падение замечено", c.notices.Any(n => n.text.Contains("неожиданно закрылся")));
    }

    static async Task Eyes()
    {
        Console.WriteLine("Глаза");
        Fresh();
        var c = Make();
        await c.Command(1, "/eyes перерыв 30", 1);
        await c.Command(1, "/eyes свет 20:30", 1);
        Check("настройки сохранены", c.cfg.BreakEveryMinutes == 30 && c.cfg.NightFrom == "20:30", fake.All);
        c.StartSession("Миша");
        c.st.LastAccountUtc = DateTime.UtcNow.AddSeconds(-10);
        c.AccountTime(DateTime.UtcNow);
        double before = c.st.SpentSeconds;
        Check("время идёт", before is > 9 and < 12, before.ToString());
        c.StartBreak();
        c.st.LastAccountUtc = DateTime.UtcNow.AddSeconds(-5);
        c.AccountTime(DateTime.UtcNow);
        Check("во время перерыва не идёт", c.st.SpentSeconds == before);
        c.breakUntilUtc = DateTime.MinValue;
        c.StartBreak();
        Check("второй перерыв подряд время не останавливает", c.breakUntilUtc == DateTime.MinValue);
    }

    static async Task WholeLoop()
    {
        Console.WriteLine("Служба целиком");
        Fresh();
        Store.Save(Paths.SeenFile, new SeenInfo { LastUtc = DateTime.UtcNow.AddMinutes(-40) });
        fake.Text("/give 60", 20);
        var c = new CoreService();
        var run = Task.Run(c.Run);
        await Task.Delay(4000);
        fake.Text("/give 15");
        fake.Text("/help");
        await Task.Delay(3000);
        var s = JsonSerializer.Deserialize<AgentStatus>(File.ReadAllText(Paths.StatusFile));
        Check("новая команда выполнена, старая нет", s.TotalMinutes == 195, s.TotalMinutes.ToString());
        Check("сообщение о возвращении одно", fake.Calls.Count(x => x.body.Contains("снова на связи")) == 1, fake.All);
        Check("в статусе есть новые поля", s.AsksLeft == 3 && s.BreakEveryMinutes == 20 && s.NightLight && s.NightFromMinutes == 1140 && s.HoursUntilText.Length > 0);
        Check("в боте новое имя", fake.All.Contains("Kids Time Control — управление") && !fake.All.Contains("SafeKids"), fake.All);
        File.WriteAllText(Paths.StopFile, "");
        await Task.WhenAny(run, Task.Delay(5000));
        Check("остановилась по флагу и убрала метку", run.IsCompleted && !File.Exists(Paths.RunningFile));
    }

    static async Task BadConnection()
    {
        Console.WriteLine("Плохая связь");
        Fresh();
        var c = Make();
        c.QueueNotice("важное сообщение");
        fake.Errors = 1;
        await c.FlushNotices();
        Check("после ошибки сервера сообщение не потеряно", c.notices.Count == 1);
        c.nextNoticeTry = DateTime.MinValue;
        await c.FlushNotices();
        Check("и дошло со второй попытки", c.notices.Count == 0 && fake.All.Contains("важное сообщение"));

        fake.SlowMs = 3000;
        c.QueueNotice("долгое сообщение");
        c.exiting = false;
        var loop = Task.Run(c.NoticeLoop);
        await Task.Delay(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        File.WriteAllText(Path.Combine(Paths.InboxDir, "s.json"), JsonSerializer.Serialize(new InboxRequest { Kind = "start", User = "Миша" }));
        await c.Tick();
        Check("«Начать» работает сразу, даже если Telegram отвечает долго", c.st.Session && clock.ElapsedMilliseconds < 1500, clock.ElapsedMilliseconds + " мс");
        c.exiting = true;
        await loop;
        fake.SlowMs = 0;

        Fresh();
        Store.Save(Paths.SeenFile, new SeenInfo { LastUtc = DateTime.UtcNow.AddHours(-1) });
        fake.Text("/lock", 30);
        c = Make();
        var first = await c.Bot().GetUpdates(0, 0);
        fake.DownAfterUpdates = 0;
        await c.WelcomeBack(c.Bot(), first);
        await c.FlushNotices();
        Check("связь пропала при возвращении: пропущенная команда всё равно названа", fake.All.Contains("/lock"), fake.All);
    }

    const string Page = "Молодая рыжая собака, помесь такса с дворняжкой, очень похожая мордой на лисицу, бегала взад и вперёд по тротуару и беспокойно оглядывалась по сторонам. " +
        "Изредка она останавливалась и, плача, приподнимая то одну озябшую лапу, то другую, старалась дать себе отчёт: как это могло случиться, что она заблудилась? " +
        "Она отлично помнила, как она провела день и как в конце концов попала на этот незнакомый тротуар. День начался с того, что её хозяин, столяр Лука Александрыч, надел шапку, " +
        "взял под мышку какую-то деревянную штуку, завёрнутую в красный платок, и крикнул что-то. Услышав своё имя, помесь такса с дворняжкой вышла из-под верстака, где она спала на стружках, " +
        "сладко потянулась и побежала за хозяином. Заказчики Луки Александрыча жили ужасно далеко, было их двадцать пять.";

    static void Matching()
    {
        Console.WriteLine("Поиск прочитанных слов");
        var page = Words.Of(Page);
        ReadMatch.Result Find(string heard, HashSet<string> names = null) => ReadMatch.Find(page, heard.Split(' ').SelectMany(Words.Heard).ToList(), names);
        int At(string w, int from = 0) => page.FindIndex(from, x => x == w);
        var all = Find(Page);
        Check("вся страница прочитана", all.Percent == 100 && all.Place == page.Count - 1, all.Percent + " " + all.Place);
        Check("тишина: ничего", Find("").Count == 0 && Find("").Place == -1);
        Check("одно чужое слово не уводит вниз", Find("хозяином").Place == -1 && Find("хозяином").Count == 0);
        var r = Find("молодая рыжая собака помесь такса хозяином с дворняжкой очень");
        Check("слово снизу страницы не прокручивает её", r.Place == At("очень"), r.Place.ToString());
        r = Find("молодая рыжая собака с дворняжкой очень похожая мордой на лисицу помесь такса");
        Check("вернулся за пропущенными словами: засчитаны, место прежнее", r.Read[At("помесь")] && r.Read[At("такса")] && r.Place == At("лисицу"), r.Place.ToString());
        r = Find("молодая рыжая собака помесь такса с дворняжкой мордой на лисицу бегала похожая");
        Check("одно повторённое слово засчитано", r.Read[At("похожая")]);
        var half1 = string.Join(' ', page.Where((_, i) => i % 5 is 0 or 1 or 2)); var half2 = string.Join(' ', page.Where((_, i) => i % 5 is 3 or 4 or 0));
        Check("два чтения складываются", Find(half1).Percent < 65 && Find(half1 + " " + half2).Percent > 90, Find(half1).Percent + " " + Find(half1 + " " + half2).Percent);
        r = Find("взял под мышку какую-то деревянную штуку завернутую в красный платок и крикнул что-то услышав своё имя");
        Check("слова с дефисом", r.Read[At("какую") + 1] && r.Read[At("что", At("крикнул")) + 1], r.Count.ToString());
        r = Find("жили ужасно далеко было их 25");
        Check("числа цифрами", r.Read[^1] && r.Read[^2], r.Count.ToString());
        Check("2681 словами", string.Join(' ', Numbers.ToWords(2681)) == "два тысяча шестьсот восемьдесят один" && Words.Like("две", "два") && Words.Like("тысячи", "тысяча"));
        var names = ReadMatch.NamesIn(Page);
        Check("имена найдены", names.Contains("александрыч") && names.Contains("лука") && !names.Contains("она") && !names.Contains("день"), string.Join(' ', names));
        var noNames = string.Join(' ', page.Where(w => !names.Contains(w)));
        r = Find(noNames, names);
        Check("нерасслышанные имена не мешают", r.Percent == 100 && r.Read[At("александрыч")], r.Percent.ToString());
        r = Find("жили были дед и баба и была у них курочка ряба снесла курочка яичко не простое а золотое дед бил бил не разбил баба била била не разбила мышка бежала хвостиком махнула яичко упало и разбилось дед плачет баба плачет а курочка кудахчет", names);
        Check("другой текст не засчитать", r.Percent < 20, r.Percent.ToString());
        r = Find(string.Join(' ', page.OrderBy(w => w)), names);
        Check("слова вразнобой не засчитать", r.Percent < 45, r.Percent.ToString());
        // Чтение подряд, где часть слов потеряна или услышана неверно: место чтения не должно убегать вперёд.
        int worst = 0, lost = 0;
        for (int seed = 0; seed < 30; seed++)
        {
            var rnd = new Random(seed);
            var said = new List<string>();
            for (int i = 0; i < page.Count; i++)
            {
                double x = rnd.NextDouble(), loss = 0.1 + 0.2 * (seed % 3);
                if (x > loss) said.Add(page[i]);
                else if (x < loss / 2) said.Add(page[rnd.Next(page.Count)]); // услышал другое слово, как назло, с этой же страницы
                int place = ReadMatch.Find(page, said, names).Place;
                worst = Math.Max(worst, place - i);
                if (i > 20 && place < i - 25) lost++;
            }
        }
        Check("страница не прыгает", worst <= 9 && lost == 0, $"вперёд {worst}, отстало {lost}");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) Find(string.Join(' ', Enumerable.Repeat(Page, 4)), names);
        Check("быстро", clock.ElapsedMilliseconds / 20 < 60, clock.ElapsedMilliseconds / 20 + " мс");
    }

    static InboxRequest Bad(int page, string kind) => new() { Kind = kind, User = "Миша", Book = "b1", Page = page, Engine = "tiny",
        Words = Enumerable.Range(0, 40).Select(i => new RecWord { W = "мама", S = i, E = i + 0.5 }).ToList() };

    static async Task PageAsk()
    {
        Console.WriteLine("Просьба засчитать страницу");
        Fresh();
        var c = Make();
        await c.HandlePageAsk(Bad(0, "heard"), false);
        Check("ушёл со страницы: только запись в журнал", fake.Calls.Count == 0 && File.ReadAllText(Paths.LogFile).Contains("heard: мама мама"));
        await c.HandlePageAsk(Bad(0, "askpage"), true);
        Check("родителю пришла просьба", fake.All.Contains("просит засчитать стр. 1") && fake.All.Contains("pg:y:1"), fake.All);
        Check("ребёнку подтверждение без зачёта", c.events[^1].Ok == null && c.st.BookProgress.GetValueOrDefault("b1") == 0);
        await c.HandlePageAsk(Bad(0, "askpage"), true);
        Check("вторая такая же не уходит", fake.Calls.Count(x => x.method == "sendMessage") == 1);
        async Task Press(string d) { fake.Press(d); await c.Handle(JsonDocument.Parse(fake.Updates[^1]).RootElement); }
        await Press("pg:n:1");
        Check("отказ: страница на месте", c.events[^1].Ok == false && c.st.BookProgress.GetValueOrDefault("b1") == 0);
        c.lastPageAsk = DateTime.MinValue;
        await c.HandlePageAsk(Bad(0, "askpage"), true);
        await Press("pg:y:2");
        Check("засчитано", c.events[^1].Ok == true && c.st.BookProgress["b1"] == 1 && c.st.ReadPagesToday == 1, c.LastEvent);
        await Press("pg:y:2");
        Check("второе нажатие ничего не меняет", c.st.ReadPagesToday == 1 && fake.All.Contains("неактуальна"));
    }

    static async Task LockAndRead()
    {
        Console.WriteLine("Блокировка");
        Fresh();
        var c = Make();
        await c.Command(1, "/lock", 1);
        Check("под сообщением кнопка «Снять блокировку»", fake.All.Contains("Снять блокировку") && fake.All.Contains("\"ul\""), fake.All);
        Check("читать можно", c.ReadingStatusNow().Allowed, c.ReadingStatusNow().Note);
        for (int i = 0; i < 2; i++) c.ReadPage(i);
        Check("страницы и минуты засчитаны", c.st.BookProgress["b1"] == 2 && c.st.ReadMinutesToday > 0);
        Check("ребёнку честно сказано", c.events.Any(e => e.Text.Contains("если родитель сегодня снимет блокировку")), c.LastEvent);
        Check("компьютер закрыт", c.Evaluate(DateTime.UtcNow).locked);
        c.StartSession("Миша");
        Check("начать нельзя", !c.st.Session);
        int left = c.LeftMinutes(DateTime.UtcNow);
        fake.Press("ul");
        await c.Handle(JsonDocument.Parse(fake.Updates[^1]).RootElement);
        Check("снята, минуты те же", !c.ForceLocked(DateTime.UtcNow) && c.LeftMinutes(DateTime.UtcNow) == left && c.st.GiftMinutes == 0 && left == 180 + c.st.ReadMinutesToday, left.ToString());
        Check("сам компьютер не открылся", c.Evaluate(DateTime.UtcNow).locked);
        c.StartSession("Миша");
        Check("теперь начать можно", c.st.Session);
        await c.Command(1, "/unlock", 1);
        Check("повторно: блокировки нет", fake.All.Contains("Блокировки сейчас нет"));
    }

    static async Task ConfigLost()
    {
        Console.WriteLine("Пропали настройки");
        Fresh();
        var c = Make();
        c.SaveConfig();
        File.Delete(Paths.ConfigFile);
        await c.Tick();
        Check("на ходу: вернулись из копии, служба работает", File.Exists(Paths.ConfigFile) && !c.exiting && c.cfg.BotToken == "111:SECRET" && c.cfg.Limits[0] == 180);
        File.Delete(Paths.ConfigFile);
        var d = new CoreService();
        var run = Task.Run(d.Run);
        await Task.Delay(1500);
        Check("при запуске: тоже", !run.IsCompleted && d.cfg?.PinHash == "x");
        File.WriteAllText(Paths.StopFile, "");
        await Task.WhenAny(run, Task.Delay(5000));
        File.Delete(Paths.StopFile);
    }

    /// Время идёт как в службе: конец сеанса каждую секунду пересчитывается и чуть сдвигается.
    static void Warnings()
    {
        Console.WriteLine("Предупреждения о конце времени");
        var w = new TimeWarning();
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var said = new List<string>();
        for (int i = 0; i < 600; i++)
            if (w.Next(start.AddMinutes(10).AddMilliseconds(i % 7), start.AddSeconds(i), "12:10") is string s) said.Add($"{i / 60}: {s}");
        Check("за 5 минут и за 1 минуту, по одному разу", said.Count == 2 && said[0].StartsWith("5: Осталось 5") && said[1].StartsWith("9: Осталась 1"), string.Join("; ", said));
        said.Clear();
        for (int i = 600; i < 1200; i++)
            if (w.Next(start.AddMinutes(20), start.AddSeconds(i), "12:20") is string s) said.Add(s);
        Check("после добавленного времени предупреждает снова", said.Count == 2, string.Join("; ", said));
    }
}
