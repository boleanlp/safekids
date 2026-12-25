using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SafeKids;

/// Основа экранов ребёнка: цвета, шрифты, значки, кнопки. Рисуется только средствами System.Drawing,
/// без окон, поэтому экраны можно нарисовать в картинку и проверить отдельно от Windows.
/// Все размеры — в условных пикселях макета 1280×800, под монитор масштабирует CanvasForm.

public class Theme
{
    public Color Bg, Ink, Mut, Card, Soft, Rim, Edge, Acc, Main, OnMain, MainEdge, Green, GreenEdge, Track, Ok, OnOk, Halo, Btn, Accent;
    public Color Sky, Sky2, Sun, Glow, Cloud, H1, H2, H3;
    public string Head = Fonts.Heavy;

    public static Color C(int rgb) => Color.FromArgb(255, Color.FromArgb(rgb));

    /// Главный экран, PIN и окошко со временем.
    public static readonly Theme Day = new()
    {
        Bg = C(0xCDEAF4), Ink = C(0x12324A), Mut = C(0x3E5A6C), Card = C(0xFFFDF6), Soft = C(0xFFFDF6), Rim = C(0xD9E3E4), Edge = C(0xB9CBD0),
        Acc = C(0xE0621B), Main = C(0xFFC83D), OnMain = C(0x3D2600), MainEdge = C(0xD2931A), Green = C(0x0F6B5C), GreenEdge = C(0x08463C),
        Track = C(0xDCE5E2), Ok = C(0x0F7D6A), OnOk = Color.White, Halo = Color.FromArgb(56, 15, 125, 106), Btn = C(0x12324A), Accent = C(0xE0621B),
        Sky = C(0xA9DDF2), Sky2 = C(0xC9EBF5), Sun = C(0xFFC83D), Glow = C(0xFFE9A6), Cloud = C(0xF4FBFD), H1 = C(0x7CC4A8), H2 = C(0x4FA68C), H3 = C(0x2F8272),
    };

    public static readonly Theme Evening = new()
    {
        Bg = C(0x2B2140), Ink = C(0xFFEBD0), Mut = C(0xD3BDB4), Card = C(0x3A2D49), Soft = C(0x54424A), Rim = C(0x6A555C), Edge = C(0x1E1518),
        Acc = C(0xFFB066), Main = C(0xFFB066), OnMain = C(0x3A1D05), MainEdge = C(0xC0742F), Green = C(0x8A4B62), GreenEdge = C(0x5E2F42),
        Track = C(0x5A4A69), Ok = C(0xFFB066), OnOk = C(0x3A1D05), Halo = Color.FromArgb(56, 255, 176, 102), Btn = C(0xFFEBD0), Accent = C(0xFFB066),
        Sky = C(0x3B2B57), Sky2 = C(0x5A3A62), Sun = C(0xFFD9A0), Glow = C(0x8A5A6A), Cloud = C(0x6B4A73), H1 = C(0x4A3560), H2 = C(0x38284C), H3 = C(0x281C39),
    };

    /// Чтение и перерыв: бумага. Кнопки те же, что на главном экране.
    public static readonly Theme PaperDay = Paper(Day, 0xFAF9F5, 0x141413, 0x65635B, 0xE3E0D4, 0xC15F3C, 0xFFFFFF, 0xA34A29);
    public static readonly Theme PaperEvening = Paper(Evening, 0x2A221A, 0xF4E6CF, 0xC2AE91, 0x4A3D30, 0xE08A62, 0x2A221A, 0xF0A582);

    static Theme Paper(Theme t, int bg, int ink, int mut, int track, int ok, int onOk, int accent)
    {
        var p = (Theme)t.MemberwiseClone();
        p.Bg = C(bg); p.Ink = C(ink); p.Mut = C(mut); p.Track = C(track); p.Ok = C(ok); p.OnOk = C(onOk); p.Accent = C(accent);
        p.Halo = Color.FromArgb(46, p.Ok); p.Head = Fonts.ReadBold;
        return p;
    }

