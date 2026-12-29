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
            NativeLibrary.SetDllImportResolver(typeof(global::Vosk.Model).Assembly,
                (name, _, _) => name.StartsWith("libvosk", StringComparison.OrdinalIgnoreCase) ? handle : IntPtr.Zero);
            global::Vosk.Vosk.SetLogLevel(-1);
        }
    }
}

/// TinyASR — основное распознавание речи (Apache 2.0, github.com/dkaraush/tinyasr): точнее Vosk и слышит слова,
/// которых нет в словаре. Сама библиотека (исходник обёртки — native/tinyasr) лежит внутри exe,
/// модель служба скачивает и проверяет по SHA-256.
public static class TinyNative
{
    const string Source = "https://raw.githubusercontent.com/dkaraush/tinyasr/c2e03f26442ab2e4b9e14c3919a85eede2f86d84/models/";
    /// Имя файла, его SHA-256 после распаковки и размер.
    static readonly (string name, string sha, long size)[] Models =
    {
        ("en-ru-uk.tzf", "78ab8bfdf294829dcc804ec9403283bb9ce4e69483ea59812c49ea5934b7ee69", 38257705),
        ("silero_vad.onnx", "f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31", 2204103),
    };
    const string Dll = "ktc_asr.dll";
    static string At(string name) => Path.Combine(ReadingPaths.TinyDir, name);

    public static bool Ready => File.Exists(At(Dll)) && Models.All(m => new FileInfo(At(m.name)) is { Exists: true } f && f.Length == m.size);

    /// Служба: положить библиотеку из exe и скачать модель (~35 МБ).
    public static async Task Download()
    {
        Directory.CreateDirectory(ReadingPaths.TinyDir);
        using (var res = typeof(TinyNative).Assembly.GetManifestResourceStream("tinyasr.dll") ?? throw new Exception("нет библиотеки TinyASR"))
        {
            var ms = new MemoryStream();
            res.CopyTo(ms);
            var dll = ms.ToArray();
            if (!File.Exists(At(Dll)) || !File.ReadAllBytes(At(Dll)).AsSpan().SequenceEqual(dll)) Put(Dll, dll);
        }
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        foreach (var (name, sha, size) in Models)
        {
            if (new FileInfo(At(name)) is { Exists: true } f && f.Length == size) continue;
            var packed = await http.GetByteArrayAsync(Source + name + ".gz");
            var ms = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress)) gz.CopyTo(ms);
            var data = ms.ToArray();
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant() != sha) throw new Exception(name + " не прошёл проверку");
            Put(name, data);
        }
    }

    static void Put(string name, byte[] data)
    {
        using (var fs = new FileStream(At(name) + ".tmp", FileMode.Create, FileAccess.Write)) { fs.Write(data); fs.Flush(true); }
        File.Move(At(name) + ".tmp", At(name), true);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr LoadFn([MarshalAs(UnmanagedType.LPUTF8Str)] string asr, [MarshalAs(UnmanagedType.LPUTF8Str)] string vad, uint threads);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PushFn(IntPtr asr, byte[] pcm, UIntPtr samples);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int StepFn(IntPtr asr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr WordsFn(IntPtr asr);

    static readonly object L = new();
    static IntPtr asr;
    static PushFn push;
    static StepFn reset, finish;
    static WordsFn words;

    /// Программа ребёнка: загрузить библиотеку и модель (один раз, дальше остаётся в памяти).
    public static void Load()
    {
        lock (L)
        {
            if (asr != IntPtr.Zero) return;
            var lib = NativeLibrary.Load(At(Dll));
            T Get<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, name));
            push = Get<PushFn>("ktc_push");
            reset = Get<StepFn>("ktc_reset");
            finish = Get<StepFn>("ktc_finish");
            words = Get<WordsFn>("ktc_words");
            var h = Get<LoadFn>("ktc_load")(At(Models[0].name), At(Models[1].name), (uint)Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
            if (h == IntPtr.Zero) throw new Exception("модель TinyASR не загрузилась");
            asr = h;
        }
    }

    static int Checked(int code) => code >= 0 ? code : throw new Exception("ошибка TinyASR");
    public static void Reset() { lock (L) Checked(reset(asr)); }
    public static bool Push(byte[] pcm, int bytes) { lock (L) return Checked(push(asr, pcm, (UIntPtr)(bytes / 2))) > 0; }
    public static void Finish() { lock (L) Checked(finish(asr)); }

    /// Слова с начала страницы; final = false — распознавание ещё может их поправить.
    public static List<(RecWord word, bool final)> Words()
    {
        string text;
        lock (L) text = Marshal.PtrToStringUTF8(words(asr)) ?? "";
        var res = new List<(RecWord, bool)>();
        foreach (var line in text.Split('\n'))
        {
            var p = line.Split('\t');
            if (p.Length != 4) continue;
            static double D(string s) => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
            res.Add((new RecWord { W = p[1].Trim(), S = D(p[2]), E = D(p[3]) }, p[0] == "f"));
        }
        return res;
    }
}

