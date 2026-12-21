using System.Drawing.Drawing2D;

namespace GPUDash;

internal sealed class MetricCard : Panel
{
    private readonly Label heading;
    private readonly Label value;
    private readonly Label detail;
    private double? fraction;
    private Color accent = Color.FromArgb(86, 211, 191);

    public MetricCard(string title)
    {
        BackColor = Color.FromArgb(25, 32, 48);
        Margin = new Padding(0, 0, 8, 0);
        DoubleBuffered = true;
        heading = new Label
        {
            Text = title.ToUpperInvariant(), ForeColor = Color.FromArgb(165, 181, 202),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold), AutoSize = false
        };
        value = new Label
        {
            Text = "—", ForeColor = Color.White,
            Font = new Font("Segoe UI", 17, FontStyle.Bold), AutoSize = false
        };
        detail = new Label
        {
            Text = "Waiting for telemetry", ForeColor = Color.FromArgb(176, 190, 207),
            Font = new Font("Segoe UI", 8.5f), AutoSize = false
        };
        Controls.AddRange([heading, value, detail]);
    }

    public void Set(string mainText, string detailText, double? availableFraction, HeadroomLevel level)
    {
        value.Text = mainText;
        detail.Text = detailText;
        fraction = availableFraction is >= 0 and <= 1 ? availableFraction : null;
        accent = level switch
        {
            HeadroomLevel.Critical => Color.FromArgb(255, 108, 116),
            HeadroomLevel.Low => Color.FromArgb(255, 194, 96),
            HeadroomLevel.Normal => Color.FromArgb(86, 211, 191),
            _ => Color.FromArgb(116, 130, 151)
        };
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        heading.SetBounds(14, 11, Math.Max(0, Width - 28), 22);
        value.SetBounds(14, 34, Math.Max(0, Width - 28), 37);
        detail.SetBounds(14, 74, Math.Max(0, Width - 28), Math.Max(0, Height - 96));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var bar = new Rectangle(14, Height - 12, Math.Max(0, Width - 28), 4);
        using var background = new SolidBrush(Color.FromArgb(54, 65, 82));
        using var foreground = new SolidBrush(accent);
        e.Graphics.FillRectangle(background, bar);
        if (fraction.HasValue)
            e.Graphics.FillRectangle(foreground, bar.X, bar.Y, (int)(bar.Width * fraction.Value), bar.Height);
    }
}

internal sealed class HistoryChart : Control
{
    private readonly List<(DateTimeOffset Time, double? Vram, double? Ram, double? Commit)> samples = new();
    private static readonly Color VramColor = Color.FromArgb(86, 211, 191);
    private static readonly Color RamColor = Color.FromArgb(166, 152, 255);
    private static readonly Color CommitColor = Color.FromArgb(255, 194, 96);

    public HistoryChart()
    {
        BackColor = Color.FromArgb(25, 32, 48);
        ForeColor = Color.FromArgb(176, 190, 207);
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
        using var grid = new Pen(Color.FromArgb(59, 71, 88));
        var left = 44;
        var top = 12;
        var right = Math.Max(left + 1, Width - 16);
        var bottom = Math.Max(top + 1, Height - 24);
        foreach (var percent in new[] { 100, 50, 0 })
        {
            var y = bottom - (bottom - top) * percent / 100f;
            e.Graphics.DrawLine(grid, left, y, right, y);
            e.Graphics.DrawString($"{percent}%", Font, text, 4, y - 8);
        }
        if (samples.Count == 0) return;
        var now = samples[^1].Time;
        var seconds = Math.Clamp((now - samples[0].Time).TotalSeconds, 30, 600);
        var start = now - TimeSpan.FromSeconds(seconds);
        e.Graphics.DrawString($"Last {TimeSpan.FromSeconds(seconds):mm\\:ss}", Font, text, left, bottom + 3);
        DrawSeries(e.Graphics, VramColor, s => s.Vram, start, seconds, left, top, right, bottom);
        DrawSeries(e.Graphics, RamColor, s => s.Ram, start, seconds, left, top, right, bottom);
        DrawSeries(e.Graphics, CommitColor, s => s.Commit, start, seconds, left, top, right, bottom);
    }

    private void DrawSeries(Graphics graphics, Color color,
        Func<(DateTimeOffset Time, double? Vram, double? Ram, double? Commit), double?> value,
        DateTimeOffset start, double seconds, int left, int top, int right, int bottom)
    {
        using var pen = new Pen(color, 2);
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
}