    public static Theme Home(bool evening) => evening ? Evening : Day;
    public static Theme Book(bool evening) => evening ? PaperEvening : PaperDay;
}

/// Шрифты лежат внутри exe: Nunito для интерфейса, Literata для чтения (лицензия OFL, тексты в папке fonts).
public static class Fonts
{
    public const string Text = "Nunito-600", Heavy = "Nunito-800", Black = "Nunito-900", Read = "Literata-400", ReadBold = "Literata-600";

    static readonly Dictionary<string, FontFamily> families = new();
    static readonly Dictionary<(string, float), Font> cache = new();
    static readonly List<PrivateFontCollection> keep = new(); // шрифт жив, пока жива коллекция

    static FontFamily Family(string name)
    {
        if (families.TryGetValue(name, out var f)) return f;
        try
        {
            using var s = typeof(Fonts).Assembly.GetManifestResourceStream("font." + name) ?? throw new Exception("нет шрифта " + name);
            var data = new byte[s.Length];
            s.ReadExactly(data);
            var mem = Marshal.AllocCoTaskMem(data.Length); // не освобождаем: GDI+ читает шрифт из этой памяти
            Marshal.Copy(data, 0, mem, data.Length);
            var c = new PrivateFontCollection();
            c.AddMemoryFont(mem, data.Length);
            keep.Add(c);
            f = c.Families[0];
        }
        catch (Exception e)
        {
            Log.Write("font " + name + ": " + e.Message);
            f = new FontFamily(name.StartsWith("Literata") ? GenericFontFamilies.Serif : GenericFontFamilies.SansSerif);
        }
        return families[name] = f;
    }

    public static Font Get(string name, float px)
    {
        if (!cache.TryGetValue((name, px), out var f)) cache[(name, px)] = f = new Font(Family(name), px, FontStyle.Regular, GraphicsUnit.Pixel);
        return f;
    }

    /// Высота строки шрифта (верхние и нижние выносные).
    public static float Cell(Font f) => f.Size * (f.FontFamily.GetCellAscent(f.Style) + f.FontFamily.GetCellDescent(f.Style)) / f.FontFamily.GetEmHeight(f.Style);
}

/// Разбор путей SVG (команды M L H V C S A Z в обоих регистрах): значки и пейзаж взяты из макета как есть.
public static class SvgPath
{
    static readonly Dictionary<string, GraphicsPath> cache = new();

    public static GraphicsPath Get(string d) => cache.TryGetValue(d, out var p) ? p : cache[d] = Parse(d);

