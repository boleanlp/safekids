using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace SafeKids;

/// Программа в сеансе ребёнка: только показывает экран блокировки и передаёт запросы службе.
/// Все решения принимает служба (CoreService), которая работает от имени SYSTEM.
public class AgentContext : ApplicationContext
{
    static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    AgentStatus status;
    readonly List<LockForm> forms = new();
    readonly System.Windows.Forms.Timer timer;
    readonly NotifyIcon tray;
    readonly EyeCare eyes = new();
    PanelForm panel;
    ReadingForm reading;
    BreakForm rest;

    /// Ответ службы на прочитанную страницу.
    public event Action<AgentEvent> ReadingAnswer;
    public ReadingStatus Reading => Stale ? null : status?.Reading;
    bool ReadingOpen => reading != null && !reading.IsDisposed;

    string statusMessage = "";
    DateTime statusUtc;
    /// Последний ответ службы или родителя. Сам исчезает: обычный через полминуты, ожидание ответа — через 5 минут.
    public string StatusMessage
    {
        get => (DateTime.UtcNow - statusUtc).TotalSeconds < (statusMessage.Contains("Ждём ответа") ? 300 : 30) ? statusMessage : "";
        set { statusMessage = value; statusUtc = DateTime.UtcNow; }
    }
    long lastEventId = -1;
    DateTime lastRequestUtc = DateTime.MinValue;
    DateTime? warnedFor;
    bool warned5, warned1;
    bool exiting;

    public static string User => Environment.UserName;
    public AgentStatus Status => status;
    public bool Evening => eyes.Evening;
    /// Просьба уже отправлена, ждём ответа (служба принимает не чаще раза в минуту).
    public bool AskWaiting { get; private set; }
    public bool HasBot => status != null && status.HasBot && !Stale;
    public bool IsLocked => forms.Count > 0;
    public bool CanStart => !Stale && status.CanStart;
    public int LeftMinutes => Stale ? 0 : status.LeftMinutes;
    bool Stale => status == null || DateTime.UtcNow - status.UpdatedUtc > StaleAfter;

    public static AgentStatus ReadStatus()
    {
        try
        {
            if (!File.Exists(Paths.StatusFile)) return null;
            return JsonSerializer.Deserialize<AgentStatus>(File.ReadAllText(Paths.StatusFile));
        }
        catch { return null; }
    }

    public AgentContext(AgentStatus first)
    {
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        status = first;
        lastEventId = first.Events.Count == 0 ? 0 : first.Events.Max(e => e.Id);

        tray = new NotifyIcon { Icon = AppIcon(), Text = App.Title, Visible = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Сколько осталось?", null, (_, _) => ShowRemaining());
        menu.Items.Add("Закончить и сохранить время", null, (_, _) => Stop());
        menu.Items.Add("Почитать и заработать время", null, (_, _) => OpenReading());
        menu.Items.Add("Перерыв для глаз", null, (_, _) => StartBreak());
        menu.Items.Add("Ещё время: 30 минут", null, (_, _) => _ = RequestTime(30));
        menu.Items.Add("Ещё время: 1 час", null, (_, _) => _ = RequestTime(60));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowRemaining();

        Application.ApplicationExit += (_, _) => Cleanup();
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Log.Write("agent started");
        Tick();
    }

    static Icon AppIcon()
    {
        try { return new Icon(typeof(AgentContext).Assembly.GetManifestResourceStream("app.ico")!, SystemInformation.SmallIconSize); }
        catch (Exception e) { Log.Write("icon: " + e.Message); return SystemIcons.Shield; }
    }

    /// Windows выключается: служба должна успеть написать родителю, пока ещё есть интернет.
    void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        if (e.Reason != SessionEndReasons.SystemShutdown) return;
        Log.Write("windows is shutting down");
        eyes.Off();
        if (Send(new InboxRequest { Kind = "shutdown", User = User })) Thread.Sleep(2500);
    }

