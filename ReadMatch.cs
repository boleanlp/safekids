using System.Text.RegularExpressions;

namespace SafeKids;

/// Сопоставляет услышанное со страницей. В отличие от простого поиска «по порядку» (Words.Match):
///  - место чтения движется плавно: дальний прыжок нужен, только если несколько слов подряд совпали там;
///  - повторы складываются: можно вернуться и прочитать пропущенное слово или всю страницу ещё раз;
///  - имена, которые распознавание пишет как попало, засчитываются, если прочитаны слова вокруг.
public static class ReadMatch
{
    /// Цена пропущенного слова страницы, цена дальнего прыжка, сколько слов подряд можно пропустить.
    const double Skip = 0.25, Jump = 2.5;
    const int MaxSkip = 8;
    /// На сколько слов назад ищем повторённое слово.
    const int Near = 30;

    public class Result
    {
        /// Какие слова страницы засчитаны.
        public bool[] Read = Array.Empty<bool>();
        /// Слово, до которого дошёл ребёнок (сюда прокручивается страница); -1 — ещё не начал.
        public int Place = -1;
        /// Сколько слов нужно прочитать (без имён) и сколько из них прочитано.
        public int Need, Got;
        public int Percent => Need == 0 ? 0 : 100 * Got / Need;
        public int Count => Read.Count(v => v);
    }

    public static Result Find(IReadOnlyList<string> page, IReadOnlyList<string> heard, IReadOnlySet<string> names = null)
    {
        int n = page.Count, m = heard.Count;
        var read = new bool[n];
        var res = new Result { Read = read };
        if (n > 0 && m > 0)
        {
            var like = LikeTable(page, heard);
            var where = Path(like, n, m, read, out res.Place);
            Repeats(page, heard, like, where, read);
        }
        for (int i = 0; i < n; i++)
        {
            if (names != null && names.Contains(page[i])) continue;
            res.Need++;
            if (read[i]) res.Got++;
        }
        if (res.Need == 0) { res.Need = n; res.Got = read.Count(v => v); } // страница из одних имён
        else if (names != null) Names(page, names, read);
        return res;
    }

    static bool[][] LikeTable(IReadOnlyList<string> page, IReadOnlyList<string> heard)
    {
        var rows = new Dictionary<string, bool[]>();
        var table = new bool[heard.Count][];
        for (int t = 0; t < heard.Count; t++)
        {
            if (!rows.TryGetValue(heard[t], out var row))
            {
                row = new bool[page.Count];
                for (int q = 0; q < row.Length; q++) row[q] = Words.Like(page[q], heard[t]);
                rows[heard[t]] = row;
            }
            table[t] = row;
        }
        return table;
    }

    /// Самый правдоподобный путь чтения по странице. Возвращает для каждого услышанного слова его место (-1 — нигде).
    static int[] Path(bool[][] like, int n, int m, bool[] read, out int place)
    {
        const double None = -1e9;
        var score = new double[n];
        Array.Fill(score, None);
        var from = new int[m][]; // откуда пришли; -2 — слово t сюда не легло
        int best = -1;
        for (int t = 0; t < m; t++)
        {
            var next = (double[])score.Clone();
            var back = new int[n];
            Array.Fill(back, -2);
            for (int q = 0; q < n; q++)
            {
                if (!like[t][q]) continue;
                // Начали отсюда: в начале страницы — свободно, иначе это прыжок.
                double top = q <= MaxSkip ? 1 - Skip * q : None;
                if (1 - Jump > top) top = 1 - Jump;
                int src = -1;
                for (int k = 1; k <= MaxSkip + 1 && q - k >= 0; k++)
                {
                    double s = score[q - k] + 1 - Skip * (k - 1);
                    if (s > top) { top = s; src = q - k; }
                }
                if (best >= 0 && score[best] + 1 - Jump > top) { top = score[best] + 1 - Jump; src = best; }
                if (top > next[q]) { next[q] = top; back[q] = src; }
            }
            from[t] = back;
            score = next;
            best = 0;
            for (int q = 1; q < n; q++) if (score[q] > score[best]) best = q;
        }
        var where = new int[m];
        Array.Fill(where, -1);
        place = -1;
        if (score[best] <= 0) return where;
        place = best;
        int cur = best;
        for (int t = m - 1; t >= 0 && cur >= 0; t--)
        {
            if (from[t][cur] == -2) continue;
            read[cur] = true;
            where[t] = cur;
            cur = from[t][cur];
        }
        return where;
    }