    public static GraphicsPath Parse(string d)
    {
        var path = new GraphicsPath(FillMode.Winding);
        int i = 0;
        char cmd = ' ';
        float x = 0, y = 0, sx = 0, sy = 0, cx = 0, cy = 0;
        bool More() { while (i < d.Length && (d[i] == ' ' || d[i] == ',')) i++; return i < d.Length; }
        float Num()
        {
            More();
            int a = i;
            if (d[i] is '-' or '+') i++;
            bool dot = false;
            while (i < d.Length && (char.IsDigit(d[i]) || (d[i] == '.' && !dot))) { if (d[i] == '.') dot = true; i++; }
            return float.Parse(d.AsSpan(a, i - a), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        void Line(float nx, float ny) { path.AddLine(x, y, nx, ny); (x, y) = (nx, ny); }
        while (More())
        {
            if (char.IsLetter(d[i])) cmd = d[i++];
            else if (cmd == 'M') cmd = 'L';
            else if (cmd == 'm') cmd = 'l';
            bool rel = char.IsLower(cmd);
            float ox = rel ? x : 0, oy = rel ? y : 0;
            char c = char.ToUpperInvariant(cmd);
            switch (c)
            {
                case 'M': x = Num() + ox; y = Num() + oy; (sx, sy) = (x, y); path.StartFigure(); break;
                case 'L': { float nx = Num() + ox, ny = Num() + oy; Line(nx, ny); break; }
                case 'H': Line(Num() + ox, y); break;
                case 'V': Line(x, Num() + oy); break;
                case 'C':
                case 'S':
                {
                    float x1, y1;
                    if (c == 'C') { x1 = Num() + ox; y1 = Num() + oy; } else (x1, y1) = (2 * x - cx, 2 * y - cy);
                    float x2 = Num() + ox, y2 = Num() + oy, nx = Num() + ox, ny = Num() + oy;
                    path.AddBezier(x, y, x1, y1, x2, y2, nx, ny);
                    (cx, cy, x, y) = (x2, y2, nx, ny);
                    break;
                }
                case 'A':
                {
                    float r = Num(); Num(); Num();
                    bool large = Num() != 0, sweep = Num() != 0;
                    float nx = Num() + ox, ny = Num() + oy;
                    Arc(path, x, y, r, large, sweep, nx, ny);
                    (x, y) = (nx, ny);
                    break;
                }
                case 'Z': path.CloseFigure(); (x, y) = (sx, sy); break;
                default: throw new FormatException("svg: " + cmd);
            }
            if (c is not ('C' or 'S')) (cx, cy) = (x, y);
        }
        return path;
    }

    /// Дуга окружности (в макете все дуги круглые).
    static void Arc(GraphicsPath path, float x1, float y1, float r, bool large, bool sweep, float x2, float y2)
    {
        double dx = x2 - x1, dy = y2 - y1, dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 1e-6) return;
        double rr = Math.Max(r, dist / 2), h = Math.Sqrt(Math.Max(0, rr * rr - dist * dist / 4));
        double sign = large == sweep ? -1 : 1;
        double cx = (x1 + x2) / 2 - sign * h * dy / dist, cy = (y1 + y2) / 2 + sign * h * dx / dist;
        double a1 = Math.Atan2(y1 - cy, x1 - cx) * 180 / Math.PI, a2 = Math.Atan2(y2 - cy, x2 - cx) * 180 / Math.PI;
        double da = a2 - a1;
        if (sweep && da < 0) da += 360;
        if (!sweep && da > 0) da -= 360;
        path.AddArc((float)(cx - rr), (float)(cy - rr), (float)(2 * rr), (float)(2 * rr), (float)a1, (float)da);
    }
}

public static class Icons
{
    public const string
        Play = "M8 5.5v13l10.5-6.5z",
        Book = "M12 6.5C10 5 7 4.5 3.5 4.5v13.5c3.5 0 6.5.5 8.5 2 2-1.5 5-2 8.5-2V4.5C17 4.5 14 5 12 6.5zM12 6.5V20",
        Plus = "M4 12a8 8 0 1 1 3.5 6.6L4 20l1.2-3.6A8 8 0 0 1 4 12zM12 8.5v7M8.5 12h7",
        Moon = "M19.5 14.5A8 8 0 0 1 9.5 4.5a8 8 0 1 0 10 10z",
        Back = "M14.5 5.5L8 12l6.5 6.5",
        Mic = "M9 6.5a3 3 0 0 1 6 0v5a3 3 0 0 1-6 0zM5.5 11.5a6.5 6.5 0 0 0 13 0M12 18v3",
        Eye = "M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12zM9 12a3 3 0 0 1 6 0a3 3 0 0 1-6 0z",
        Pause = "M8.5 6v12M15.5 6v12",
        Del = "M9 6h11v12H9l-6-6zM12.5 9.5l5 5M17.5 9.5l-5 5",
        Down = "M6 9.5l6 6 6-6",
        Cross = "M7 7l10 10M17 7L7 17";
}

public enum Look { Main, Green, Soft, Tile }

/// Кнопка, нарисованная на экране в этот раз.
public class Hit
{
    public string Id;
    public RectangleF R;
    public bool Enabled;
    public Action Click;
}

/// Рисование одного кадра: примитивы и кнопки. Кнопки сразу запоминаются для нажатий.
public class Painter
{
    public Graphics G;
    public Theme T;
    public float W, H;
    public readonly List<Hit> Hits = new();
    /// Насколько кнопка сейчас утоплена (0..1), по её имени.
    public Dictionary<string, float> Press = new();

    static readonly StringFormat Fmt = new(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoClip };

