namespace SafeKids;

/// Полноэкранное окно блокировки. На главном мониторе — кнопки, на остальных — просто тёмный экран.
public class LockForm : Form
{
    readonly AgentContext agent;
    readonly bool main;
    bool allowClose;

    readonly Label clock = new(), title = new(), info = new(), status = new(), pinError = new();
    readonly Panel box = new(), pinPanel = new();
    readonly TextBox pinBox = new();
    readonly LinkLabel parentLink = new();
    readonly List<Button> requestButtons = new();
    readonly Button readButton = new();
    readonly Label readNote = new(), piggyLabel = new();
    readonly List<Button> piggyButtons = new();

    static readonly Color Bg = Color.FromArgb(24, 28, 40);
    static readonly Color Fg = Color.FromArgb(235, 238, 245);
    static readonly Color Muted = Color.FromArgb(150, 160, 180);
    static readonly Color Accent = Color.FromArgb(76, 130, 255);

    public LockForm(AgentContext agent, Screen screen, bool main)
    {
        this.agent = agent;
        this.main = main;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = screen.Bounds;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Bg;
        ForeColor = Fg;
        KeyPreview = true;
        Text = "SafeKids";
        if (main) BuildUi();
        Resize += (_, _) => CenterBox();
    }

    void BuildUi()
    {
        box.Size = new Size(760, 800);
        box.BackColor = Bg;
        Controls.Add(box);
        int y = 0;
        Label L(Label l, string text, float size, Color color, int h, FontStyle style = FontStyle.Regular)
        {
            l.Text = text; l.Font = new Font("Segoe UI", size, style); l.ForeColor = color;
            l.AutoSize = false; l.TextAlign = ContentAlignment.MiddleCenter;
            l.SetBounds(0, y, box.Width, h); box.Controls.Add(l); y += h; return l;
        }
        L(clock, "", 64, Fg, 130, FontStyle.Bold);
        L(title, "🔒 Компьютер заблокирован", 26, Fg, 60);
        L(info, "", 15, Muted, 40);
        y += 30;

        var ask = L(new Label(), "Попросить у родителя ещё времени:", 13, Muted, 34);
        int bw = 200, gap = 20, x = (box.Width - (bw * 3 + gap * 2)) / 2;
        foreach (var (label, min) in new[] { ("15 минут", 15), ("30 минут", 30), ("1 час", 60) })
        {
            var b = new Button
            {
                Text = label, Font = new Font("Segoe UI", 14), FlatStyle = FlatStyle.Flat,
                BackColor = Accent, ForeColor = Color.White, Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 0;
            b.SetBounds(x, y, bw, 54);
            int m = min;
            b.Click += async (_, _) => await agent.RequestTime(m);
            box.Controls.Add(b);
            requestButtons.Add(b);
            x += bw + gap;
        }
        y += 70;
        readButton.Text = "📖 Почитать вслух и заработать время";
        readButton.Font = new Font("Segoe UI", 14);
        readButton.FlatStyle = FlatStyle.Flat;
        readButton.BackColor = Color.FromArgb(46, 140, 90);
        readButton.ForeColor = Color.White;
        readButton.Cursor = Cursors.Hand;
        readButton.FlatAppearance.BorderSize = 0;
        readButton.SetBounds((box.Width - 640) / 2, y, 640, 54);
        readButton.Click += (_, _) => agent.OpenReading();
        box.Controls.Add(readButton);
        y += 58;
        L(readNote, "", 11, Muted, 28);
        y += 4;
        piggyLabel.Font = new Font("Segoe UI", 13); piggyLabel.ForeColor = Fg;
        piggyLabel.AutoSize = false; piggyLabel.TextAlign = ContentAlignment.MiddleLeft;
        int px = (box.Width - 640) / 2;
        piggyLabel.SetBounds(px, y, 250, 44);
        box.Controls.Add(piggyLabel);
        int bx = px + 250;
        foreach (var (label, min) in new[] { ("+15 мин", 15), ("+30 мин", 30), ("Всё", 0) })
        {
            var b = new Button
            {
                Text = label, Font = new Font("Segoe UI", 12), FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(200, 120, 160), ForeColor = Color.White, Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 0;
            b.SetBounds(bx, y, 120, 44);
            int m = min;
            b.Click += (_, _) => agent.SpendSavings(m);
            box.Controls.Add(b);
            piggyButtons.Add(b);
            bx += 130;
        }
        y += 52;
        L(status, "", 13, Color.FromArgb(255, 210, 120), 60);
        y += 20;

        parentLink.Text = "Я родитель (ввести PIN)";
        parentLink.Font = new Font("Segoe UI", 11);
        parentLink.LinkColor = Muted; parentLink.ActiveLinkColor = Fg;
        parentLink.AutoSize = false; parentLink.TextAlign = ContentAlignment.MiddleCenter;
        parentLink.SetBounds(0, y, box.Width, 30);
        parentLink.Click += (_, _) => { pinPanel.Visible = true; parentLink.Visible = false; pinBox.Focus(); };
        box.Controls.Add(parentLink);

        pinPanel.SetBounds(0, y, box.Width, 110);
        pinPanel.Visible = false;
        box.Controls.Add(pinPanel);
        pinBox.Font = new Font("Segoe UI", 16);
        pinBox.UseSystemPasswordChar = true;
        pinBox.MaxLength = 12;
        pinBox.SetBounds(box.Width / 2 - 170, 0, 200, 40);
        pinBox.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SubmitPin(); } };
        pinPanel.Controls.Add(pinBox);
        var ok = new Button { Text = "Открыть", Font = new Font("Segoe UI", 12), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(60, 66, 85), ForeColor = Fg };
        ok.SetBounds(box.Width / 2 + 40, 0, 130, 40);
        ok.Click += (_, _) => SubmitPin();
        pinPanel.Controls.Add(ok);
        pinError.Font = new Font("Segoe UI", 11); pinError.ForeColor = Color.FromArgb(255, 120, 120);
        pinError.AutoSize = false; pinError.TextAlign = ContentAlignment.MiddleCenter;
        pinError.SetBounds(0, 50, box.Width, 30);
        pinPanel.Controls.Add(pinError);

        CenterBox();
        Refresh_();
    }

