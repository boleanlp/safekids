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
