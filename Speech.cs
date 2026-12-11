using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.Wave;

namespace SafeKids;

/// Библиотеки Vosk (распознавание речи без интернета). Чтобы exe был легче, их нет внутри:
/// служба скачивает официальный архив Vosk (проверяя SHA-256) в папку public\vosk,
/// а программа ребёнка загружает их оттуда.
public static class VoskNative
{
    // Порядок важен: сначала зависимости, потом сама библиотека.
    static readonly string[] Files = { "libwinpthread-1.dll", "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libvosk.dll" };
    static IntPtr handle;
    static readonly object L = new();

    const string Url = "https://github.com/alphacep/vosk-api/releases/download/v0.3.38/vosk-win64-0.3.38.zip";
    const string Sha256 = "f012d76a5fd29053c682ddbf84794c20130a7a8ad471bce2424dc0649c65aa96";

    /// Служба: скачать библиотеки (~13 МБ), если их ещё нет. Архив проверяется по SHA-256.
    public static async Task Download()
    {
        if (Ready) return;
        Directory.CreateDirectory(ReadingPaths.VoskDir);
        byte[] data;
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
            data = await http.GetByteArrayAsync(Url);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
        if (hash != Sha256) throw new Exception("архив Vosk не прошёл проверку");
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(data));
        foreach (var f in Files)
        {
            var entry = zip.Entries.FirstOrDefault(e => e.Name == f) ?? throw new Exception("в архиве нет " + f);
            var target = Path.Combine(ReadingPaths.VoskDir, f);
            var tmp = target + ".tmp";
            System.IO.Compression.ZipFileExtensions.ExtractToFile(entry, tmp, true);
            File.Move(tmp, target, true);
        }
    }

    public static bool Ready => Files.All(f => File.Exists(Path.Combine(ReadingPaths.VoskDir, f)));

    /// Программа ребёнка: загрузить библиотеки до первого обращения к Vosk.
    public static void Load()
    {
        lock (L)
        {
            if (handle != IntPtr.Zero) return;
            foreach (var f in Files) handle = NativeLibrary.Load(Path.Combine(ReadingPaths.VoskDir, f));
            NativeLibrary.SetDllImportResolver(typeof(Vosk.Model).Assembly,
                (name, _, _) => name.StartsWith("libvosk", StringComparison.OrdinalIgnoreCase) ? handle : IntPtr.Zero);
            Vosk.Vosk.SetLogLevel(-1);
        }
    }
}

/// Слушает микрофон и распознаёт речь. События приходят в поток интерфейса.
public sealed class SpeechListener : IDisposable
{
    static Vosk.Model model;
    static readonly object ModelLock = new();

    readonly SynchronizationContext ui;
    readonly object recLock = new();
    Vosk.VoskRecognizer rec;
    WaveInEvent wave;
    readonly List<RecWord> finals = new();
    string partial = "";
    DateTime lastPartial = DateTime.MinValue;
    bool disposed;

    /// Распознанные слова (окончательные) и текущий незаконченный кусок.
    public event Action<List<RecWord>, string> Heard;
    /// Громкость 0..1 (чтобы ребёнок видел, что микрофон работает).
    public event Action<float> Level;
    /// Окончательный кусок фразы распознан (после паузы).
    public event Action Pause;

    SpeechListener(SynchronizationContext ui) { this.ui = ui; }

    /// Загружает модель (несколько секунд при первом запуске) и включает микрофон.
    public static async Task<SpeechListener> Start(SynchronizationContext ui)
    {
        await Task.Run(() =>
        {
            lock (ModelLock)
            {
                if (model != null) return;
                VoskNative.Load();
                model = new Vosk.Model(ReadingPaths.ModelDir);
            }
        });
        if (WaveInEvent.DeviceCount == 0) throw new Exception("Микрофон не найден. Подключите микрофон.");
        var l = new SpeechListener(ui);
        l.rec = NewRecognizer();
        l.wave = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 100 };
        l.wave.DataAvailable += l.OnData;
        l.wave.StartRecording();
        return l;
    }

    static Vosk.VoskRecognizer NewRecognizer()
    {
        var r = new Vosk.VoskRecognizer(model, 16000f);
        r.SetWords(true);
        return r;
    }

    /// Новая страница: забыть всё услышанное.
    public void Restart()
    {
        lock (recLock)
        {
            rec?.Dispose();
            rec = NewRecognizer();
            finals.Clear();
            partial = "";
        }
    }

    /// Дочитать то, что ещё в буфере, и вернуть все слова страницы.
    public List<RecWord> Finish()
    {
        lock (recLock)
        {
            if (rec != null) AddResult(rec.FinalResult());
            partial = "";
            return finals.ToList();
        }
    }

    void OnData(object sender, WaveInEventArgs e)
    {
        if (disposed) return;
        // громкость
        float peak = 0;
        for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
        {
            float v = Math.Abs(BitConverter.ToInt16(e.Buffer, i) / 32768f);
            if (v > peak) peak = v;
        }
        Post(() => Level?.Invoke(peak));

        bool final;
        List<RecWord> words;
        string part;
        lock (recLock)
        {
            if (rec == null) return;
            final = rec.AcceptWaveform(e.Buffer, e.BytesRecorded);
            if (final) { AddResult(rec.Result()); partial = ""; }
            else if ((DateTime.UtcNow - lastPartial).TotalMilliseconds > 300)
            {
                lastPartial = DateTime.UtcNow;
                try { partial = JsonDocument.Parse(rec.PartialResult()).RootElement.Str("partial") ?? ""; } catch { }
            }
            else return;
            words = finals.ToList();
            part = partial;
        }
        Post(() =>
        {
            Heard?.Invoke(words, part);
            if (final) Pause?.Invoke();
        });
    }

    void AddResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var arr)) return;
            foreach (var w in arr.EnumerateArray())
                finals.Add(new RecWord { W = w.Str("word") ?? "", S = w.GetProperty("start").GetDouble(), E = w.GetProperty("end").GetDouble() });
        }
        catch (Exception ex) { Log.Write("vosk result: " + ex.Message); }
    }

    void Post(Action a) => ui.Post(_ => { if (!disposed) a(); }, null);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { wave?.StopRecording(); } catch { }
        wave?.Dispose();
        lock (recLock) { rec?.Dispose(); rec = null; }
    }
}
