using System.Drawing.Drawing2D;

namespace GPUDash;

internal static class DashboardSizing
{
    public const float Scale = 0.8f;

    public static Font SystemFont => SystemFonts.MessageBoxFont ??
        throw new InvalidOperationException("The Windows UI font is unavailable.");

    public static Font Font(float size, FontStyle style = FontStyle.Regular) =>
        new(SystemFont.FontFamily, size <= 9 ? SystemFont.SizeInPoints : size, style);

    public static int Pixels(int pixels, int deviceDpi) =>
        (int)Math.Round(pixels * Scale * deviceDpi / 96f);
}

internal static class DashboardTheme
{
    private static bool Dark => SystemColors.Window.GetBrightness() < 0.5f;
    public static Color Warning => SystemInformation.HighContrast ? SystemColors.WindowText :
        Dark ? Color.Gold : Color.DarkGoldenrod;
    public static Color Error => SystemInformation.HighContrast ? SystemColors.WindowText :
        Dark ? Color.LightCoral : Color.Firebrick;
}

internal sealed class MetricCard : Panel
{
    private readonly Label heading;
    private readonly Label value;
    private readonly Label detail;
    private readonly ToolTip textToolTip = new();
    private double? fraction;
    private Color accent = SystemColors.Highlight;

    public MetricCard(string title)
    {
        BackColor = SystemColors.Window;
        Margin = new Padding(0, 0, 8, 0);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        DoubleBuffered = true;
        heading = new Label
        {
            Text = title, ForeColor = SystemColors.WindowText,
            Font = DashboardSizing.Font(8.5f, FontStyle.Bold), AutoSize = false
        };
        value = new Label
        {
            Text = "—", ForeColor = SystemColors.WindowText,
            Font = DashboardSizing.Font(17, FontStyle.Bold), AutoSize = false, AutoEllipsis = true
        };
        detail = new Label
        {
            Text = "Waiting for telemetry", ForeColor = SystemColors.WindowText,
            Font = DashboardSizing.Font(8.5f), AutoSize = false, AutoEllipsis = true
        };
        Controls.AddRange([heading, value, detail]);
    }

    public void Set(string mainText, string detailText, double? availableFraction, HeadroomLevel level)
    {
        value.Text = mainText;
        detail.Text = detailText;
        textToolTip.SetToolTip(value, mainText);
        textToolTip.SetToolTip(detail, detailText);
        fraction = availableFraction is >= 0 and <= 1 ? availableFraction : null;
        accent = level switch
        {
            HeadroomLevel.Critical => DashboardTheme.Error,
            HeadroomLevel.Low => DashboardTheme.Warning,
            HeadroomLevel.Normal => SystemColors.Highlight,
            _ => SystemColors.GrayText
        };
        PerformLayout();
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var width = proposedSize.Width > 0 ? proposedSize.Width :
            TextRenderer.MeasureText(heading.Text, heading.Font).Width + Pixels(32);
        var textWidth = Math.Max(1, width - Pixels(32));
        var headingHeight = TextHeight(heading, textWidth);
        var detailHeight = Math.Min(TextHeight(detail, textWidth), LineHeight(detail) * 3);
        return new Size(width, Pixels(13) + headingHeight + Pixels(4) +
            Math.Max(value.Font.Height, TextRenderer.MeasureText(value.Text, value.Font).Height) + Pixels(4) +
            detailHeight + Pixels(22));
    }

    private static int TextHeight(Label label, int width) =>
        Math.Max(label.Font.Height, TextRenderer.MeasureText(label.Text, label.Font, new Size(width, int.MaxValue),
            TextFormatFlags.WordBreak).Height);

