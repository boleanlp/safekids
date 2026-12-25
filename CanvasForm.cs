using System.Runtime.InteropServices;

namespace SafeKids;

/// Состояние нажатий: какая кнопка под мышью и насколько она утоплена.
public class PressState
{
    public readonly Dictionary<string, float> Values = new();
    public List<Hit> Hits = new();
    string down;
    bool inside;

    public Hit Find(PointF p) => Hits.LastOrDefault(h => h.Enabled && h.R.Contains(p));

    public bool Down(PointF p) { down = Find(p)?.Id; inside = down != null; return inside; }

    public bool Move(PointF p)
    {
        if (down == null) return false;
        bool now = Find(p)?.Id == down;
        if (now == inside) return false;
        inside = now;
        return true;
    }

    /// Отпустили кнопку мыши: возвращает действие, если курсор остался на той же кнопке.
    public Action Up(PointF p)
    {
        var h = down == null ? null : Find(p);
        var click = h != null && h.Id == down ? h.Click : null;
        down = null;
        inside = false;
        return click;
    }

    /// Шаг анимации: кнопка опускается быстро, поднимается чуть мягче. false — всё уже на месте.
    public bool Step()
    {
        bool moving = false;
        if (down != null && inside && !Values.ContainsKey(down)) Values[down] = 0;
        foreach (var id in Values.Keys.ToList())
        {
            float to = id == down && inside ? 1 : 0, v = Values[id];
            v = to > v ? Math.Min(1, v + 0.4f) : Math.Max(0, v - 0.2f);
            if (v != to) moving = true;
            if (v == 0) Values.Remove(id); else Values[id] = v;
        }
        return moving;
    }
}

/// Полноэкранное окно, которое рисует один из экранов (View) и передаёт ему нажатия.
public class CanvasForm : Form
{
    readonly PressState press = new();
    readonly System.Windows.Forms.Timer anim = new() { Interval = 15 };
    View view;

    public CanvasForm(Rectangle bounds)
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        Text = App.Title;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
        anim.Tick += (_, _) => Animate();
    }

    public View View
    {
        get => view;
        set { if (view == value) return; view = value; press.Values.Clear(); Invalidate(); }
    }

    /// Масштаб: макет 1280×800 целиком помещается на экран, лишнее место достаётся полям.
    float Zoom => Math.Max(0.4f, Math.Min(ClientSize.Width / 1280f, ClientSize.Height / 800f));
    PointF ToView(Point p) => new(p.X / Zoom, p.Y / Zoom);

    public void InvalidateView(RectangleF r)
    {
        float z = Zoom;
        Invalidate(Rectangle.Ceiling(new RectangleF(r.X * z - 2, r.Y * z - 2, r.Width * z + 4, r.Height * z + 4)));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (view == null) { e.Graphics.Clear(Theme.Day.Sky); return; }
        try
        {
            float z = Zoom;
            Painter.Quality(e.Graphics);
            e.Graphics.ScaleTransform(z, z);
            var p = new Painter { G = e.Graphics, T = view.Theme, W = ClientSize.Width / z, H = ClientSize.Height / z, Press = press.Values };
            view.Paint(p);
            press.Hits = p.Hits;
        }
        catch (Exception ex) { Log.Write("paint " + view.GetType().Name + ": " + ex); }
    }

    /// Дополнительное движение экрана (прокрутка чтения). true — ещё не закончилось.
    protected virtual bool AnimateView() => false;

    protected void StartAnimation() { if (!anim.Enabled) anim.Start(); }

    void Animate()
    {
        bool buttons = press.Step(), more = AnimateView();
        if (!buttons && !more) anim.Stop();
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && press.Down(ToView(e.Location))) StartAnimation();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = press.Find(ToView(e.Location)) != null ? Cursors.Hand : Cursors.Default;
        if (press.Move(ToView(e.Location))) StartAnimation();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var click = press.Up(ToView(e.Location));
        StartAnimation();
        if (click == null) return;
        click();
        if (!IsDisposed) Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (view != null && view.Wheel(e.Delta * 0.8f)) Invalidate();
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { anim.Dispose(); base.OnFormClosed(e); }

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