    void SubmitPin()
    {
        var err = agent.TryPin(pinBox.Text);
        pinBox.Text = "";
        if (err != null) pinError.Text = err;
    }

    void CenterBox()
    {
        if (!main) return;
        box.Left = Math.Max(0, (ClientSize.Width - box.Width) / 2);
        box.Top = Math.Max(0, (ClientSize.Height - box.Height) / 2);
    }

    public void Refresh_()
    {
        if (!main) return;
        clock.Text = DateTime.Now.ToString("HH:mm");
        info.Text = agent.LockedInfo();
        status.Text = agent.StatusMessage;
        foreach (var b in requestButtons) b.Enabled = agent.HasBot;
        var r = agent.Reading;
        readButton.Visible = readNote.Visible = r != null && r.Enabled;
        piggyLabel.Visible = r != null && r.Enabled && r.SavedMinutes > 0;
        foreach (var b in piggyButtons) { b.Visible = piggyLabel.Visible; b.Enabled = r != null && r.CanSpend; }
        if (r != null) piggyLabel.Text = $"🐷 В копилке {r.SavedMinutes} мин";
        if (r != null)
        {
            readButton.Enabled = r.Allowed;
            readNote.Text = !r.Allowed ? r.Note
                : r.SavedMinutes > 0 && !r.CanSpend ? r.SpendNote
                : $"Каждые {r.WordsPerUnit} прочитанных слов — {r.MinutesPerUnit} минут в копилку. Сегодня заработано {r.TodayMinutes} из {r.CapMinutes}.";
        }
        if (!agent.HasBot && string.IsNullOrEmpty(agent.StatusMessage))
            status.Text = "Telegram-бот не настроен — открыть может только родитель по PIN.";
    }

    public void ForceClose() { allowClose = true; Close(); }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!allowClose && e.CloseReason != CloseReason.WindowsShutDown) e.Cancel = true;
        base.OnFormClosing(e);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: не показывать в Alt+Tab
            return cp;
        }
    }
}

/// Маленькое уведомление в правом нижнем углу (когда компьютер открыт).
public class ToastForm : Form
{
    public ToastForm(AgentContext agent, string text, bool withRequest)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(24, 28, 40);
        ForeColor = Color.White;
        Size = new Size(380, withRequest ? 150 : 100);
        var wa = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(wa.Right - Width - 16, wa.Bottom - Height - 16);

        var lbl = new Label { Text = "SafeKids\n" + text, Font = new Font("Segoe UI", 11), AutoSize = false, ForeColor = Color.White };
        lbl.SetBounds(16, 12, Width - 50, 70);
        Controls.Add(lbl);
        var close = new Label { Text = "✕", Font = new Font("Segoe UI", 11), ForeColor = Color.Gray, Cursor = Cursors.Hand, AutoSize = true };
        close.Location = new Point(Width - 28, 8);
        close.Click += (_, _) => Close();
        Controls.Add(close);
        if (withRequest)
        {
            int x = 16;
            foreach (var (label, min) in new[] { ("Ещё 30 мин", 30), ("Ещё 1 час", 60) })
            {
                var b = new Button { Text = label, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(76, 130, 255), ForeColor = Color.White, Font = new Font("Segoe UI", 10) };
                b.FlatAppearance.BorderSize = 0;
                b.SetBounds(x, 92, 160, 40);
                int m = min;
                b.Click += async (_, _) => { Close(); await agent.RequestTime(m); };
                Controls.Add(b);
                x += 176;
            }
        }
        var t = new System.Windows.Forms.Timer { Interval = 30000 };
        t.Tick += (_, _) => { t.Stop(); Close(); };
        t.Start();
    }

    protected override bool ShowWithoutActivation => true;
}
