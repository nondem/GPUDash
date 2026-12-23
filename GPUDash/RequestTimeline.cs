namespace GPUDash;

internal sealed class RequestTimeline : Control
{
    private IReadOnlyList<RequestSample> requests = [];
    private DateTimeOffset now = DateTimeOffset.UtcNow;

    public RequestTimeline()
    {
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    public void Set(IReadOnlyList<RequestSample> samples, DateTimeOffset timestamp)
    {
        requests = samples;
        now = timestamp;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var left = Math.Max(Pixels(135), TextRenderer.MeasureText("00:00:00  proxy", Font).Width + Pixels(8));
        var right = Math.Max(left + 1, Width - Pixels(12));
        var start = now.AddMinutes(-10);
        using var text = new SolidBrush(ForeColor);
        using var grid = new Pen(SystemColors.ControlDark);
        using var proxy = new SolidBrush(SystemColors.Highlight);
        using var passive = new SolidBrush(SystemColors.GrayText);
        using var output = new Pen(DashboardTheme.Warning, 2 * DashboardSizing.Scale * DeviceDpi / 96f);
        var headerHeight = Math.Max(Pixels(24), Font.Height + Pixels(8));
        e.Graphics.DrawString("LAST 10 MINUTES", Font, text, Pixels(4), Pixels(2));
        e.Graphics.DrawString("−10m", Font, text, left, Pixels(2));
        e.Graphics.DrawString("now", Font, text, Math.Max(left, right - Pixels(28)), Pixels(2));
        const string legend = "Highlight: proxy   Gray: log   Amber: first output";
        if (right - left > TextRenderer.MeasureText(legend, Font).Width + Pixels(90))
            e.Graphics.DrawString(legend, Font, text, left + Pixels(55), Pixels(2));
        e.Graphics.DrawLine(grid, left, headerHeight - Pixels(4), right, headerHeight - Pixels(4));
        var row = 0;
        var rowHeight = Math.Max(Pixels(22), Font.Height + Pixels(4));
        foreach (var request in requests.Where(r => (r.CompletedAt ?? now) >= start).Take(Math.Max(0, (Height - headerHeight) / rowHeight)))
        {
            var y = headerHeight + row++ * rowHeight;
            var x1 = left + (float)(Math.Clamp((request.StartedAt - start).TotalSeconds / 600, 0, 1) * (right - left));
            var x2 = left + (float)(Math.Clamp(((request.CompletedAt ?? now) - start).TotalSeconds / 600, 0, 1) * (right - left));
            var label = $"{request.StartedAt.ToLocalTime():HH:mm:ss}  {(request.Source == "Proxy" ? "proxy" : "log")}";
            e.Graphics.DrawString(label, Font, text, Pixels(4), y);
            e.Graphics.FillRectangle(request.Source == "Proxy" ? proxy : passive, x1, y + Pixels(3), Math.Max(Pixels(2), x2 - x1), Pixels(9));
            if (request.FirstOutputMs is { } first)
            {
                var at = request.StartedAt.AddMilliseconds(first);
                var x = left + (float)(Math.Clamp((at - start).TotalSeconds / 600, 0, 1) * (right - left));
                e.Graphics.DrawLine(output, x, y + Pixels(1), x, y + Pixels(14));
            }
        }
    }

    private int Pixels(int pixels) => DashboardSizing.Pixels(pixels, DeviceDpi);
}