/// Распознаватель: получает звук (16 кГц, 16 бит, моно) и отдаёт слова с начала страницы.
interface IRecognizer : IDisposable
{
    /// changed — слова изменились; pause — ребёнок закончил фразу и замолчал.
    (bool changed, bool pause) Push(byte[] pcm, int bytes);
    List<RecWord> Finals { get; }
    string Partial { get; }
    void Reset();
    void Finish();
}

sealed class TinyRecognizer : IRecognizer
{
    /// Сколько секунд звука без новых слов считаем паузой.
    const double PauseAfter = 1.3;
    double quiet;
    bool talked;
    public List<RecWord> Finals { get; private set; } = new();
    public string Partial { get; private set; } = "";

    public TinyRecognizer() { TinyNative.Load(); Reset(); }

    public (bool, bool) Push(byte[] pcm, int bytes)
    {
        bool changed = TinyNative.Push(pcm, bytes) && Take();
        if (changed) { quiet = 0; talked = true; return (true, false); }
        quiet += bytes / 32000.0;
        if (!talked || quiet < PauseAfter) return (false, false);
        talked = false;
        return (false, true);
    }

    bool Take()
    {
        var all = TinyNative.Words();
        var finals = all.Where(w => w.final).Select(w => w.word).ToList();
        var partial = string.Join(' ', all.Where(w => !w.final).Select(w => w.word.W));
        if (partial == Partial && finals.Count == Finals.Count && finals.Zip(Finals).All(p => p.First.W == p.Second.W)) return false;
        (Finals, Partial) = (finals, partial);
        return true;
    }

    public void Finish() { TinyNative.Finish(); Take(); }
    public void Reset() { TinyNative.Reset(); Finals = new(); Partial = ""; quiet = 0; talked = false; }
    public void Dispose() { }
}

sealed class VoskRecognizer : IRecognizer
{
    static Vosk.Model model;
    Vosk.VoskRecognizer rec;
    double sinceCheck;
    public List<RecWord> Finals { get; private set; } = new();
    public string Partial { get; private set; } = "";

    public VoskRecognizer()
    {
        VoskNative.Load();
        model ??= new Vosk.Model(ReadingPaths.ModelDir);
        Reset();
    }

    public (bool, bool) Push(byte[] pcm, int bytes)
    {
        if (rec.AcceptWaveform(pcm, bytes)) { Add(rec.Result()); Partial = ""; return (true, true); }
        if ((sinceCheck += bytes / 32000.0) < 0.3) return (false, false);
        sinceCheck = 0;
        var before = Partial;
        try { using var doc = JsonDocument.Parse(rec.PartialResult()); Partial = doc.RootElement.Str("partial") ?? ""; } catch { }
        return (Partial != before, false);
    }

    void Add(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var arr)) return;
            foreach (var w in arr.EnumerateArray())
                Finals.Add(new RecWord { W = w.Str("word") ?? "", S = w.GetProperty("start").GetDouble(), E = w.GetProperty("end").GetDouble() });
        }
        catch (Exception ex) { Log.Write("vosk result: " + ex.Message); }
    }

    public void Finish() { Add(rec.FinalResult()); Partial = ""; }

    public void Reset()
    {
        rec?.Dispose();
        rec = new Vosk.VoskRecognizer(model, 16000f);
        rec.SetWords(true);
        Finals = new();
        Partial = "";
    }

    public void Dispose() { rec?.Dispose(); rec = null; }
}

