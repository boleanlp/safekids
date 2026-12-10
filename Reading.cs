using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace SafeKids;

/// Чтение вслух: общие части для службы и программы ребёнка.
/// Книга делится на страницы одинаково в обоих местах, поэтому служба может сама проверить,
/// что распознанные слова действительно совпадают с текстом страницы.

public class BookInfo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public int Pages { get; set; }
    public int Words { get; set; }
    /// Следующая непрочитанная страница (заполняет служба в статусе).
    public int Next { get; set; }
}

/// Что программа ребёнка знает о чтении (часть статуса, только чтение).
public class ReadingStatus
{
    public bool Enabled { get; set; }
    /// Можно ли сейчас читать и получать минуты.
    public bool Allowed { get; set; }
    /// Почему нельзя (или что происходит, например «скачиваю модель»).
    public string Note { get; set; } = "";
    public bool ModelReady { get; set; }
    public int TodayMinutes { get; set; }
    public int CapMinutes { get; set; }
    public int WordsPerUnit { get; set; }
    public int MinutesPerUnit { get; set; }
    public int Bank { get; set; }
    public int MatchPercent { get; set; }
    /// Копилка: заработанные минуты, которые ребёнок тратит, когда захочет.
    public int SavedMinutes { get; set; }
    public bool CanSpend { get; set; }
    public string SpendNote { get; set; } = "";
    public List<BookInfo> Books { get; set; } = new();
}

/// Распознанное слово с временем (секунды от начала записи).
public class RecWord
{
    public string W { get; set; } = "";
    public double S { get; set; }
    public double E { get; set; }
}

public static class ReadingPaths
{
    public static string BooksDir => Path.Combine(Paths.PublicDir, "books");
    public static string BooksIndex => Path.Combine(BooksDir, "index.json");
    public static string BookFile(string id) => Path.Combine(BooksDir, id + ".txt");
    public static string ModelsDir => Path.Combine(Paths.PublicDir, "models");
    public const string ModelName = "vosk-model-small-ru-0.22";
    public const string ModelUrl = "https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip";
    public static string ModelDir => Path.Combine(ModelsDir, ModelName);
    public static bool ModelReady => File.Exists(Path.Combine(ModelDir, "am", "final.mdl")) && File.Exists(Path.Combine(ModelDir, "ready"));
    /// Библиотеки распознавания речи (служба распаковывает их из exe; ребёнок может только читать).
    public static string VoskDir => Path.Combine(Paths.PublicDir, "vosk");
}

/// Слова текста: только буквы, нижний регистр, ё = е. Числа не считаются (их читают по-разному).
public static class Words
{
    static readonly Regex WordRx = new(@"\p{L}+", RegexOptions.Compiled);

    public static string Norm(string w) => w.ToLowerInvariant().Replace('ё', 'е');

    public static List<string> Of(string text) => WordRx.Matches(text).Select(m => Norm(m.Value)).ToList();

    /// Слова с позициями в тексте (для подсветки).
    public static List<(string word, int start, int length)> WithPos(string text) =>
        WordRx.Matches(text).Select(m => (Norm(m.Value), m.Index, m.Length)).ToList();

    /// Похожи ли слова с учётом ошибок распознавания (окончания, одна буква).
    public static bool Like(string a, string b)
    {
        if (a == b) return true;
        int min = Math.Min(a.Length, b.Length);
        if (min <= 2) return false;
        int prefix = 0;
        while (prefix < min && a[prefix] == b[prefix]) prefix++;
        if (min >= 4 && prefix >= min - 2 && Math.Abs(a.Length - b.Length) <= 3) return true; // разные окончания
        if (min >= 5 && Lev(a, b, 1) <= 1) return true;
        return false;
    }

    static int Lev(string a, string b, int max)
    {
        if (Math.Abs(a.Length - b.Length) > max) return max + 1;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            int best = cur[0];
            for (int j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                best = Math.Min(best, cur[j]);
            }
            if (best > max) return max + 1;
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// Какие слова страницы прочитаны: выравнивание по порядку (наибольшая общая подпоследовательность).
    /// Пропуски, повторы и посторонние слова не мешают, но и не засчитываются.
    public static bool[] Match(IReadOnlyList<string> page, IReadOnlyList<string> heard)
    {
        int n = page.Count, m = heard.Count;
        var res = new bool[n];
        if (n == 0 || m == 0) return res;
        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                dp[i, j] = Like(page[i], heard[j]) ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (Like(page[x], heard[y]) && dp[x, y] == dp[x + 1, y + 1] + 1) { res[x] = true; x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) x++;
            else y++;
        }
        return res;
    }
}

public class Book
{
    public string Id = "";
    public string Text = "";
    public List<string> Pages = new();

    const int MinWords = 70, TargetWords = 100, MaxWords = 140;

    public static Book Load(string id)
    {
        var text = File.ReadAllText(ReadingPaths.BookFile(id), Encoding.UTF8);
        return new Book { Id = id, Text = text, Pages = Paginate(text) };
    }

    /// Делит текст на страницы примерно по 100 слов, по границам предложений.
    public static List<string> Paginate(string text)
    {
        var pages = new List<string>();
        var cur = new StringBuilder();
        int curWords = 0;

        void Flush()
        {
            var p = cur.ToString().Trim();
            if (p.Length > 0 && Words.Of(p).Count > 0) pages.Add(p);
            cur.Clear();
            curWords = 0;
        }

        foreach (var para in text.Split('\n').Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            bool newPara = true;
            foreach (var sentence in Sentences(para))
            {
                int w = Words.Of(sentence).Count;
                if (curWords >= MinWords && curWords + w > MaxWords) Flush();
                if (curWords > 0) cur.Append(newPara ? "\n" : " ");
                cur.Append(sentence);
                curWords += w;
                newPara = false;
                if (curWords >= TargetWords) Flush();
            }
        }
        Flush();
        return pages;
    }

