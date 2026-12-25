using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Color = System.Drawing.Color;
using Pen = System.Drawing.Pen;

namespace Hub.App;

/// <summary>Что показать на значке в трее.</summary>
/// <param name="Forward">сделанная часть работы пересылки: 0 — неизвестна, null — вкладка не работает</param>
/// <param name="Dedup">то же у дубликатов</param>
/// <param name="Deleting">дубликаты сейчас удаляются</param>
/// <param name="Found">найдено дублей, ждут просмотра</param>
/// <param name="Attention">нужен вход в Telegram</param>
public sealed record TrayState(double? Forward = null, double? Dedup = null, bool Deleting = false, int Found = 0, bool Attention = false)
{
    public bool Busy => Forward != null || Dedup != null;
}

/// <summary>Рисует значок в трее. Координаты от 0 до 1, размер любой.</summary>
public static class TrayArt
{
    public static readonly (TrayStyle Style, string Name, string Note)[] Styles =
    [
        (TrayStyle.Ring, "Кольцо хода", "Кольцо заполняется по мере работы. Работают обе вкладки: у каждой своя половина."),
        (TrayStyle.Whole, "Меняется весь значок", "Свои цвет и картинка у каждого действия. Работают обе вкладки: картинки чередуются."),
        (TrayStyle.Bars, "Два столбика", "Левый столбик — пересылка, правый — дубликаты."),
        (TrayStyle.Badge, "Значок программы с меткой", "Картинка всегда одна, а состояние показывает метка в углу."),
    ];

    /// <summary>Состояния для образцов.</summary>
    public static readonly (string Name, Func<int, TrayState> At)[] Samples =
    [
        ("покой", _ => new()), ("пересылка", f => new(Part(f))), ("поиск дублей", f => new(Dedup: Part(f))), ("обе вкладки", f => new(Part(f), Part(f * 2))),
        ("удаление", f => new(Dedup: Part(f), Deleting: true)), ("найдены дубли", _ => new(Found: 12)), ("нужен вход", _ => new(Attention: true)),
    ];
    private static double Part(int f) => (f % Loop + 1) / (double)Loop;

    /// <summary>Столько кадров до повтора движения.</summary>
    public const int Loop = 24;

    private static readonly Color White = Color.White, Blue = Rgb(0x2A7FD4), Sky = Rgb(0x4CAFFF), Orange = Rgb(0xF08C10), Amber = Rgb(0xFFA01E), Red = Rgb(0xE13E3E),
        Coral = Rgb(0xFF5555), Yellow = Rgb(0xFAC81E), Dark = Rgb(0x1E2834), Gray = Rgb(0x60707F), Pale = Rgb(0x96C8F5), Cream = Rgb(0xFFD696), Calm = Rgb(0x408DCC);
    private static Color Rgb(int v) => Color.FromArgb(255, v >> 16, v >> 8 & 255, v & 255);

    public static Bitmap Draw(TrayStyle style, TrayState s, int frame, int size)
    {
        // Рисуем крупнее и уменьшаем: в 16 точках так ровнее
        var big = size * (size <= 24 ? 8 : 4);
        using var canvas = new Bitmap(big, big, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(canvas))
        {
            (g.SmoothingMode, g.PixelOffsetMode) = (SmoothingMode.AntiAlias, PixelOffsetMode.HighQuality);
            g.ScaleTransform(big, big);
            var f = frame % Loop;
            switch (style)
            {
                case TrayStyle.Whole: Whole(g, s, f); break;
                case TrayStyle.Bars: Bars(g, s, f); break;
                case TrayStyle.Badge: Badge(g, s, f); break;
                default: Ring(g, s, f); break;
            }
        }
        var small = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        using (var edge = new ImageAttributes())
        {
            edge.SetWrapMode(WrapMode.TileFlipXY);   // без светлой каймы по краю
            (g.InterpolationMode, g.PixelOffsetMode, g.CompositingMode) = (InterpolationMode.HighQualityBicubic, PixelOffsetMode.HighQuality, CompositingMode.SourceCopy);
            g.DrawImage(canvas, new Rectangle(0, 0, size, size), 0, 0, big, big, GraphicsUnit.Pixel, edge);
        }
        return small;
    }