/// Слушает микрофон и распознаёт речь. Звук складывается в очередь, распознаёт отдельный поток:
/// если компьютер задумался, слова не пропадают. События приходят в поток интерфейса.
public sealed class SpeechListener : IDisposable
{
    /// Если TinyASR отстаёт от речи сильнее, компьютер для него слаб: переходим на Vosk.
    const double MaxLagSeconds = 10;
    static readonly SemaphoreSlim LoadLock = new(1, 1);

    readonly SynchronizationContext ui;
    readonly System.Collections.Concurrent.BlockingCollection<Action> work = new();
    readonly Thread worker;
    WaveInEvent wave;
    IRecognizer rec;
    /// Слова, услышанные до перехода на другое распознавание, и сколько секунд звука было до него.
    List<RecWord> earlier = new();
    double heardSeconds, offset;
    long waitingBytes;
    /// Номер страницы: всё, что относится к прошлой, отбрасываем.
    volatile int page;
    volatile bool disposed;

    public string Engine => rec is TinyRecognizer ? "tiny" : "vosk";

    /// Распознанные слова (окончательные) и текущий незаконченный кусок.
    public event Action<List<RecWord>, string> Heard;
    /// Громкость 0..1 (чтобы ребёнок видел, что микрофон работает).
    public event Action<float> Level;
    /// Ребёнок закончил фразу и замолчал.
    public event Action Pause;

    SpeechListener(SynchronizationContext ui, IRecognizer rec)
    {
        this.ui = ui;
        this.rec = rec;
        worker = new Thread(Work) { IsBackground = true, Name = "speech" };
        worker.Start();
    }

