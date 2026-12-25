namespace SafeKids;

/// Полноэкранное окно блокировки. На главном мониторе — кнопки, на остальных — только пейзаж.
public class LockForm : CanvasForm
{
    readonly AgentContext agent;
    readonly bool main;
    readonly HomeView home;
    readonly PinView pin;
    readonly SceneView scene = new();
    string typed = "";
    DateTime pinTouched;
    string shown = "";
    bool allowClose;

    public LockForm(AgentContext agent, Screen screen, bool main) : base(screen.Bounds)
    {
        this.agent = agent;
        this.main = main;
        home = new HomeView
        {
            Start = agent.Start,
            Read = agent.OpenReading,
            ToggleEvening = agent.ToggleEvening,
            ToggleAsk = () => { home.AskOpen = !home.AskOpen; Refresh_(); },
            Ask = m => _ = agent.RequestTime(m),
            Parent = OpenPin,
        };
        pin = new PinView { Key = Type, Delete = Erase, Back = ClosePin, Submit = SubmitPin };
        View = main ? home : scene;
        Refresh_();
    }

    // ---------- PIN ----------

    void OpenPin()
    {
        typed = "";
        agent.StatusMessage = "";
        pinTouched = DateTime.UtcNow;
        View = pin;
        Refresh_();
    }

    void ClosePin() { typed = ""; agent.StatusMessage = ""; View = home; Refresh_(); }

    void Type(char c) { if (typed.Length < 12) typed += c; agent.StatusMessage = ""; pinTouched = DateTime.UtcNow; Refresh_(); }

    void Erase() { if (typed.Length > 0) typed = typed[..^1]; pinTouched = DateTime.UtcNow; Refresh_(); }

    void SubmitPin()
    {
        if (typed.Length < 4) return;
        var p = typed;
        typed = "";
        agent.TryPin(p);
        Refresh_();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!main || View != pin) return;
        if (e.KeyCode is >= Keys.D0 and <= Keys.D9 && !e.Shift) Type((char)('0' + (e.KeyCode - Keys.D0)));
        else if (e.KeyCode is >= Keys.NumPad0 and <= Keys.NumPad9) Type((char)('0' + (e.KeyCode - Keys.NumPad0)));
        else if (e.KeyCode == Keys.Back) Erase();
        else if (e.KeyCode == Keys.Enter) SubmitPin();
        else if (e.KeyCode == Keys.Escape) ClosePin();
        else return;
        e.SuppressKeyPress = true;
    }

    // ---------- обновление раз в секунду ----------

    public void Refresh_()
    {
        var s = agent.Status;
        View.Evening = agent.Evening;
        if (!main)
        {
            scene.Left = s.TotalMinutes > 0 ? (float)agent.LeftMinutes / s.TotalMinutes : 0;
            Update($"{agent.Evening}{scene.Left:0.00}");
            return;
        }
        if (View == pin && (DateTime.UtcNow - pinTouched).TotalSeconds > 60) { ClosePin(); return; }
        pin.Length = typed.Length;
        pin.Message = agent.StatusMessage;
        var r = agent.Reading;
        home.Clock = DateTime.Now.ToString("HH:mm");
        home.CanStart = agent.CanStart;
        home.HasBot = agent.HasBot;
        home.LeftMinutes = agent.LeftMinutes;
        home.TotalMinutes = s.TotalMinutes;
        home.UntilText = s.HoursUntilText;
        home.Info = agent.LockedInfo();
        home.AsksLeft = s.AsksLeft;
        home.AsksPerDay = s.AsksPerDay;
        home.AskWait = agent.AskWaiting;
        if (!home.HasBot || home.AsksPerDay == 0) home.AskOpen = false;
        home.Message = agent.StatusMessage;
        home.AskNote = agent.StatusMessage.Length > 0 ? agent.StatusMessage
            : s.AsksLeft > 0 ? "Родитель получит сообщение и ответит"
            : $"На сегодня это всё. Завтра снова будет {s.AsksPerDay} {Ru.Plural(s.AsksPerDay, "раз", "раза", "раз")}";
        home.ReadOn = r != null && r.Enabled;
        if (r != null)
        {
            home.ReadAllowed = r.Allowed;
            home.ReadNote = r.Note;
            home.ReadCapReached = r.TodayMinutes >= r.CapMinutes;
            home.WordsPerUnit = r.WordsPerUnit;
            home.MinutesPerUnit = r.MinutesPerUnit;
        }
        Update(string.Join('|', View == pin, typed.Length, agent.Evening, home.Clock, home.CanStart, home.HasBot, home.LeftMinutes, home.TotalMinutes, home.UntilText,
            home.Info, home.AsksLeft, home.AsksPerDay, home.AskWait, home.AskOpen, home.Message, home.ReadOn, home.ReadAllowed, home.ReadNote, home.ReadCapReached, home.WordsPerUnit, home.MinutesPerUnit));
    }

    /// Перерисовываем, только если что-то изменилось.
    void Update(string key)
    {
        if (key == shown) return;
        shown = key;
        Invalidate();
    }

    public void ForceClose() { allowClose = true; Close(); }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!allowClose && e.CloseReason != CloseReason.WindowsShutDown) e.Cancel = true;
        base.OnFormClosing(e);
    }
}

/// Перерыв для глаз поверх рабочего стола.
public class BreakForm : CanvasForm
{
    readonly BreakView view = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 200 };
    readonly DateTime until = DateTime.UtcNow.AddSeconds(BreakView.Seconds);

    public BreakForm(bool evening) : base(Screen.PrimaryScreen!.Bounds)
    {
        view.Evening = evening;
        view.Done = Close;
        View = view;
        timer.Tick += (_, _) =>
        {
            int left = Math.Max(0, (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds));
            if (left == view.Left) return;
            view.Left = left;
            Invalidate();
            if (left == 0) { timer.Interval = 15000; return; }
        };
        timer.Tick += (_, _) => { if (DateTime.UtcNow > until.AddSeconds(14)) Close(); }; // не нажали «Вернуться» — закрываем сами
        timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { timer.Dispose(); base.OnFormClosed(e); }
}