    /// Ребёнок вернулся и повторил пропущенное слово: закрываем пропуск недалеко позади. Место чтения не меняется.
    /// Короткие слова («я», «от») — только вместе с соседним длинным.
    static void Repeats(IReadOnlyList<string> page, IReadOnlyList<string> heard, bool[][] like, int[] where, bool[] read)
    {
        int cur = -1, prev = -9;
        for (int t = 0; t < heard.Count; t++)
        {
            var h = heard[t];
            int hit = -9;
            if (where[t] >= 0)
            {
                cur = where[t];
                prev = -9;
                // Легло лишь приблизительно, а точно такое слово пропущено позади.
                if (page[cur] == h || h.Length < 4) continue;
                hit = Back(cur - 1, q => page[q] == h && !read[q]);
            }
            else
            {
                if (prev >= 0 && prev + 1 <= cur && like[t][prev + 1]) hit = prev + 1;
                else if (h.Length >= 4)
                {
                    hit = Back(cur, q => page[q] == h && !read[q]);
                    if (hit < 0) hit = Back(cur, q => like[t][q] && !read[q]);
                }
            }
            if (hit >= 0)
            {
                read[hit] = true;
                for (int k = 1; t - k >= 0 && hit - k >= 0 && where[t - k] < 0 && like[t - k][hit - k]; k++) read[hit - k] = true;
            }
            prev = hit;

            int Back(int start, Func<int, bool> ok)
            {
                for (int q = start; q >= 0 && q > start - Near; q--) if (ok(q)) return q;
                return -9;
            }
        }
    }

    /// Имя засчитано, если прочитаны соседние слова (следующее и предыдущее, не считая других имён).
    static void Names(IReadOnlyList<string> page, IReadOnlySet<string> names, bool[] read)
    {
        for (int i = 0; i < page.Count; i++)
        {
            if (read[i] || !names.Contains(page[i])) continue;
            int a = i - 1, b = i + 1;
            while (a >= 0 && names.Contains(page[a])) a--;
            while (b < page.Count && names.Contains(page[b])) b++;
            if ((a < 0 || read[a]) && (b >= page.Count || read[b]) && (a >= 0 || b < page.Count)) read[i] = true;
        }
    }

    // ---------- имена в книге ----------

    static readonly Regex Token = new(@"\p{L}+", RegexOptions.Compiled);

    /// Имена и названия: в книге всегда с большой буквы и хотя бы раз — в середине предложения.
    public static HashSet<string> NamesIn(string text)
    {
        var upper = new HashSet<string>();
        var lower = new HashSet<string>();
        foreach (Match m in Token.Matches(text))
        {
            var w = Words.Norm(m.Value);
            if (char.IsLower(m.Value[0])) { lower.Add(w); continue; }
            if (w.Length < 3 || (m.Length > 1 && char.IsUpper(m.Value[1]))) continue; // «Я», «ГЛАВА»
            int i = m.Index - 1;
            while (i >= 0 && text[i] == ' ') i--;
            // Перед словом — буква или запятая: значит, большая буква не из-за начала предложения.
            if (i >= 0 && (char.IsLetterOrDigit(text[i]) || text[i] is ',' or ';')) upper.Add(w);
        }
        upper.ExceptWith(lower);
        return upper;
    }
}

/// Числа, которые распознавание пишет цифрами («2681»), словами: в книге они обычно написаны буквами.
public static class Numbers
{
    static readonly string[] Units = "ноль один два три четыре пять шесть семь восемь девять десять одиннадцать двенадцать тринадцать четырнадцать пятнадцать шестнадцать семнадцать восемнадцать девятнадцать".Split(' ');
    static readonly string[] Tens = "- - двадцать тридцать сорок пятьдесят шестьдесят семьдесят восемьдесят девяносто".Split(' ');
    static readonly string[] Hundreds = "- сто двести триста четыреста пятьсот шестьсот семьсот восемьсот девятьсот".Split(' ');

    public static IEnumerable<string> ToWords(long n)
    {
        if (n >= 1_000_000_000) yield break;
        if (n >= 1_000_000) { foreach (var w in ToWords(n / 1_000_000)) yield return w; yield return "миллион"; n %= 1_000_000; if (n == 0) yield break; }
        if (n >= 1000)
        {
            if (n / 1000 > 1) foreach (var w in ToWords(n / 1000)) yield return w;
            yield return "тысяча";
            n %= 1000;
            if (n == 0) yield break;
        }
        if (n >= 100) { yield return Hundreds[n / 100]; n %= 100; if (n == 0) yield break; }
        if (n >= 20) { yield return Tens[n / 10]; n %= 10; if (n == 0) yield break; }
        yield return Units[n];
    }

    /// Разные формы одного числа: «две», «двух» → «два».
    public static string Base(string w) => w switch
    {
        "одна" or "одно" or "одну" or "одного" or "одной" or "одном" or "одним" or "одному" => "один",
        "две" or "двух" or "двум" or "двумя" => "два",
        "трех" or "трем" or "тремя" => "три",
        "четырех" or "четырем" or "четырьмя" => "четыре",
        _ => w,
    };
}