/// Окошко на рабочем столе: сколько времени осталось, напоминания, сообщения родителя.
/// Не забирает фокус у игры. Края и тень сглажены (UpdateLayeredWindow).
public class PanelForm : Form
{
    public readonly PanelView Panel = new();
    readonly PressState press = new();
    readonly System.Windows.Forms.Timer anim = new() { Interval = 15 };
    readonly float zoom;
    Point grab;
    bool dragging, moved;
    /// Куда ребёнок перетащил окошко: сдвиг правого нижнего угла от угла экрана.
    Size offset;

    public PanelForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Text = App.Title;
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) zoom = g.DpiX / 96f;
        anim.Tick += (_, _) => { if (!press.Step()) anim.Stop(); Render(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80 | 0x08000000 | 0x80000; // TOOLWINDOW, NOACTIVATE, LAYERED
            return cp;
        }
    }

    PointF ToView(Point p) => new(p.X / zoom, p.Y / zoom);

    public void Render()
    {
        if (IsDisposed) return;
        try
        {
            using (var probe = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(probe)) { Painter.Quality(g); Panel.Measure(new Painter { G = g, T = Panel.Theme }); }
            float vw = Panel.Size.Width + 2 * PanelView.Pad, vh = Panel.Size.Height + 2 * PanelView.Pad;
            int w = (int)Math.Ceiling(vw * zoom), h = (int)Math.Ceiling(vh * zoom);
            using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                Painter.Quality(g);
                g.ScaleTransform(zoom, zoom);
                var p = new Painter { G = g, T = Panel.Theme, W = vw, H = vh, Press = press.Values };
                Panel.Paint(p);
                press.Hits = p.Hits;
            }
            var wa = Screen.PrimaryScreen!.WorkingArea;
            int x = Math.Clamp(wa.Right - w - 4 + offset.Width, wa.Left, Math.Max(wa.Left, wa.Right - w));
            int y = Math.Clamp(wa.Bottom - h - 4 + offset.Height, wa.Top, Math.Max(wa.Top, wa.Bottom - h));
            Layered.Set(Handle, bmp, new Point(x, y));
        }
        catch (Exception e) { Log.Write("panel: " + e.Message); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        press.Down(ToView(e.Location));
        dragging = Panel.Show == PanelView.Mode.Pill || press.Find(ToView(e.Location)) == null;
        moved = false;
        grab = Cursor.Position;
        anim.Start();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = press.Find(ToView(e.Location)) != null ? Cursors.Hand : Cursors.Default;
        if (dragging && e.Button == MouseButtons.Left)
        {
            var now = Cursor.Position;
            if (!moved && Math.Abs(now.X - grab.X) + Math.Abs(now.Y - grab.Y) < 6) return;
            moved = true;
            offset += new Size(now.X - grab.X, now.Y - grab.Y);
            grab = now;
            Render();
        }
        else if (press.Move(ToView(e.Location))) anim.Start();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var click = press.Up(ToView(e.Location));
        dragging = false;
        anim.Start();
        if (!moved) click?.Invoke();
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { anim.Dispose(); base.OnFormClosed(e); }
}

/// Окно с прозрачностью по пикселям.
static class Layered
{
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr wnd, IntPtr dst, ref POINT pos, ref SIZE size, IntPtr src, ref POINT srcPos, int key, ref BLEND blend, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr wnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr wnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);

    public static void Set(IntPtr wnd, Bitmap bmp, Point at)
    {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            old = SelectObject(mem, hbmp);
            var pos = new POINT { X = at.X, Y = at.Y };
            var size = new SIZE { W = bmp.Width, H = bmp.Height };
            var zero = new POINT();
            var blend = new BLEND { Alpha = 255, Format = 1 };
            if (!UpdateLayeredWindow(wnd, screen, ref pos, ref size, mem, ref zero, 0, ref blend, 2))
                Log.Write("layered window: " + Marshal.GetLastWin32Error());
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