    private static int LineHeight(Label label) =>
        Math.Max(label.Font.Height, TextRenderer.MeasureText("Ag", label.Font).Height);

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        var textWidth = Math.Max(1, Width - Pixels(32));
        heading.SetBounds(Pixels(16), Pixels(13), textWidth, TextHeight(heading, textWidth));
        value.SetBounds(Pixels(16), heading.Bottom + Pixels(4), textWidth,
            Math.Max(value.Font.Height, TextRenderer.MeasureText(value.Text, value.Font).Height));
        detail.SetBounds(Pixels(16), value.Bottom + Pixels(4), textWidth,
            Math.Min(TextHeight(detail, textWidth), LineHeight(detail) * 3));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundedRect(new Rectangle(0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1)), Pixels(9));
        using var cardBackground = new SolidBrush(BackColor);
        e.Graphics.FillPath(cardBackground, path);
        using var border = new Pen(SystemColors.ControlDark);
        e.Graphics.DrawPath(border, path);
        var bar = new Rectangle(Pixels(16), Height - Pixels(14), Math.Max(0, Width - Pixels(32)), Pixels(4));
        using var barBackground = new SolidBrush(SystemColors.Control);
        using var foreground = new SolidBrush(accent);
        e.Graphics.FillRectangle(barBackground, bar);
        if (fraction.HasValue)
            e.Graphics.FillRectangle(foreground, bar.X, bar.Y, (int)(bar.Width * fraction.Value), bar.Height);
    }

    private int Pixels(int pixels) => DashboardSizing.Pixels(pixels, DeviceDpi);

    protected override void Dispose(bool disposing)
    {
        if (disposing) textToolTip.Dispose();
        base.Dispose(disposing);
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class HistoryChart : Control
{
    private readonly List<(DateTimeOffset Time, double? Vram, double? Ram, double? Commit)> samples = new();
    internal static Color VramColor => SystemColors.Highlight;
    internal static Color RamColor => SystemInformation.HighContrast ? SystemColors.WindowText : Color.MediumPurple;
    internal static Color CommitColor => DashboardTheme.Warning;

    public HistoryChart()
    {
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    public void Add(DateTimeOffset time, double? vram, double? ram, double? commit)
    {
        samples.Add((time, Valid(vram), Valid(ram), Valid(commit)));
        samples.RemoveAll(sample => time - sample.Time > TimeSpan.FromMinutes(10));
        Invalidate();
    }

    public void Clear()
    {
        samples.Clear();
        Invalidate();
    }

    private static double? Valid(double? value) => value is >= 0 and <= 100 ? value : null;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var text = new SolidBrush(ForeColor);
        using var grid = new Pen(SystemColors.ControlDark);
        var labelSize = e.Graphics.MeasureString("100%", Font);
        var labelHeight = (int)Math.Ceiling(labelSize.Height);
        var left = (int)Math.Ceiling(labelSize.Width) + Pixels(12);
        var top = labelHeight / 2 + Pixels(6);
        var right = Math.Max(left + 1, Width - Pixels(16));
        var bottom = Math.Max(top + 1, Height - labelHeight * 2 - Pixels(8));
        foreach (var percent in new[] { 100, 50, 0 })
        {
            var y = bottom - (bottom - top) * percent / 100f;
            e.Graphics.DrawLine(grid, left, y, right, y);
            e.Graphics.DrawString($"{percent}%", Font, text, Pixels(4), y - labelSize.Height / 2);
        }

        if (samples.Count == 0) return;
        var now = samples[^1].Time;
        var seconds = Math.Clamp((now - samples[0].Time).TotalSeconds, 30, 600);
        var start = now - TimeSpan.FromSeconds(seconds);
        e.Graphics.DrawString($"Last {TimeSpan.FromSeconds(seconds):mm\\:ss}", Font, text, left,
            bottom + labelHeight / 2 + Pixels(4));
        DrawSeries(e.Graphics, VramColor, s => s.Vram, start, seconds, left, top, right, bottom);
        DrawSeries(e.Graphics, RamColor, s => s.Ram, start, seconds, left, top, right, bottom);
        DrawSeries(e.Graphics, CommitColor, s => s.Commit, start, seconds, left, top, right, bottom);
    }

    private void DrawSeries(Graphics graphics, Color color,
        Func<(DateTimeOffset Time, double? Vram, double? Ram, double? Commit), double?> value,
        DateTimeOffset start, double seconds, int left, int top, int right, int bottom)
    {
        using var pen = new Pen(color, 2 * DashboardSizing.Scale * DeviceDpi / 96f);
        PointF? previous = null;
        DateTimeOffset? previousTime = null;
        foreach (var sample in samples)
        {
            var reading = value(sample);
            if (sample.Time < start || reading is null)
            {
                previous = null;
                previousTime = null;
                continue;
            }
            var point = new PointF(left + (float)((sample.Time - start).TotalSeconds / seconds * (right - left)),
                bottom - (float)(reading.Value / 100 * (bottom - top)));
            if (previous.HasValue && sample.Time - previousTime <= TimeSpan.FromSeconds(6))
                graphics.DrawLine(pen, previous.Value, point);
            previous = point;
            previousTime = sample.Time;
        }
    }

    private int Pixels(int pixels) => DashboardSizing.Pixels(pixels, DeviceDpi);
}
