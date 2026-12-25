namespace SafeKids;

/// Окно настройки для родителя (запускается с правами администратора).
public class SetupForm : Form
{
    readonly AppConfig cfg;
    readonly bool editing;
    readonly TextBox token = new(), pin1 = new(), pin2 = new(), schedule = new();
    readonly Label botStatus = new(), parentsLabel = new(), schedPreview = new(), userWarn = new();
    readonly Button checkBot = new(), checkPair = new(), save = new(), remove = new();
    readonly CheckedListBox users = new();
    readonly List<(string name, bool admin)> localUsers;
    string pairCode;
    long tgOffset;

    public SetupForm()
    {
        editing = Installer.IsInstalled;
        cfg = editing ? Store.Load<AppConfig>(Paths.ConfigFile) : new AppConfig();
        localUsers = Installer.LocalUsers();

        Text = editing ? "Kids Time Control — настройки" : "Kids Time Control — установка";
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        AutoScroll = true;
        ClientSize = new Size(640, 860);

        int y = 12;
        const int W = 600, X = 20;
        Label Head(string t) { var l = new Label { Text = t, Font = new Font("Segoe UI", 12, FontStyle.Bold), AutoSize = false }; l.SetBounds(X, y, W, 28); Controls.Add(l); y += 30; return l; }
        Label Note(string t, int h) { var l = new Label { Text = t, AutoSize = false, ForeColor = Color.DimGray }; l.SetBounds(X, y, W, h); Controls.Add(l); y += h; return l; }

        // 1. Telegram
        Head("1. Telegram-бот (можно пропустить)");
        Note("В Telegram откройте @BotFather → /newbot → придумайте имя. Он пришлёт токен — вставьте его сюда:", 40);
        token.SetBounds(X, y, 420, 28); token.Text = cfg.BotToken; Controls.Add(token);
        checkBot.Text = "Подключить"; checkBot.SetBounds(X + 430, y - 1, 170, 30); checkBot.Click += async (_, _) => await CheckBot(); Controls.Add(checkBot);
        y += 36;
        botStatus.AutoSize = false; botStatus.SetBounds(X, y, W, 48); Controls.Add(botStatus); y += 50;
        checkPair.Text = "Я отправил код боту — проверить"; checkPair.SetBounds(X, y, 300, 30); checkPair.Enabled = false;
        checkPair.Click += async (_, _) => await CheckPair(); Controls.Add(checkPair);
        parentsLabel.AutoSize = false; parentsLabel.SetBounds(X + 310, y + 5, 290, 24); Controls.Add(parentsLabel);
        y += 44;

        // 2. PIN
        Head("2. PIN-код родителя");
        Note(editing ? "Оставьте пустым, чтобы не менять. PIN открывает экран блокировки без Telegram."
                     : "Цифры, минимум 4. PIN открывает экран блокировки без Telegram.", 24);
        var l1 = new Label { Text = "PIN:", AutoSize = true }; l1.Location = new Point(X, y + 4); Controls.Add(l1);
        pin1.SetBounds(X + 50, y, 150, 28); pin1.UseSystemPasswordChar = true; Controls.Add(pin1);
        var l2 = new Label { Text = "Ещё раз:", AutoSize = true }; l2.Location = new Point(X + 230, y + 4); Controls.Add(l2);
        pin2.SetBounds(X + 300, y, 150, 28); pin2.UseSystemPasswordChar = true; Controls.Add(pin2);
        y += 44;

        // 3. Расписание
        Head("3. Разрешённые часы");
        Note("Например: пн-пт 14:30-21:00; сб,вс 11:00-21:00. Лимит в день (3 ч) и тренировки настраиваются в боте.", 24);
        schedule.SetBounds(X, y, W, 50); schedule.Multiline = true; schedule.Text = cfg.Schedule; Controls.Add(schedule);
        y += 56;
        schedPreview.AutoSize = false; schedPreview.SetBounds(X, y, W, 130); schedPreview.Font = new Font("Consolas", 10); Controls.Add(schedPreview);
        y += 134;
        schedule.TextChanged += (_, _) => UpdatePreview();

        // 4. Пользователи
        Head("4. Кого блокировать");
        Note("Отметьте учётную запись Windows ребёнка. У ребёнка должна быть обычная учётная запись (не администратор).", 40);
        users.SetBounds(X, y, W, 110); users.CheckOnClick = true; Controls.Add(users);
        foreach (var (name, admin) in localUsers)
        {
            var label = name + (admin ? "  (администратор)" : "") +
                        (string.Equals(name, Environment.UserName, StringComparison.OrdinalIgnoreCase) ? "  — это вы" : "");
            users.Items.Add(label, cfg.ChildUsers.Contains(name, StringComparer.OrdinalIgnoreCase));
        }
        users.ItemCheck += (_, _) => BeginInvoke(UpdateWarn);
        y += 114;
        userWarn.AutoSize = false; userWarn.SetBounds(X, y, W, 60); userWarn.ForeColor = Color.DarkRed; Controls.Add(userWarn);
        y += 64;

        save.Text = editing ? "Сохранить" : "Установить";
        save.Font = new Font("Segoe UI", 11, FontStyle.Bold);
        save.SetBounds(X, y, 220, 40);
        save.Click += (_, _) => Save();
        Controls.Add(save);
        if (editing)
        {
            remove.Text = "Удалить Kids Time Control";
            remove.SetBounds(X + W - 180, y, 180, 40);
            remove.Click += (_, _) => Remove();
            Controls.Add(remove);
        }

        UpdatePreview();
        UpdateWarn();
        UpdateParents();
        FormClosed += (_, _) => { try { File.Delete(Paths.PairingFile); } catch { } };
    }