    /// Загружает модель (несколько секунд при первом запуске) и включает микрофон.
    public static async Task<SpeechListener> Start(SynchronizationContext ui)
    {
        IRecognizer rec;
        await LoadLock.WaitAsync();
        try { rec = await Task.Run(Create); }
        finally { LoadLock.Release(); }
        if (WaveInEvent.DeviceCount == 0) { rec.Dispose(); throw new Exception("Микрофон не найден. Подключите микрофон."); }
        var l = new SpeechListener(ui, rec);
        try
        {
            l.wave = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 100 };
            l.wave.DataAvailable += l.OnData;
            l.wave.StartRecording();
        }
        catch { l.Dispose(); throw; }
        Log.Write("speech: " + l.Engine);
        return l;
    }

    static IRecognizer Create()
    {
        bool vosk = VoskNative.Ready && ReadingPaths.ModelReady;
        // Недавно не успевал за речью — неделю работаем на Vosk, потом пробуем снова.
        bool slow = vosk && (DateTime.UtcNow - ChildPrefs.Load().TinySlowUtc).TotalDays < 7;
        if (TinyNative.Ready && !slow)
            try { return new TinyRecognizer(); }
            catch (Exception e) when (vosk) { Log.Write("tinyasr: " + e.Message); }
        return new VoskRecognizer();
    }

    void Work()
    {
        foreach (var a in work.GetConsumingEnumerable())
        {
            if (disposed) break;
            try { a(); } catch (Exception e) { Log.Write("speech: " + e.Message); }
        }
        rec.Dispose();
    }

    void Do(Action a) { try { work.Add(a); } catch (InvalidOperationException) { } } // уже закрыли

    /// Новая страница: забыть всё услышанное.
    public void Restart()
    {
        page++;
        Do(() => { earlier = new(); heardSeconds = offset = 0; rec.Reset(); });
    }

    /// Дочитать то, что ещё в очереди, и вернуть все слова страницы. После этого нужен Restart.
    public Task<List<RecWord>> Finish()
    {
        var done = new TaskCompletionSource<List<RecWord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Do(() =>
        {
            try { rec.Finish(); } catch (Exception e) { Log.Write("speech finish: " + e.Message); }
            done.TrySetResult(All());
        });
        return done.Task;
    }

    List<RecWord> All() => earlier.Concat(rec.Finals.Select(w => new RecWord { W = w.W, S = w.S + offset, E = w.E + offset })).ToList();

    void OnData(object sender, WaveInEventArgs e)
    {
        if (disposed || e.BytesRecorded < 2) return;
        // громкость
        float peak = 0;
        for (int i = 0; i + 1 < e.BytesRecorded; i += 2) peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(e.Buffer, i) / 32768f));
        Post(() => Level?.Invoke(peak));
        Feed(e.Buffer.AsSpan(0, e.BytesRecorded).ToArray());
    }

    void Feed(byte[] data)
    {
        int at = page;
        Interlocked.Add(ref waitingBytes, data.Length);
        Do(() =>
        {
            double lag = Interlocked.Add(ref waitingBytes, -data.Length) / 32000.0;
            if (at != page) return;
            if (rec is TinyRecognizer && lag > MaxLagSeconds) Fallback($"отстаёт на {lag:0} с", slow: true);
            bool changed, pause;
            try { (changed, pause) = rec.Push(data, data.Length); }
            catch (Exception ex) when (rec is TinyRecognizer) { Fallback(ex.Message, slow: false); return; }
            finally { heardSeconds += data.Length / 32000.0; }
            if (!changed && !pause) return;
            var words = All();
            var part = rec.Partial;
            Post(() =>
            {
                if (at != page) return;
                if (changed) Heard?.Invoke(words, part);
                if (pause && at == page) Pause?.Invoke();
            });
        });
    }

    void Fallback(string why, bool slow)
    {
        if (!VoskNative.Ready || !ReadingPaths.ModelReady) return;
        Log.Write("tinyasr -> vosk: " + why);
        if (slow) ChildPrefs.Change(p => p.TinySlowUtc = DateTime.UtcNow);
        var vosk = new VoskRecognizer();
        try { rec.Finish(); } catch { }
        earlier = All();
        offset = heardSeconds;
        rec = vosk;
    }

    void Post(Action a) => ui.Post(_ => { if (!disposed) a(); }, null);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { wave?.StopRecording(); } catch { }
        wave?.Dispose();
        work.CompleteAdding();
    }

    /// Проверка на настоящем компьютере, без микрофона: запись (WAV 16 кГц, 16 бит, моно) распознают оба способа,
    /// потом она идёт через очередь со скоростью речи и, наконец, одним куском, как на слишком медленном компьютере.
    public static string Test(string wav)
    {
        var pcm = File.ReadAllBytes(wav).Skip(44).ToArray();
        var parts = pcm.Chunk(3200).ToList();
        var text = new System.Text.StringBuilder();
        static string Line(IEnumerable<RecWord> w) => string.Join(' ', w.Select(x => x.W));
        foreach (var make in new Func<IRecognizer>[] { () => new TinyRecognizer(), () => new VoskRecognizer() })
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                using var r = make();
                double load = clock.Elapsed.TotalSeconds;
                foreach (var p in parts) r.Push(p, p.Length);
                r.Finish();
                text.AppendLine($"{r.GetType().Name}: загрузка {load:0.0} с, {pcm.Length / 32000.0:0.0} с звука за {clock.Elapsed.TotalSeconds - load:0.0} с: {Line(r.Finals)}");
            }
            catch (Exception e) { text.AppendLine(e.ToString()); }
        try
        {
            using var l = new SpeechListener(new SynchronizationContext(), new TinyRecognizer());
            int heard = 0, pauses = 0;
            l.Heard += (_, _) => Interlocked.Increment(ref heard);
            l.Pause += () => Interlocked.Increment(ref pauses);
            foreach (var p in parts) { l.Feed(p); Thread.Sleep(100); }
            for (int i = 0; i < 20; i++) { l.Feed(new byte[3200]); Thread.Sleep(100); }
            text.AppendLine($"Очередь: {l.Engine}, событий {heard}, пауз {pauses}: {Line(l.Finish().Result)}");
            l.Restart();
            foreach (var p in parts.Concat(parts).Concat(parts).Concat(parts)) l.Feed(p);
            var words = l.Finish().Result;
            text.AppendLine($"Перегрузка: {l.Engine}, слов {words.Count}, конец {words.LastOrDefault()?.E:0} с");
        }
        catch (Exception e) { text.AppendLine(e.ToString()); }
        return text.ToString();
    }
}