    /// За компьютер сел другой пользователь: тёплый свет — только для ребёнка.
    void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        bool away = e.Reason is SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.SessionLock;
        bool back = e.Reason is SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect or SessionSwitchReason.SessionUnlock;
        if (away) { sessionAway = true; eyes.Off(); }
        else if (back) sessionAway = false;
    }

    bool sessionAway;

    public void ToggleEvening()
    {
        eyes.Toggle();
        foreach (var f in forms) f.Refresh_();
        if (ReadingOpen) reading.RefreshInfo();
    }

    void Cleanup()
    {
        SystemEvents.SessionEnding -= OnSessionEnding;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        eyes.Off();
        KeyboardHook.Disable();
        Sys.SetTaskManagerDisabled(false);
        tray.Visible = false;
    }

    void Quit(string why)
    {
        if (exiting) return;
        exiting = true;
        Log.Write("agent exit: " + why);
        timer.Stop();
        foreach (var f in forms) f.ForceClose();
        forms.Clear();
        if (ReadingOpen) reading.Close();
        rest?.Close();
        panel?.Close();
        Cleanup();
        ExitThread();
    }

    public string LockedInfo() =>
        Stale ? $"Нет связи с {App.Title}. Подожди минуту. Если не поможет, родителю нужно войти в свою учётную запись Windows"
              : status.Info;

    // ---------- главный цикл ----------

    void Tick()
    {
        if (exiting) return;
        if (File.Exists(Paths.StopFile)) { Quit("stop file"); return; }
        var s = ReadStatus();
        if (s != null) status = s;
        if (!status.ChildUsers.Contains(User, StringComparer.OrdinalIgnoreCase)) { Quit("user not in list"); return; }

        foreach (var e in status.Events.Where(e => e.Id > lastEventId).OrderBy(e => e.Id))
        {
            lastEventId = e.Id;
            if (e.User != null && !string.Equals(e.User, User, StringComparison.OrdinalIgnoreCase)) continue;
            if (e.Ok != null)
            {
                if (ReadingOpen) ReadingAnswer?.Invoke(e); else Say(e.Text);
            }
            else Say(e.Text);
            if (e.Ok == null && !e.Text.Contains("Ждём ответа")) AskWaiting = false;
        }
        if (AskWaiting && (DateTime.UtcNow - lastRequestUtc).TotalSeconds > 60) AskWaiting = false;
        if (!sessionAway) eyes.Tick(Stale ? null : status);

        // Если служба не отвечает — на всякий случай блокируем.
        bool locked = Stale || status.Locked;
        if (locked) ShowLock(); else HideLock();
        TickPanel(locked);

        if (locked)
        {
            foreach (var f in forms)
            {
                if (!f.Visible) f.Show();
                // Пока открыто чтение, не поднимаем экран блокировки поверх него (иначе экран мерцает).
                if (!ReadingOpen) f.TopMost = true;
                f.Refresh_();
            }
            if (ReadingOpen)
            {
                if (Form.ActiveForm is not ReadingForm) { reading.BringToFront(); reading.Activate(); }
            }
            else if (Form.ActiveForm is not LockForm && forms.Count > 0) forms[0].Activate();
            tray.Text = App.Title + ": закрыто";
        }
        else if (status.UntilUtc != null)
        {
            var until = status.UntilUtc.Value;
            var left = until - DateTime.UtcNow;
            tray.Text = status.Session ? $"{App.Title}: осталось {(int)Math.Ceiling(left.TotalMinutes)} мин (до {status.UntilText})" : $"{App.Title}: открыто до {status.UntilText}";
            if (warnedFor != until) { warnedFor = until; warned5 = left.TotalMinutes <= 5; warned1 = left.TotalMinutes <= 1; }
            if (!warned5 && left.TotalMinutes <= 5) { warned5 = true; ShowToast($"Осталось 5 минут (до {status.UntilText})", true); }
            if (!warned1 && left.TotalMinutes <= 1) { warned1 = true; ShowToast("Осталась 1 минута! Сохрани игру или работу.", true); }
        }
    }

    string screenLayout = "";

    void ShowLock()
    {
        // Подключили монитор или сменили разрешение: окна блокировки строим заново по новым размерам.
        var layout = string.Join(';', Screen.AllScreens.Select(s => s.Bounds.ToString()));
        if (forms.Count > 0)
        {
            if (layout == screenLayout) return;
            Log.Write("screens changed: " + layout);
            foreach (var f in forms) f.ForceClose();
            forms.Clear();
        }
        screenLayout = layout;
        rest?.Close();
        panel?.Hide();
        if (!StatusMessage.Contains("законч") && !StatusMessage.Contains("Пауза")) StatusMessage = "";
        bool first = true;
        foreach (var screen in Screen.AllScreens.OrderByDescending(s => s.Primary))
        {
            var f = new LockForm(this, screen, first);
            first = false;
            forms.Add(f);
            f.Show();
        }
        KeyboardHook.Enable();
        Sys.SetTaskManagerDisabled(true);
        Log.Write("locked");
    }

    void HideLock()
    {
        if (forms.Count == 0) return;
        foreach (var f in forms) f.ForceClose();
        forms.Clear();
        KeyboardHook.Disable();
        Sys.SetTaskManagerDisabled(false);
        Log.Write("unlocked");
        usedSeconds = 0;
        ShowPanel(PanelView.Mode.Full, 12);
    }

    void Say(string text)
    {
        StatusMessage = text;
        if (!IsLocked && !ReadingOpen) ShowToast(text, false);
        foreach (var f in forms) f.Refresh_();
    }

    // ---------- окошко на рабочем столе ----------

    DateTime panelUntil;
    string panelKey = "";
    /// Сколько секунд за компьютером без перерыва для глаз.
    double usedSeconds;
    DateTime lastUse = DateTime.UtcNow;

    void ShowToast(string text, bool withRequest, bool offerBreak = false)
    {
        if (IsLocked) { StatusMessage = text; return; }
        EnsurePanel();
        panel.Panel.Message = text;
        panel.Panel.OfferTime = withRequest && HasBot && status.AsksLeft > 0;
        panel.Panel.OfferBreak = offerBreak;
        ShowPanel(PanelView.Mode.Message, 30);
    }

    void EnsurePanel()
    {
        if (panel != null && !panel.IsDisposed) return;
        panel = new PanelForm();
        var v = panel.Panel;
        v.Stop = Stop;
        v.Break = StartBreak;
        v.Expand = () => ShowPanel(PanelView.Mode.Full, 20);
        v.Collapse = v.Close = () => ShowPanel(PanelView.Mode.Pill, 0);
        v.Ask = m => { ShowPanel(PanelView.Mode.Pill, 0); _ = RequestTime(m); };
    }

    /// Показывает окошко; через seconds секунд оно само сворачивается до маленького.
    void ShowPanel(PanelView.Mode mode, int seconds)
    {
        EnsurePanel();
        panel.Panel.Show = mode;
        panelUntil = DateTime.UtcNow.AddSeconds(seconds);
        panelKey = "";
        TickPanel(IsLocked);
    }

    void TickPanel(bool locked)
    {
        if (locked || status.UntilUtc == null) { panel?.Hide(); lastUse = DateTime.UtcNow; return; }
        EnsurePanel();
        var v = panel.Panel;
        if (v.Show != PanelView.Mode.Pill && DateTime.UtcNow > panelUntil) v.Show = PanelView.Mode.Pill;
        var leftMin = (int)Math.Ceiling((status.UntilUtc.Value - DateTime.UtcNow).TotalMinutes - 0.01);
        v.Session = status.Session;
        v.LeftMinutes = Math.Max(0, leftMin);
        v.OpenUntil = status.UntilText;
        v.Evening = Evening;

        // Поверх полноэкранной игры или видео маленькое окошко не висит; предупреждения показываем всегда.
        bool hide = ReadingOpen || rest != null || (v.Show == PanelView.Mode.Pill && Foreground.IsFullScreen());
        if (hide) panel.Hide();
        else
        {
            var key = $"{v.Show}|{v.Session}|{v.LeftMinutes}|{v.OpenUntil}|{v.Evening}|{v.Message}|{v.OfferTime}|{v.OfferBreak}";
            bool shown = panel.Visible;
            if (!shown) panel.Show();
            if (!shown || key != panelKey) { panelKey = key; panel.Render(); }
            panel.TopMost = true;
        }

        // Напоминание о перерыве для глаз. Не прерываем игру: ребёнок сам нажимает, когда удобно.
        var now = DateTime.UtcNow;
        var step = (now - lastUse).TotalSeconds;
        lastUse = now;
        if (step > 120) usedSeconds = 0; // компьютер спал
        else if (!ReadingOpen && rest == null) usedSeconds += step;
        int every = status.BreakEveryMinutes;
        if (every > 0 && usedSeconds >= every * 60 && v.Show == PanelView.Mode.Pill && !ReadingOpen && rest == null)
        {
            usedSeconds = Math.Max(0, (every - 5) * 60); // не нажал — напомним через 5 минут
            ShowToast("Глазам пора отдохнуть. Посмотри 20 секунд вдаль, время на паузе.", false, offerBreak: true);
        }
    }

    void ShowRemaining()
    {
        if (!IsLocked && status.UntilUtc != null) ShowPanel(PanelView.Mode.Full, 20);
    }

    /// Начался перерыв: служба на 20 секунд перестаёт считать время.
    public void BreakStarted() { usedSeconds = 0; Send(new InboxRequest { Kind = "break", User = User }); }

    void StartBreak()
    {
        if (IsLocked || rest != null || ReadingOpen) return;
        BreakStarted();
        rest = new BreakForm(Evening);
        rest.FormClosed += (_, _) => { rest = null; ShowPanel(PanelView.Mode.Pill, 0); };
        panel?.Hide();
        rest.Show();
        rest.Activate();
    }

    // ---------- чтение вслух ----------

    public void OpenReading()
    {
        var r = Reading;
        if (r == null || !r.Enabled) { Say("Чтение за время сейчас недоступно."); return; }
        if (ReadingOpen) { reading.Activate(); return; }
        rest?.Close();
        panel?.Hide();
        reading = new ReadingForm(this);
        reading.FormClosed += (_, _) => { reading = null; if (forms.Count > 0) forms[0].Activate(); };
        reading.Show();
        reading.Activate();
    }

    public bool SendReading(InboxRequest req)
    {
        req.User = User;
        return Send(req);
    }

    // ---------- запросы к службе ----------

    static bool Send(InboxRequest req)
    {
        try
        {
            var path = Path.Combine(Paths.InboxDir, Guid.NewGuid().ToString("N") + ".json");
            using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(fs, req);
            return true;
        }
        catch (Exception e) { Log.Write("inbox write: " + e.Message); return false; }
    }

    public Task RequestTime(int minutes)
    {
        if (!HasBot) { Say("Telegram-бот не настроен. Компьютер может открыть родитель по PIN."); return Task.CompletedTask; }
        if ((DateTime.UtcNow - lastRequestUtc).TotalSeconds < 60) { Say("Уже отправлено родителю. Ждём ответа…"); return Task.CompletedTask; }
        if (status.AsksLeft <= 0) { Say("На сегодня это всё. Завтра можно будет снова."); return Task.CompletedTask; }
        lastRequestUtc = DateTime.UtcNow;
        AskWaiting = Send(new InboxRequest { Kind = "time", User = User, Minutes = minutes });
        Say(AskWaiting ? "Отправляю родителю…" : "Не получилось отправить.");
        return Task.CompletedTask;
    }

    public void Start() => Say(Send(new InboxRequest { Kind = "start", User = User }) ? "Запускаю…" : "Не удалось связаться со службой.");

    public void Stop()
    {
        if (IsLocked || !status.Session) { Say("Сейчас время не идёт."); return; }
        Send(new InboxRequest { Kind = "stop", User = User });
    }

    /// Ответ службы придёт отдельным сообщением.
    public void TryPin(string pin)
    {
        if (Stale) { Say("Программа не отвечает. Войдите в свою учётную запись (Ctrl+Alt+Del → Сменить пользователя)."); return; }
        Say(Send(new InboxRequest { Kind = "pin", User = User, Pin = pin }) ? "Проверяю PIN…" : "Не удалось проверить PIN.");
    }
}

/// Занимает ли активное окно весь экран (игра или видео).
static class Foreground
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr wnd, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr wnd, char[] name, int max);

    public static bool IsFullScreen()
    {
        var w = GetForegroundWindow();
        if (w == IntPtr.Zero || !GetWindowRect(w, out var r)) return false;
        var name = new char[64];
        int n = GetClassNameW(w, name, name.Length);
        if (new string(name, 0, n) is "Progman" or "WorkerW" or "Shell_TrayWnd") return false; // рабочий стол
        var b = Screen.FromHandle(w).Bounds;
        return r.L <= b.Left && r.T <= b.Top && r.R >= b.Right && r.B >= b.Bottom;
    }
}