    /// Предложения абзаца; очень длинные режутся по словам.
    static IEnumerable<string> Sentences(string para)
    {
        foreach (var s in Regex.Split(para, @"(?<=[.!?…]+[»""”)]*)\s+"))
        {
            if (s.Length == 0) continue;
            var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (Words.Of(s).Count <= MaxWords) { yield return s; continue; }
            for (int i = 0; i < parts.Length; i += TargetWords)
                yield return string.Join(' ', parts.Skip(i).Take(TargetWords));
        }
    }
}

/// Импорт книги из файла, присланного родителем в Telegram: .txt, .fb2, .epub.
public static class BookImport
{
    public static readonly string[] Extensions = { ".txt", ".fb2", ".epub" };

    static BookImport() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static (string title, string text) Parse(string fileName, byte[] data)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var title = Path.GetFileNameWithoutExtension(fileName);
        string text;
        switch (ext)
        {
            case ".txt": text = DecodeText(data); break;
            case ".fb2": (title, text) = Fb2(data, title); break;
            case ".epub": (title, text) = Epub(data, title); break;
            default: throw new Exception("Подходят файлы .txt, .fb2 или .epub");
        }
        text = Clean(text);
        if (Words.Of(text).Count < 50) throw new Exception("В файле почти нет текста");
        return (string.IsNullOrWhiteSpace(title) ? "Без названия" : title.Trim(), text);
    }

    public static string MakeId(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();

    static string DecodeText(byte[] data)
    {
        try { return new UTF8Encoding(false, true).GetString(data).TrimStart('﻿'); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1251).GetString(data); }
    }

    static string Clean(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => Regex.Replace(l, @"[ \t ]+", " ").Trim())
            .Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }

    static (string, string) Fb2(byte[] data, string title)
    {
        var doc = new XmlDocument { XmlResolver = null };
        using (var r = XmlReader.Create(new MemoryStream(data), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }))
            doc.Load(r);
        var t = doc.SelectSingleNode("//*[local-name()='title-info']/*[local-name()='book-title']")?.InnerText;
        var sb = new StringBuilder();
        foreach (XmlNode body in doc.SelectNodes("//*[local-name()='body']")!)
        {
            if (body.Attributes?["name"]?.Value == "notes") continue;
            foreach (XmlNode p in body.SelectNodes(".//*[local-name()='p' or local-name()='v' or local-name()='subtitle']")!)
                sb.Append(p.InnerText).Append('\n');
        }
        return (string.IsNullOrWhiteSpace(t) ? title : t, sb.ToString());
    }

    static (string, string) Epub(byte[] data, string title)
    {
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        string Read(string name)
        {
            var e = zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(x => x.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (e == null) return null;
            using var sr = new StreamReader(e.Open(), Encoding.UTF8);
            return sr.ReadToEnd();
        }
        var container = Read("META-INF/container.xml") ?? throw new Exception("Не похоже на epub");
        var opfPath = Regex.Match(container, @"full-path=""([^""]+)""").Groups[1].Value;
        var opf = Read(opfPath) ?? throw new Exception("Не похоже на epub");
        var baseDir = opfPath.Contains('/') ? opfPath[..(opfPath.LastIndexOf('/') + 1)] : "";
        var t = Regex.Match(opf, @"<dc:title[^>]*>(.*?)</dc:title>", RegexOptions.Singleline).Groups[1].Value;
        var manifest = Regex.Matches(opf, @"<item\b[^>]*>").Select(m => m.Value)
            .Select(i => (id: Attr(i, "id"), href: Attr(i, "href")))
            .Where(i => i.id != null && i.href != null)
            .GroupBy(i => i.id).ToDictionary(g => g.Key, g => g.First().href);
        var sb = new StringBuilder();
        foreach (Match m in Regex.Matches(opf, @"<itemref\b[^>]*idref=""([^""]+)"""))
        {
            if (!manifest.TryGetValue(m.Groups[1].Value, out var href)) continue;
            var html = Read(baseDir + Uri.UnescapeDataString(href));
            if (html == null) continue;
            html = Regex.Replace(html, @"<(script|style|head)\b.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</(p|div|h\d|li|br)\s*>|<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<[^>]+>", "");
            sb.Append(WebUtility.HtmlDecode(html)).Append('\n');
        }
        return (string.IsNullOrWhiteSpace(t) ? title : WebUtility.HtmlDecode(t), sb.ToString());
    }

    static string Attr(string tag, string name)
    {
        var m = Regex.Match(tag, $@"\b{name}=""([^""]*)""");
        return m.Success ? m.Groups[1].Value : null;
    }
}

public static class BookStore
{
    public static List<BookInfo> List()
    {
        try
        {
            if (File.Exists(ReadingPaths.BooksIndex))
                return JsonSerializer.Deserialize<List<BookInfo>>(File.ReadAllText(ReadingPaths.BooksIndex)) ?? new();
        }
        catch (Exception e) { Log.Write("books index: " + e.Message); }
        return new();
    }

    public static void Save(List<BookInfo> books) => Store.Save(ReadingPaths.BooksIndex, books);
}
