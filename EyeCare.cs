using System.Runtime.InteropServices;
using System.Text.Json;

namespace SafeKids;

/// Тёплый свет: вечером экраны программы становятся тёмными и тёплыми, а весь экран Windows — чуть желтее.
/// Ребёнок может переключить свет кнопкой; его выбор действует до ближайшей смены «день/вечер».
public class EyeCare
{
    const int Morning = 7 * 60;
    bool? manual;
    bool lastAuto;
    bool applied;
    DateTime lastApply = DateTime.MinValue;

    public bool Evening { get; private set; }

    static bool IsEvening(AgentStatus s)
    {
        if (s == null || !s.NightLight) return false;
        int m = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
        return m >= s.NightFromMinutes || m < Morning;
    }

    public void Toggle() { manual = !Evening; Evening = manual.Value; Apply(); }

    /// Раз в секунду.
    public void Tick(AgentStatus s)
    {
        bool auto = IsEvening(s);
        if (auto != lastAuto) { lastAuto = auto; manual = null; }
        bool now = manual ?? auto, changed = now != Evening;
        Evening = now;
        // Игры и смена режима монитора сбрасывают настройку цвета, поэтому изредка повторяем.
        if (changed || (Evening && (DateTime.UtcNow - lastApply).TotalSeconds > 30)) Apply();
    }

    void Apply()
    {
        lastApply = DateTime.UtcNow;
        if (!Evening && !applied) return;
        Gamma.Set(Evening);
        applied = Evening;
    }

    /// Вернуть обычные цвета: при выходе и когда за компьютер садится другой пользователь.
    public void Off() { if (applied) Gamma.Set(false); applied = false; lastApply = DateTime.MinValue; }

    static class Gamma
    {
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateDCW(string driver, string device, string output, IntPtr mode);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool SetDeviceGammaRamp(IntPtr dc, [In] ushort[] ramp);

        public static void Set(bool warm)
        {
            var k = warm ? new[] { 1.0, 0.87, 0.70 } : new[] { 1.0, 1.0, 1.0 };
            var ramp = new ushort[768];
            for (int c = 0; c < 3; c++)
                for (int i = 0; i < 256; i++) ramp[c * 256 + i] = (ushort)Math.Min(65535, i * 257 * k[c]);
            foreach (var s in Screen.AllScreens)
            {
                var dc = CreateDCW(null, s.DeviceName, null, IntPtr.Zero);
                if (dc == IntPtr.Zero) continue;
                if (!SetDeviceGammaRamp(dc, ramp) && !failed) { failed = true; Log.Write("warm light is not supported on " + s.DeviceName); }
                DeleteDC(dc);
            }
        }

        static bool failed;
    }
}

/// Настройки экрана чтения (размер букв, подходящее распознавание речи). Лежат в его профиле.
public static class ChildPrefs
{
    public class Data { public float ReadSize { get; set; } = 32; /* когда TinyASR не успевал за речью */ public DateTime TinySlowUtc { get; set; } }

    static readonly object L = new();

    static string FilePath => Path.Combine(Path.GetDirectoryName(Log.LocalLog)!, "ui.json");

    public static Data Load()
    {
        try
        {
            var d = File.Exists(FilePath) ? JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)) : null;
            return d != null && d.ReadSize is >= 20 and <= 46 ? d : new Data();
        }
        catch { return new Data(); }
    }

    public static void Change(Action<Data> set)
    {
        lock (L) { var d = Load(); set(d); Save(d); }
    }

    static void Save(Data d)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(d)); }
        catch (Exception e) { Log.Write("prefs: " + e.Message); }
    }
}