    public static void Quality(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
    }

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2);
        var p = new GraphicsPath();
        float d = rad * 2;
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Fill(RectangleF r, float rad, Color c)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        using var b = new SolidBrush(c);
        using var p = Round(r, rad);
        G.FillPath(b, p);
    }

    public void Circle(float cx, float cy, float r, Color c) { using var b = new SolidBrush(c); G.FillEllipse(b, cx - r, cy - r, 2 * r, 2 * r); }

    public void Path(string d, Color c) { using var b = new SolidBrush(c); G.FillPath(b, SvgPath.Get(d)); }

    /// Значок 24×24 из макета, растянутый до size.
    public void Icon(string d, float x, float y, float size, Color c, bool fill = false)
    {
        var s = G.Save();
        G.TranslateTransform(x, y);
        G.ScaleTransform(size / 24, size / 24);
        if (fill) Path(d, c);
        using var pen = new Pen(c, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        G.DrawPath(pen, SvgPath.Get(d));
        G.Restore(s);
    }

    // ---------- текст ----------

    public float Width(string s, string font, float px) => s.Length == 0 ? 0 : G.MeasureString(s, Fonts.Get(font, px), 100000, Fmt).Width;

    /// Строка: y — верх строки высотой lh, align: 0 слева, 0.5 по центру, 1 справа от x.
    public void Line(string s, float x, float y, float lh, string font, float px, Color c, float align = 0)
    {
        if (s.Length == 0) return;
        var f = Fonts.Get(font, px);
        if (align > 0) x -= Width(s, font, px) * align;
        using var b = new SolidBrush(c);
        G.DrawString(s, f, b, x, y + (lh - Fonts.Cell(f)) / 2, Fmt);
    }

    public List<string> Wrap(string s, string font, float px, float width, int maxLines = 20)
    {
        var lines = new List<string>();
        foreach (var para in s.Split('\n'))
        {
            var cur = "";
            foreach (var w in para.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var t = cur.Length == 0 ? w : cur + " " + w;
                if (cur.Length > 0 && Width(t, font, px) > width) { lines.Add(cur); cur = w; } else cur = t;
            }
            lines.Add(cur);
        }
        if (lines.Count > maxLines) { lines = lines.Take(maxLines).ToList(); lines[^1] += "…"; }
        for (int i = 0; i < lines.Count; i++) lines[i] = Fit(lines[i], font, px, width);
        return lines;
    }

    /// Обрезает строку с многоточием, если она не помещается.
    public string Fit(string s, string font, float px, float width)
    {
        if (Width(s, font, px) <= width) return s;
        s = s.TrimEnd('…');
        while (s.Length > 1 && Width(s + "…", font, px) > width) s = s[..^1];
        return s.TrimEnd() + "…";
    }

    /// Абзац с переносами. Возвращает занятую высоту.
    public float Para(string s, float x, float y, float width, string font, float px, float lh, Color c, float align = 0, int maxLines = 20)
    {
        var lines = Wrap(s, font, px, width, maxLines);
        for (int i = 0; i < lines.Count; i++) Line(lines[i], x + width * align, y + i * lh, lh, font, px, c, align);
        return lines.Count * lh;
    }

    // ---------- кнопки ----------

    /// Кнопка с толстым нижним краем: при нажатии опускается на 7 пикселей, как в макете.
    public void Button(string id, RectangleF r, Look look, bool enabled, Action click, Action<Painter, RectangleF, Color> content)
    {
        Hits.Add(new Hit { Id = id, R = r, Enabled = enabled, Click = click });
        var (face, edge, ink) = look switch
        {
            Look.Main => (T.Main, T.MainEdge, T.OnMain),
            Look.Green => (T.Green, T.GreenEdge, Color.White),
            _ => (T.Soft, T.Edge, T.Btn),
        };
        if (!enabled) { Faded(r, 0.6f, () => Face(r, 0, look, face, edge, ink, content)); return; }
        Face(r, Press.TryGetValue(id, out var v) ? v : 0, look, face, edge, ink, content);
    }

    void Face(RectangleF r, float press, Look look, Color face, Color edge, Color ink, Action<Painter, RectangleF, Color> content)
    {
        float rad = look == Look.Tile ? 30 : 26;
        if (press < 1) Fill(new RectangleF(r.X, r.Y + 7, r.Width, r.Height), rad, edge);
        r.Y += 7 * press;
        Fill(r, rad, face);
        if (look is Look.Soft or Look.Tile)
        {
            using var pen = new Pen(T.Rim, 2);
            using var p = Round(RectangleF.Inflate(r, -1, -1), rad - 1);
            G.DrawPath(pen, p);
        }
        content(this, r, ink);
    }

    /// Рисует часть экрана полупрозрачной (недоступные кнопки).
    void Faded(RectangleF r, float opacity, Action draw)
    {
        using var m = G.Transform;
        float sx = m.Elements[0], sy = m.Elements[3];
        // Картинка точно по пикселям экрана, чтобы текст на ней не размывался.
        int px = (int)Math.Floor((r.X - 2) * sx + m.OffsetX), py = (int)Math.Floor((r.Y - 2) * sy + m.OffsetY);
        int w = (int)Math.Ceiling((r.Width + 4) * sx) + 1, h = (int)Math.Ceiling((r.Height + 12) * sy) + 1;
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        var screen = G;
        using (var g = Graphics.FromImage(bmp))
        {
            Quality(g);
            g.TranslateTransform(m.OffsetX - px, m.OffsetY - py);
            g.ScaleTransform(sx, sy);
            G = g;
            try { draw(); } finally { G = screen; }
        }
        using var attr = new ImageAttributes();
        attr.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
        var st = G.Save();
        G.ResetTransform();
        G.PixelOffsetMode = PixelOffsetMode.None;
        G.InterpolationMode = InterpolationMode.NearestNeighbor;
        G.DrawImage(bmp, new Rectangle(px, py, w, h), 0, 0, w, h, GraphicsUnit.Pixel, attr);
        G.Restore(st);
    }

    /// Обычная кнопка: значок слева от надписи, всё по центру.
    public void TextButton(string id, RectangleF r, Look look, string text, float px, Action click, bool enabled = true, string icon = null, float iconSize = 24, bool fillIcon = false) =>
        Button(id, r, look, enabled, click, (p, b, ink) =>
        {
            float gap = icon != null && text.Length > 0 ? iconSize * 0.42f : 0;
            float room = b.Width - 16 - (icon != null ? iconSize + gap : 0);
            var t = p.Fit(text, Fonts.Heavy, px, room);
            float w = p.Width(t, Fonts.Heavy, px) + (icon != null ? iconSize + gap : 0);
            float x = b.X + (b.Width - w) / 2;
            if (icon != null) { p.Icon(icon, x, b.Y + (b.Height - iconSize) / 2, iconSize, ink, fillIcon); x += iconSize + gap; }
            p.Line(t, x, b.Y, b.Height, Fonts.Heavy, px, ink);
        });

    /// Большая кнопка главного экрана: значок, название и пояснение.
    public void BigButton(string id, RectangleF r, Look look, string icon, string title, string sub, Action click, bool enabled, bool fillIcon = false) =>
        Button(id, r, look, enabled, click, (p, b, ink) =>
        {
            p.Icon(icon, b.X + 26, b.Y + (b.Height - 40) / 2, 40, ink, fillIcon);
            float x = b.X + 84, w = b.Right - 16 - x;
            float px = p.Width(sub, Fonts.Text, 17) <= w ? 17 : 14, lh = px * 1.3f;
            var lines = p.Wrap(sub, Fonts.Text, px, w, 3);
            float y = b.Y + (b.Height - (32 + 2 + lines.Count * lh)) / 2;
            p.Line(p.Fit(title, Fonts.Heavy, 25, w), x, y, 32, Fonts.Heavy, 25, ink);
            for (int i = 0; i < lines.Count; i++) p.Line(lines[i], x, y + 34 + i * lh, lh, Fonts.Text, px, ink);
        });

    /// Кольцо, которое убывает по часовой стрелке (перерыв для глаз).
    public void Ring(float cx, float cy, float r, float thick, float part, Color track, Color c)
    {
        using var back = new Pen(track, thick);
        G.DrawEllipse(back, cx - r, cy - r, 2 * r, 2 * r);
        if (part <= 0) return;
        using var pen = new Pen(c, thick) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        G.DrawArc(pen, cx - r, cy - r, 2 * r, 2 * r, -90, Math.Min(359.9f, 360 * part));
    }
}

