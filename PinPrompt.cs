namespace SafeKids;

/// Окно ввода PIN родителя перед открытием настроек или удалением.
public class PinPrompt : Form
{
    readonly TextBox pin = new();
    readonly Label error = new();
    readonly AppConfig cfg;
    int failures;

    PinPrompt(AppConfig cfg, string action)
    {
        this.cfg = cfg;
        Text = App.Title;
        Font = new Font("Segoe UI", 10);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(380, 200);
        TopMost = true;

        var l = new Label { Text = $"Чтобы {action}, введите PIN родителя:", AutoSize = false };
        l.SetBounds(20, 16, 340, 24);
        Controls.Add(l);
        pin.SetBounds(20, 46, 200, 30);
        pin.UseSystemPasswordChar = true;
        pin.MaxLength = 12;
        Controls.Add(pin);
        var ok = new Button { Text = "OK" };
        ok.SetBounds(232, 45, 128, 32);
        ok.Click += (_, _) => Submit();
        Controls.Add(ok);
        AcceptButton = ok;
        error.AutoSize = false; error.ForeColor = Color.DarkRed;
        error.SetBounds(20, 84, 340, 24);
        Controls.Add(error);
        var hint = new Label { Text = "Забыли PIN? Задайте новый в Telegram-боте командой /pin 1234.", AutoSize = false, ForeColor = Color.DimGray };
        hint.SetBounds(20, 116, 340, 44);
        Controls.Add(hint);
    }

    void Submit()
    {
        if (Pin.Check(cfg, pin.Text)) { DialogResult = DialogResult.OK; Close(); return; }
        failures++;
        pin.Text = "";
        Log.Write("settings: wrong pin");
        if (failures >= 3)
        {
            Notify(cfg, $"⚠️ На компьютере 3 раза ввели неверный PIN при попытке открыть настройки Kids Time Control (учётная запись {Environment.UserName}).");
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }
        error.Text = "Неверный PIN.";
    }

    /// true, если PIN введён верно (или PIN ещё не задан — первая установка).
    public static bool Ask(string action)
    {
        if (!Installer.IsInstalled) return true;
        var cfg = Store.Load<AppConfig>(Paths.ConfigFile);
        if (string.IsNullOrEmpty(cfg.PinHash)) return true;
        using var f = new PinPrompt(cfg, action);
        if (f.ShowDialog() != DialogResult.OK) return false;
        Log.Write("settings opened with pin");
        Notify(cfg, $"⚙️ Открыты настройки Kids Time Control (учётная запись {Environment.UserName}). Если это были не вы — смените PIN командой /pin.");
        return true;
    }

    static void Notify(AppConfig cfg, string text)
    {
        if (string.IsNullOrWhiteSpace(cfg.BotToken)) return;
        var tg = new Tg(cfg.BotToken);
        foreach (var chat in cfg.ParentChatIds)
        {
            try { tg.Send(chat, text).Wait(TimeSpan.FromSeconds(10)); }
            catch (Exception e) { Log.Write("notify: " + e.Message); }
        }
    }
}