    /// <summary>Та же картинка для окна.</summary>
    public static BitmapSource Picture(TrayStyle style, TrayState s, int frame, int size)
    {
        using var b = Draw(style, s, frame, size);
        var d = b.LockBits(new(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { return BitmapSource.Create(size, size, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, d.Scan0, d.Stride * size, d.Stride); }
        finally { b.UnlockBits(d); }
    }

    // ---------------------------------------------------------------- варианты

    private static void Whole(Graphics g, TrayState s, int f)
    {
        if (s.Attention) { Tile(g, f % 12 < 8 ? Yellow : Rgb(0xC09A18)); Bang(g, .5f, .5f, 1.1f, Dark); }
        else if (s.Deleting) { Tile(g, Red); Trash(g, .5f, .5f, 1.05f, .09f * Wave(f, 6)); }
        else if (s.Forward != null && (s.Dedup == null || f < Loop / 2)) { Tile(g, Blue); Running(g, .5f, 1, .15f, f); }
        else if (s.Dedup != null) { Tile(g, Orange); Cards(g, .5f, .5f, 1.15f, Orange, Cream, .15f + 1.1f * Wave(f)); }
        else if (s.Found > 0) { Tile(g, Orange); Number(g, s.Found, .5f, .5f, .84f, .56f); }
        else { Tile(g, Blue); Arrow(g, .5f, .31f, .8f, .13f); Cards(g, .5f, .7f, .62f, Blue, Pale); }
    }

    private static void Ring(Graphics g, TrayState s, int f)
    {
        Fill(g, Dark, 0, 0, 1, 1);
        void Arc(Color c, double from, double sweep)
        {
            using var p = new Pen(c, .15f);
            g.DrawArc(p, .075f, .075f, .85f, .85f, (float)from - 90, (float)sweep);
        }
        // Сколько осталось, неизвестно: по кольцу бежит короткий отрезок
        void Part(Color c, double part, double from, double all)
        {
            if (part > 0) Arc(c, from, all * Math.Min(part, 1));
            else if (Math.Abs(all) >= 360) Arc(c, f % 12 * 30, 80);
            else Arc(c, from + all * .7 * Wave(f, 24), all * .3);
        }
        Arc(s switch { { Attention: true } => f % 12 < 8 ? Coral : Gray, { Busy: true } => Gray, { Found: > 0 } => Amber, _ => Calm }, 0, 360);
        if (!s.Attention && s.Busy)
        {
            var second = s.Deleting ? Coral : Amber;
            if (s is { Forward: { } a, Dedup: { } b }) { Part(Sky, a, 356, -172); Part(second, b, 4, 172); }
            else if (s.Forward is { } one) Part(Sky, one, 0, 360);
            else Part(second, s.Dedup!.Value, 0, 360);
        }
        if (s.Attention) Bang(g, .5f, .5f, .72f, White);
        else if (s.Deleting) Trash(g, .5f, .5f, .74f, .04f * Wave(f, 6));
        else if (s.Dedup != null && (s.Forward == null || f >= Loop / 2)) Cards(g, .5f, .5f, .78f, Dark, Cream, .6f + .4f * Wave(f + 6));
        else if (!s.Busy && s.Found > 0) Number(g, s.Found, .5f, .5f, .58f, .38f);
        else Arrow(g, .5f + (s.Forward != null ? .05f * (2 * Wave(f, 8) - 1) : 0), .5f, .72f, .12f);
    }

    private static void Bars(Graphics g, TrayState s, int f)
    {
        if (s.Attention) { Tile(g, f % 12 < 8 ? Red : Rgb(0x962A2A)); Bang(g, .5f, .5f, 1.1f, White); return; }
        Tile(g, Dark);
        void Bar(float x, Color c, double? part, bool full)
        {
            using var shape = Round(x, .12f, .34f, .76f, .1f);
            using var back = new SolidBrush(Rgb(0x465464));
            g.FillPath(back, shape);
            var height = .76f * (float)(full ? 1 : part is { } v ? .3 + .7 * Math.Min(v, 1) : .18);
            var old = g.Save();
            g.SetClip(shape);
            g.SetClip(new RectangleF(x, .88f - height, .34f, height), CombineMode.Intersect);
            using (var fill = new SolidBrush(c)) g.FillRectangle(fill, x, 0, .34f, 1);
            if (part != null) using (var light = new SolidBrush(Color.FromArgb(190, White))) g.FillRectangle(light, x, .78f - .76f * (f % 8) / 8, .34f, .12f);
            g.Restore(old);
        }
        Bar(.12f, Sky, s.Forward, false);
        var found = s is { Dedup: null, Found: > 0 };
        Bar(.54f, s.Deleting ? Coral : Amber, s.Dedup, found);
        if (found) Fill(g, White, .6f, .2f, .22f, .22f);
    }

    private static void Badge(Graphics g, TrayState s, int f)
    {
        const float X = .69f, R = .31f;
        var mark = s.Attention || s.Dedup != null || s.Found > 0;
        var old = g.Save();
        if (mark)
        {
            using var hole = new GraphicsPath();
            hole.AddEllipse(X - R - .06f, X - R - .06f, 2 * R + .12f, 2 * R + .12f);
            g.SetClip(hole, CombineMode.Exclude);
        }
        Tile(g, Blue);
        if (s.Forward != null) Running(g, .33f, .85f, .14f, f); else Arrow(g, .5f, .33f, .85f, .14f);
        Cards(g, .36f, .74f, .5f, Blue, Pale);
        g.Restore(old);
        if (!mark) return;
        Fill(g, s.Attention ? f % 12 < 8 ? Red : Rgb(0x962828) : s.Deleting ? Red : Orange, X - R, X - R, 2 * R, 2 * R);
        if (s.Attention) Bang(g, X, X, .62f, White);
        else if (s.Deleting) Trash(g, X, X, .58f, .03f * Wave(f, 6));
        else if (s.Dedup != null)
        {
            using var p = new Pen(White, .11f);
            g.DrawArc(p, X - .15f, X - .15f, .3f, .3f, f % 12 * 30, 250);
        }
        else Number(g, s.Found, X, X, .48f, .28f);
    }

    // ---------------------------------------------------------------- части

    private static float Wave(int f, int period = 12) => (1 - MathF.Cos(2 * MathF.PI * f / period)) / 2;

    private static GraphicsPath Round(float x, float y, float w, float h, float r)
    {
        var (p, d) = (new GraphicsPath(), 2 * r);
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static void Box(Graphics g, Color c, float x, float y, float w, float h, float r)
    {
        using var b = new SolidBrush(c);
        using var p = Round(x, y, w, h, r);
        g.FillPath(b, p);
    }

    private static void Fill(Graphics g, Color c, float x, float y, float w, float h)
    {
        using var b = new SolidBrush(c);
        g.FillEllipse(b, x, y, w, h);
    }

    private static void Tile(Graphics g, Color c) => Box(g, c, 0, 0, 1, 1, .2f);

    private static void Arrow(Graphics g, float x, float y, float k, float width)
    {
        using var p = new Pen(White, width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLine(p, x - .33f * k, y, x + .3f * k, y);
        g.DrawLines(p, (PointF[])[new(x + .03f * k, y - .29f * k), new(x + .33f * k, y), new(x + .03f * k, y + .29f * k)]);
    }

    /// <summary>Стрелка едет насквозь: одна уходит, следующая появляется.</summary>
    private static void Running(Graphics g, float y, float k, float width, int f)
    {
        var x = .5f + f % 12 / 12f * 1.1f;
        Arrow(g, x, y, k, width);
        Arrow(g, x - 1.1f, y, k, width);
    }

    private static void Cards(Graphics g, float x, float y, float k, Color behind, Color back, float gap = 1)
    {
        var (o, h, r) = (.11f * k * gap, .24f * k, .06f * k);
        Box(g, back, x - o - h, y - o - h, 2 * h, 2 * h, r);
        if (gap > .25f) Box(g, behind, x + o - h - .055f, y + o - h - .055f, 2 * h + .055f, 2 * h + .055f, r);
        Box(g, White, x + o - h, y + o - h, 2 * h, 2 * h, r);
    }

    private static void Trash(Graphics g, float x, float y, float k, float lift)
    {
        Box(g, White, x - .24f * k, y - .12f * k, .48f * k, .48f * k, .07f * k);
        var top = y - .27f * k - lift;
        Box(g, White, x - .32f * k, top, .64f * k, .1f * k, .04f * k);
        Box(g, White, x - .11f * k, top - .09f * k, .22f * k, .13f * k, .03f * k);
    }

    private static void Bang(Graphics g, float x, float y, float k, Color c)
    {
        Box(g, c, x - .09f * k, y - .36f * k, .18f * k, .46f * k, .08f * k);
        Fill(g, c, x - .1f * k, y + .18f * k, .2f * k, .2f * k);
    }

    /// <summary>Число вписывается в отведённое место; тысячи — «5k».</summary>
    private static void Number(Graphics g, int n, float x, float y, float width, float height)
    {
        using var p = new GraphicsPath();
        using var font = new System.Drawing.FontFamily("Segoe UI");
        p.AddString(n > 999 ? $"{Math.Min(n / 1000, 99)}k" : $"{n}", font, (int)System.Drawing.FontStyle.Bold, 100, new PointF(0, 0), StringFormat.GenericTypographic);
        var b = p.GetBounds();
        var k = Math.Min(width / b.Width, height / b.Height);
        using var m = new Matrix(k, 0, 0, k, x - (b.X + b.Width / 2) * k, y - (b.Y + b.Height / 2) * k);
        p.Transform(m);
        using var w = new SolidBrush(White);
        g.FillPath(w, p);
    }
}

/// <summary>Образцы одного варианта в ряд: все состояния, в движении, пока видны.</summary>
public sealed class TraySamples : StackPanel
{
    private const int Side = 28;
    private int _frame;

    public TraySamples(TrayStyle style)
    {
        Orientation = Orientation.Horizontal;
        foreach (var (name, _) in TrayArt.Samples)
        {
            var i = new System.Windows.Controls.Image { Width = Side, Height = Side, Margin = new(0, 4, 14, 4), ToolTip = name };
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(i, System.Windows.Media.BitmapScalingMode.HighQuality);
            Children.Add(i);
        }
        void Show()
        {
            for (var i = 0; i < Children.Count; i++) ((System.Windows.Controls.Image)Children[i]).Source = TrayArt.Picture(style, TrayArt.Samples[i].At(_frame), _frame, Side * 2);
        }
        _frame = 9;
        Show();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = Tray.Step };
        timer.Tick += (_, _) => { _frame = (_frame + 1) % TrayArt.Loop; Show(); };
        Loaded += (_, _) => timer.Start();
        Unloaded += (_, _) => timer.Stop();
    }
}