/// Пейзаж с солнцем: чем меньше времени осталось, тем ниже солнце.
public static class Scene
{
    static Bitmap cached;
    static (int, int, Theme, int) key;

    /// left — какая доля сегодняшнего времени осталась, 0..1.
    public static void Draw(Painter p, float left)
    {
        using var m = p.G.Transform;
        float s = m.Elements[0];
        int w = (int)Math.Ceiling(p.W * s), h = (int)Math.Ceiling(p.H * s), sun = (int)Math.Round(210 - 240 * Math.Clamp(left, 0, 1));
        if (cached == null || key != (w, h, p.T, sun))
        {
            cached?.Dispose();
            cached = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppPArgb);
            key = (w, h, p.T, sun);
            using var g = Graphics.FromImage(cached);
            Painter.Quality(g);
            // как preserveAspectRatio="xMidYMax slice": заполнить экран, прижать к низу
            float k = Math.Max(w / 1280f, h / 800f);
            g.TranslateTransform((w - 1280 * k) / 2, h - 800 * k);
            g.ScaleTransform(k, k);
            var q = new Painter { G = g, T = p.T, W = 1280, H = 800 };
            Paint(q, sun);
        }
        var st = p.G.Save();
        p.G.ResetTransform();
        p.G.DrawImageUnscaled(cached, 0, 0);
        p.G.Restore(st);
    }

    static void Paint(Painter p, float sun)
    {
        var t = p.T;
        p.G.Clear(t.Sky);
        p.Path("M0 330C200 270 420 350 640 310s440-60 640 10v480H0z", t.Sky2);
        p.Circle(930, 190 + sun, 118, t.Glow);
        p.Circle(930, 190 + sun, 82, t.Sun);
        p.Path("M610 170a34 34 0 0 1 62-18 28 28 0 0 1 46 20 22 22 0 0 1 0 44H606a23 23 0 0 1 4-46z", t.Cloud);
        p.Path("M1080 330a26 26 0 0 1 48-14 22 22 0 0 1 36 16 17 17 0 0 1 0 34h-86a18 18 0 0 1 2-36z", t.Cloud);
        p.Path("M0 520C160 420 300 430 460 500s260 60 400-20 280-70 420 0v320H0z", t.H1);
        p.Path("M0 610c220-70 380-30 560 10s420 40 720-50v230H0z", t.H2);
        p.Path("M0 700c260-60 520-40 760-10s360 20 520-20v130H0z", t.H3);
        p.Path("M150 640l34-104 34 104zM196 652l28-84 28 84zM1090 612l36-112 36 112zM1140 622l27-80 27 80z", t.H3);
    }
}

/// Русские формы числительных.
public static class Ru
{
    public static string Plural(int n, string one, string few, string many)
    {
        int a = n % 10, b = n % 100;
        return b is > 10 and < 15 ? many : a == 1 ? one : a is > 1 and < 5 ? few : many;
    }

    /// «45 минут», «3 часа», «2 ч 15 мин».
    public static string Time(int min)
    {
        if (min < 60) return $"{min} {Plural(min, "минута", "минуты", "минут")}";
        if (min % 60 == 0) return $"{min / 60} {Plural(min / 60, "час", "часа", "часов")}";
        return $"{min / 60} ч {min % 60} мин";
    }

    /// «Осталась» 1 минута, «Остался» 1 час, иначе «Осталось».
    public static string Left(int min) =>
        min < 60 ? (Plural(min, "1", "", "") == "1" ? "Осталась" : "Осталось")
        : min % 60 == 0 && Plural(min / 60, "1", "", "") == "1" ? "Остался" : "Осталось";
}
