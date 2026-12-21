namespace GPUDash;

internal sealed class RequestTimeline : Control
{
    private IReadOnlyList<RequestSample> requests = [];
    private DateTimeOffset now = DateTimeOffset.UtcNow;

    public RequestTimeline()
    {
        BackColor = Color.FromArgb(25, 32, 48);
        ForeColor = Color.FromArgb(176, 190, 207);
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
        var left = 135;
        var right = Math.Max(left + 1, Width - 12);
        var start = now.AddMinutes(-10);
        using var text = new SolidBrush(ForeColor);
        using var grid = new Pen(Color.FromArgb(48, 61, 77));
        using var proxy = new SolidBrush(Color.FromArgb(86, 211, 191));
        using var passive = new SolidBrush(Color.FromArgb(133, 149, 172));
        using var output = new Pen(Color.FromArgb(255, 194, 96), 2);
        e.Graphics.DrawString("LAST 10 MINUTES", Font, text, 4, 2);
        e.Graphics.DrawString("−10m", Font, text, left, 2);
        e.Graphics.DrawString("now", Font, text, Math.Max(left, right - 28), 2);
        if (right - left > 350)
            e.Graphics.DrawString("Teal: proxy   Gray: log   Amber: first output", Font, text, left + 55, 2);
        e.Graphics.DrawLine(grid, left, 20, right, 20);
        var row = 0;
        foreach (var request in requests.Where(r => (r.CompletedAt ?? now) >= start).Take(Math.Max(0, (Height - 24) / 22)))
        {
            var y = 24 + row++ * 22;
            var x1 = left + (float)(Math.Clamp((request.StartedAt - start).TotalSeconds / 600, 0, 1) * (right - left));
            var x2 = left + (float)(Math.Clamp(((request.CompletedAt ?? now) - start).TotalSeconds / 600, 0, 1) * (right - left));
            var label = $"{request.StartedAt.ToLocalTime():HH:mm:ss}  {(request.Source == "Proxy" ? "proxy" : "log")}";
            e.Graphics.DrawString(label, Font, text, 4, y);
            e.Graphics.FillRectangle(request.Source == "Proxy" ? proxy : passive, x1, y + 3, Math.Max(2, x2 - x1), 9);
            if (request.FirstOutputMs is { } first)
            {
                var at = request.StartedAt.AddMilliseconds(first);
                var x = left + (float)(Math.Clamp((at - start).TotalSeconds / 600, 0, 1) * (right - left));
                e.Graphics.DrawLine(output, x, y + 1, x, y + 14);
            }
        }
    }
}
