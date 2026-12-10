using System.Text.Json;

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
    ToastForm toast;
    ReadingForm reading;

    /// Сообщения службы (показываются и на экране чтения).
    public event Action<string> Message;
    /// Ответ службы на прочитанную страницу.
    public event Action<AgentEvent> ReadingAnswer;
    public ReadingStatus Reading => Stale ? null : status?.Reading;
    bool ReadingOpen => reading != null && !reading.IsDisposed;

    public string StatusMessage = "";
    long lastEventId = -1;
    DateTime lastRequestUtc = DateTime.MinValue;
    DateTime? warnedFor;
    bool warned5, warned1;
    bool exiting;

    public static string User => Environment.UserName;
    public bool HasBot => status != null && status.HasBot && !Stale;
    public bool IsLocked => forms.Count > 0;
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

        tray = new NotifyIcon { Icon = SystemIcons.Shield, Text = "SafeKids", Visible = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Сколько осталось?", null, (_, _) => ShowRemaining());
        menu.Items.Add("📖 Почитать и заработать время", null, (_, _) => OpenReading());
        var piggy = new ToolStripMenuItem("🐷 Копилка");
        piggy.DropDownItems.Add("Потратить 15 минут", null, (_, _) => SpendSavings(15));
        piggy.DropDownItems.Add("Потратить 30 минут", null, (_, _) => SpendSavings(30));
        piggy.DropDownItems.Add("Потратить всё", null, (_, _) => SpendSavings(0));
        menu.Items.Add(piggy);
        menu.Opening += (_, _) =>
        {
            var r = Reading;
            piggy.Visible = r != null && r.Enabled;
            piggy.Text = r == null ? "🐷 Копилка" : $"🐷 Копилка: {r.SavedMinutes} мин";
            piggy.Enabled = r != null && r.CanSpend;
        };
        menu.Items.Add("Попросить ещё 30 минут", null, (_, _) => _ = RequestTime(30));
        menu.Items.Add("Попросить ещё 1 час", null, (_, _) => _ = RequestTime(60));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowRemaining();

        Application.ApplicationExit += (_, _) => Cleanup();
        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Log.Write("agent started");
        Tick();
    }

    void Cleanup()
    {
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
        Cleanup();
        ExitThread();
    }

    public string LockedInfo() =>
        Stale ? "Нет связи со службой SafeKids. Попросите родителя войти в свою учётную запись Windows."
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
        }

        // Если служба не отвечает — на всякий случай блокируем.
        bool locked = Stale || status.Locked;
        if (locked) ShowLock(); else HideLock();

        if (locked)
        {
            foreach (var f in forms)
            {
                if (!f.Visible) f.Show();
                f.TopMost = true;
                f.Refresh_();
            }
            if (ReadingOpen)
            {
                if (Form.ActiveForm != reading) { reading.TopMost = true; reading.BringToFront(); reading.Activate(); }
            }
            else if (Form.ActiveForm is not LockForm && forms.Count > 0) forms[0].Activate();
            tray.Text = "SafeKids: заблокировано";
        }
        else if (status.UntilUtc != null)
        {
            var until = status.UntilUtc.Value;
            var left = until - DateTime.UtcNow;
            tray.Text = $"SafeKids: открыто до {status.UntilText}";
            if (warnedFor != until) { warnedFor = until; warned5 = left.TotalMinutes <= 5; warned1 = left.TotalMinutes <= 1; }
            if (!warned5 && left.TotalMinutes <= 5) { warned5 = true; ShowToast($"Осталось 5 минут (до {status.UntilText})", true); }
            if (!warned1 && left.TotalMinutes <= 1) { warned1 = true; ShowToast("Осталась 1 минута! Сохраните игру или работу.", true); }
        }
    }

    void ShowLock()
    {
        if (forms.Count > 0) return;
        toast?.Close();
        StatusMessage = "";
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
    }

    void Say(string text)
    {
        StatusMessage = text;
        Message?.Invoke(text);
        if (!IsLocked && !ReadingOpen) ShowToast(text, false);
        foreach (var f in forms) f.Refresh_();
    }

    void ShowToast(string text, bool withRequest)
    {
        if (IsLocked) { StatusMessage = text; return; }
        toast?.Close();
        toast = new ToastForm(this, text, withRequest);
        toast.Show();
    }

    void ShowRemaining()
    {
        if (IsLocked || status.UntilUtc == null) return;
        var left = status.UntilUtc.Value - DateTime.UtcNow;
        ShowToast($"Компьютер открыт до {status.UntilText} (осталось {(int)Math.Ceiling(left.TotalMinutes)} мин)", true);
    }

    // ---------- чтение вслух ----------

    public void OpenReading()
    {
        var r = Reading;
        if (r == null || !r.Enabled) { Say("Чтение за время сейчас недоступно."); return; }
        if (ReadingOpen) { reading.Activate(); return; }
        toast?.Close();
        reading = new ReadingForm(this);
        reading.FormClosed += (_, _) => { reading = null; if (forms.Count > 0) forms[0].Activate(); };
        reading.Show();
        reading.Activate();
    }

    DateTime lastSpendUtc = DateTime.MinValue;

    /// Потратить минуты из копилки (0 — всё).
    public void SpendSavings(int minutes)
    {
        var r = Reading;
        if (r == null) { Say("Служба SafeKids не отвечает."); return; }
        if (!r.CanSpend) { Say(r.SpendNote); return; }
        if ((DateTime.UtcNow - lastSpendUtc).TotalSeconds < 3) return;
        lastSpendUtc = DateTime.UtcNow;
        Say(Send(new InboxRequest { Kind = "spend", User = User, Minutes = minutes }) ? "Открываю копилку…" : "Не удалось открыть копилку.");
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
        if (!HasBot) { Say("Telegram-бот не настроен. Попросите родителя ввести PIN."); return Task.CompletedTask; }
        if ((DateTime.UtcNow - lastRequestUtc).TotalSeconds < 60) { Say("Запрос уже отправлен. Подождите ответа."); return Task.CompletedTask; }
        lastRequestUtc = DateTime.UtcNow;
        Say(Send(new InboxRequest { Kind = "time", User = User, Minutes = minutes }) ? "Отправляю запрос…" : "Не удалось отправить запрос.");
        return Task.CompletedTask;
    }

    /// Возвращает текст для строки под полем PIN. Ответ службы придёт отдельным сообщением.
    public string TryPin(string pin)
    {
        if (Stale) return "Служба SafeKids не отвечает. Войдите в свою учётную запись (Ctrl+Alt+Del → Сменить пользователя).";
        Say(Send(new InboxRequest { Kind = "pin", User = User, Pin = pin }) ? "Проверяю PIN…" : "Не удалось проверить PIN.");
        return "";
    }
}