    List<string> CheckedUsers() =>
        users.CheckedIndices.Cast<int>().Select(i => localUsers[i].name).ToList();

    void UpdatePreview()
    {
        var s = Schedule.Parse(schedule.Text, out var err);
        schedPreview.ForeColor = s == null ? Color.DarkRed : Color.DarkGreen;
        schedPreview.Text = s == null ? err : s.Describe();
    }

    void UpdateWarn()
    {
        var msgs = new List<string>();
        foreach (var u in CheckedUsers())
        {
            if (localUsers.First(l => l.name == u).admin)
                msgs.Add($"⚠ {u} — администратор: сможет отключить Kids Time Control. Сделайте учётную запись обычной (Параметры → Учётные записи).");
            if (string.Equals(u, Environment.UserName, StringComparison.OrdinalIgnoreCase))
                msgs.Add("ℹ Вы отметили себя — компьютер будет блокироваться и для вас (удобно для проверки).");
        }
        userWarn.Text = string.Join("\n", msgs);
    }

    void UpdateParents()
    {
        parentsLabel.Text = cfg.ParentChatIds.Count == 0 ? "Родитель не подключён" : $"Подключено родителей: {cfg.ParentChatIds.Count} ✅";
    }

    async Task CheckBot()
    {
        checkBot.Enabled = false;
        botStatus.ForeColor = Color.Black;
        botStatus.Text = "Проверяю…";
        try
        {
            // Пока идёт подключение, служба не читает сообщения бота, иначе она «съест» код.
            try { File.WriteAllText(Paths.PairingFile, DateTime.UtcNow.ToString("o")); } catch { }
            var tg = new Tg(token.Text);
            var me = await tg.GetMe();
            var updates = await tg.GetUpdates(-1, 0); // узнаём последний номер, старые сообщения пропускаем
            foreach (var u in updates.EnumerateArray()) tgOffset = u.Long("update_id") + 1;
            pairCode = Random.Shared.Next(100000, 999999).ToString();
            botStatus.ForeColor = Color.DarkGreen;
            botStatus.Text = $"Бот @{me.Str("username")} найден. Откройте его в Telegram на своём телефоне, нажмите «Старт» и отправьте код:  {pairCode}";
            checkPair.Enabled = true;
        }
        catch (Exception e)
        {
            botStatus.ForeColor = Color.DarkRed;
            botStatus.Text = "Не получилось: " + e.Message + ". Проверьте токен и интернет.";
        }
        checkBot.Enabled = true;
    }

    async Task CheckPair()
    {
        checkPair.Enabled = false;
        try
        {
            var tg = new Tg(token.Text);
            var updates = await tg.GetUpdates(tgOffset, 0);
            long found = 0;
            foreach (var u in updates.EnumerateArray())
            {
                tgOffset = u.Long("update_id") + 1;
                var text = u.Str("message", "text") ?? "";
                if (text.Contains(pairCode)) found = u.Long("message", "chat", "id");
            }
            if (found == 0)
            {
                botStatus.ForeColor = Color.DarkRed;
                botStatus.Text = $"Код {pairCode} пока не пришёл. Отправьте его боту и нажмите кнопку ещё раз.";
            }
            else
            {
                if (!cfg.ParentChatIds.Contains(found)) cfg.ParentChatIds.Add(found);
                cfg.BotToken = token.Text.Trim();
                await tg.Send(found, "✅ Kids Time Control подключён! Сюда будут приходить запросы ребёнка. Не забудьте нажать «Установить» на компьютере.", Tg.ParentKeyboard);
                botStatus.ForeColor = Color.DarkGreen;
                botStatus.Text = "Готово! Телефон подключён. Можно подключить ещё одного родителя: нажмите «Подключить» снова.";
                UpdateParents();
                await tg.GetUpdates(tgOffset, 0); // подтверждаем полученные сообщения
            }
        }
        catch (Exception e)
        {
            botStatus.ForeColor = Color.DarkRed;
            botStatus.Text = "Ошибка: " + e.Message;
        }
        checkPair.Enabled = true;
    }

    void Save()
    {
        var s = Schedule.Parse(schedule.Text, out var err);
        if (s == null) { MessageBox.Show(this, "Ошибка в расписании: " + err, App.Title); return; }

        bool needPin = !editing || string.IsNullOrEmpty(cfg.PinHash) || pin1.Text.Length > 0;
        if (needPin)
        {
            if (pin1.Text.Length < 4 || !pin1.Text.All(char.IsDigit)) { MessageBox.Show(this, "PIN: минимум 4 цифры.", App.Title); return; }
            if (pin1.Text != pin2.Text) { MessageBox.Show(this, "PIN-коды не совпадают.", App.Title); return; }
            (cfg.PinHash, cfg.PinSalt) = Pin.Make(pin1.Text);
        }

        var checkedUsers = CheckedUsers();
        if (checkedUsers.Count == 0) { MessageBox.Show(this, "Отметьте хотя бы одну учётную запись, которую нужно блокировать.", App.Title); return; }

        if (!string.Equals(token.Text.Trim(), cfg.BotToken, StringComparison.Ordinal))
        {
            if (token.Text.Trim().Length > 0 && cfg.ParentChatIds.Count == 0)
            { MessageBox.Show(this, "Нажмите «Подключить» и отправьте код боту, чтобы подключить телефон.", App.Title); return; }
            if (token.Text.Trim().Length == 0) cfg.ParentChatIds.Clear();
            cfg.BotToken = token.Text.Trim();
        }
        if (cfg.BotToken.Length > 0 && cfg.ParentChatIds.Count == 0)
        {
            if (MessageBox.Show(this, "Telegram-бот не подключён к телефону. Продолжить без него?", App.Title, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            cfg.BotToken = "";
        }

        cfg.Schedule = schedule.Text.Trim();
        cfg.ChildUsers = checkedUsers;
        TimeZoneInfo.ClearCachedData();
        cfg.TimeZoneId = TimeZoneInfo.Local.Id;

        try
        {
            UseWaitCursor = true;
            Installer.Install(cfg, tgOffset);
            UseWaitCursor = false;
            MessageBox.Show(this,
                "Готово! Kids Time Control установлен.\n\n" +
                "Блокировка начнёт работать, когда ребёнок войдёт в Windows (или в течение минуты, если он уже вошёл).\n\n" +
                "Чтобы поменять настройки или удалить программу, снова запустите эту программу под своей учётной записью.",
                App.Title);
            Close();
        }
        catch (Exception e)
        {
            UseWaitCursor = false;
            Log.Write("install: " + e);
            MessageBox.Show(this, "Ошибка установки: " + e.Message, App.Title);
        }
    }

    void Remove()
    {
        if (MessageBox.Show(this, "Удалить Kids Time Control с этого компьютера?", App.Title, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        try
        {
            Installer.Uninstall();
            MessageBox.Show(this, "Kids Time Control удалён.", App.Title);
            Close();
        }
        catch (Exception e) { MessageBox.Show(this, "Ошибка: " + e.Message, App.Title); }
    }
}
