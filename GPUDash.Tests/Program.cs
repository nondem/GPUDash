using System.Net;
using System.Text.Json;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using GPUDash;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

if (args.Contains("--test-child"))
{
    await Task.Delay(3000);
    Environment.Exit(7);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

Exception? uiFailure = null;
var uiThread = new Thread(() =>
{
    try
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetColorMode(SystemColorMode.System);
        using var form = new Form1();
        Check(form.Font.FontFamily.Equals(DashboardSizing.SystemFont.FontFamily),
            $"The dashboard must use the host's readable Windows UI font: {form.Font}, system {DashboardSizing.SystemFont}, DPI {form.DeviceDpi}.");
        var root = (TableLayoutPanel)form.Controls[0];
        var tabs = (TabControl)root.GetControlFromPosition(0, 3)!;
        var pages = tabs.TabPages.Cast<TabPage>().ToArray();
        Check(pages.Select(page => page.Text).SequenceEqual(new[]
            { "Agent process", "Requests", "Models", "NVIDIA GPUs", "Ollama processes", "GPU processes" }),
            "The native tabs must retain every dashboard page in its original order.");
        var footerLayout = (TableLayoutPanel)root.GetControlFromPosition(0, 4)!;
        var footerStatus = footerLayout.Controls.OfType<Label>().Single();
        footerStatus.Text = "Updated 17:11:46   |   Local log: C:\\" + new string('x', 500) + ".jsonl";
        var cards = root.GetControlFromPosition(0, 1)!.Controls.OfType<MetricCard>().ToArray();
        foreach (var card in cards)
            card.Set("22.18 GiB", "NVIDIA GeForce RTX 3090 - 1.82 GiB used / 24.00 GiB", 0.92, HeadroomLevel.Normal);
        var initialSize = form.Size;
        foreach (var size in new[] { initialSize, form.MinimumSize, new Size(1, 1), initialSize + new Size(200, 100) })
        {
            form.Size = size;
            form.PerformLayout();
            root.PerformLayout();
            footerLayout.PerformLayout();
            Check(form.Width >= form.MinimumSize.Width && form.Height >= form.MinimumSize.Height,
                "The window must enforce its measured minimum size.");
            Check(footerLayout.Bottom <= root.ClientSize.Height - root.Padding.Bottom,
                "The entire footer must stay inside the dashboard.");
            Check(footerStatus.AutoEllipsis && !footerStatus.AutoSize &&
                footerStatus.Height < footerStatus.Font.Height * 2,
                "Long footer messages must remain a single ellipsized line.");
            foreach (var button in footerLayout.Controls.OfType<Button>())
            {
                Check(button.Width >= button.PreferredSize.Width && button.Height >= button.PreferredSize.Height &&
                    button.Right <= footerLayout.ClientSize.Width && button.Bottom <= footerLayout.ClientSize.Height,
                    $"The {button.Text} footer button must fit without clipping.");
                Check(button.FlatStyle == FlatStyle.System && button.UseVisualStyleBackColor &&
                    button.Font.FontFamily.Equals(DashboardSizing.SystemFont.FontFamily),
                    "Footer actions must use native Windows button rendering and fonts.");
            }
            var header = (TableLayoutPanel)root.GetControlFromPosition(0, 0)!;
            var title = header.GetControlFromPosition(0, 0)!;
            var subtitle = header.GetControlFromPosition(0, 1)!;
            Check(title.Bottom <= subtitle.Top && subtitle.Bottom <= header.Height,
                "The title and subtitle must occupy separate, fully visible rows.");
            Check(root.GetControlFromPosition(0, 2)!.Height >= (int)(144 * form.DeviceDpi / 96f) &&
                tabs.Height >= (int)(192 * form.DeviceDpi / 96f),
                "The minimum window size must preserve usable chart and tab heights.");
            Check(tabs.GetTabRect(pages.Length - 1).Right <= tabs.ClientSize.Width,
                "Every native tab must fit at the minimum window width.");
            foreach (var card in cards)
            {
                card.PerformLayout();
                var labels = card.Controls.Cast<Control>().ToArray();
                Check(labels.All(label =>
                    label.Left >= 0 && label.Right <= card.Width && label.Bottom <= card.Height &&
                    label.Height >= label.Font.Height),
                    $"Metric text must remain inside each compact card without vertical clipping: {card.Size}; " +
                    string.Join("; ", card.Controls.Cast<Control>().Select(label =>
                        $"{label.Text}: {label.Bounds}, font height {label.Font.Height}")));
                Check(labels[0].Bottom <= labels[1].Top && labels[1].Bottom <= labels[2].Top &&
                    labels[2].Bottom < card.Height - DashboardSizing.Pixels(14, card.DeviceDpi),
                    "Metric headings, values, details, and progress bars must not overlap.");
                Check(labels[2].Height >= TextRenderer.MeasureText(labels[2].Text, labels[2].Font,
                    new Size(labels[2].Width, int.MaxValue), TextFormatFlags.WordBreak).Height,
                    $"Normal telemetry details must be fully visible, including wrapped lines: " +
                    $"{labels[2].Bounds}, {labels[2].Font.Size}pt at {card.DeviceDpi} DPI, preferred " +
                    $"{TextRenderer.MeasureText(labels[2].Text, labels[2].Font, new Size(labels[2].Width, int.MaxValue), TextFormatFlags.WordBreak)}.");
            }
        }
        using (var dashboardImage = new Bitmap(root.Width, root.Height))
            root.DrawToBitmap(dashboardImage, new Rectangle(Point.Empty, dashboardImage.Size));
        var previousMinimum = form.MinimumSize;
        var logButton = footerLayout.Controls.OfType<Button>().First();
        using var largerFont = new Font(logButton.Font.FontFamily, 24, FontStyle.Bold);
        foreach (var button in footerLayout.Controls.OfType<Button>())
            button.Font = largerFont;
        root.PerformLayout();
        Check(form.MinimumSize.Width > previousMinimum.Width && form.MinimumSize.Height > previousMinimum.Height,
            $"The minimum size must grow when footer controls need more space: {previousMinimum} -> {form.MinimumSize}; " +
            $"footer preferred {footerLayout.PreferredSize}, button preferred {logButton.PreferredSize}.");
        Check(logButton.Height >= logButton.PreferredSize.Height && logButton.Bottom <= footerLayout.ClientSize.Height,
            "The footer row must grow to fit larger controls.");
        for (var i = 0; i < pages.Length; i++)
        {
            tabs.SelectedIndex = i;
            Check(pages.All(page => page.Parent == tabs && !page.IsDisposed && page.Controls.Count == 1),
                "Switching native tabs must retain each existing dashboard page.");
        }
        var footerButtons = footerLayout.Controls.OfType<Button>().Select(b => b.Text).ToArray();
        Check(footerButtons.Contains("Open log folder") && footerButtons.Contains("View logs"),
            "The footer must offer both the log folder and the log viewer.");
        tabs.Size = new Size(950, 300);
        using var rendered = new Bitmap(950, 300);
        tabs.DrawToBitmap(rendered, new Rectangle(0, 0, rendered.Width, rendered.Height));
        foreach (var mode in new[] { SystemColorMode.Classic, SystemColorMode.Dark })
        {
            Application.SetColorMode(mode);
            using var themedForm = new Form1();
            var themedRoot = (TableLayoutPanel)themedForm.Controls[0];
            Check(themedForm.BackColor == SystemColors.Control && themedForm.ForeColor == SystemColors.ControlText,
                $"The {mode} dashboard must use Windows system colors.");
            foreach (var card in themedRoot.GetControlFromPosition(0, 1)!.Controls.OfType<MetricCard>())
                Check(card.BackColor == SystemColors.Window &&
                    card.Controls.OfType<Label>().All(label => label.ForeColor == SystemColors.WindowText),
                    $"Metric cards must remain readable with the {mode} Windows palette.");
            themedForm.Size = themedForm.MinimumSize;
            using var themedImage = new Bitmap(themedRoot.Width, themedRoot.Height);
            themedRoot.DrawToBitmap(themedImage, new Rectangle(Point.Empty, themedImage.Size));
        }
        Application.SetColorMode(SystemColorMode.System);
        using var oversizedForm = new Form1();
        var oversizedRoot = (TableLayoutPanel)oversizedForm.Controls[0];
        var oversizedFooter = (TableLayoutPanel)oversizedRoot.GetControlFromPosition(0, 4)!;
        using var accessibilityFont = new Font(DashboardSizing.SystemFont.FontFamily, 144);
        foreach (var button in oversizedFooter.Controls.OfType<Button>())
            button.Font = accessibilityFont;
        oversizedRoot.PerformLayout();
        oversizedForm.Size = oversizedForm.MinimumSize;
        // Native scrolling requires created controls, but the test should not show a telemetry window.
        typeof(Control).GetMethod("CreateControl", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(bool)], null)!.Invoke(oversizedForm, [true]);
        oversizedForm.PerformLayout();
        var area = Screen.FromControl(oversizedForm).WorkingArea;
        Check(oversizedForm.MinimumSize.Width <= area.Width && oversizedForm.MinimumSize.Height <= area.Height,
            "The minimum window size must never exceed the display working area.");
        Check(oversizedForm.AutoScroll && oversizedRoot.Width > oversizedForm.ClientSize.Width &&
            oversizedForm.AutoScrollMinSize.Width >= oversizedRoot.Width,
            $"Controls larger than the display must remain reachable through native scrolling: " +
            $"area {area.Size}, root {oversizedRoot.Size}, client {oversizedForm.ClientSize}, scroll {oversizedForm.AutoScrollMinSize}.");
        oversizedForm.AutoScrollPosition = new Point(oversizedForm.AutoScrollMinSize.Width, 0);
        oversizedForm.PerformLayout();
        oversizedRoot.PerformLayout();
        Check(oversizedForm.AutoScrollPosition.X < 0,
            $"The native horizontal scrollbar must allow reaching the rightmost actions: " +
            $"position {oversizedForm.AutoScrollPosition}, display {oversizedForm.DisplayRectangle}, " +
            $"scrollbar visible {oversizedForm.HorizontalScroll.Visible}, root {oversizedRoot.Bounds}.");
    }
    catch (Exception ex) { uiFailure = ex; }
});
uiThread.SetApartmentState(ApartmentState.STA);
uiThread.Start();
uiThread.Join();
if (uiFailure is not null) throw new InvalidOperationException("Dashboard tab smoke test failed.", uiFailure);

Check(OllamaLogReader.TryParse("[GIN] 2026/12/19 - 20:00:00 | 200 |  1m2.5s | 127.0.0.1 | POST \"/api/chat\"",
        out var logged) && logged.Path == "/api/chat" && logged.DurationMs == 62500 && logged.Status == 200,
    "Ollama access logs must retain the request path, status and elapsed time.");
Check(!OllamaLogReader.TryParse("[GIN] 2026/12/19 - 20:00:00 | 200 | 5ms | 127.0.0.1 | GET \"/api/ps\"", out _) &&
      !OllamaLogReader.TryParse("unrelated log containing private text", out _),
    "Non-inference and unrelated log lines must not be captured.");
var passiveFile = Path.Combine(Path.GetTempPath(), $"gpudash-log-{Guid.NewGuid():N}.log");
try
{
    await File.WriteAllTextAsync(passiveFile, "[GIN] 2026/12/19 - 20:00:00 | 200 | 5ms | x | POST \"/api/chat\"\n");
    var passiveMonitor = new RequestMonitor();
    var reader = new OllamaLogReader(passiveFile, passiveMonitor);
    Check(reader.Read() is null && passiveMonitor.Snapshot().Length == 0, "Passive monitoring must start at the end of the log.");
    await File.AppendAllTextAsync(passiveFile, "[GIN] 2026/12/19 - 20:00:01 | 503 | 250µs | x | POST \"/api/generate\"");
    Check(reader.Read() is null && passiveMonitor.Snapshot().Length == 0, "Partial log lines must not be treated as complete.");
    await File.AppendAllTextAsync(passiveFile, "\n");
    Check(reader.Read() is null && passiveMonitor.Snapshot() is [{ Path: "/api/generate", HttpStatus: 503 }],
        "Completed inference log lines must be observed exactly once.");
    Check(reader.Read() is null && passiveMonitor.Snapshot().Length == 1, "Log reads must not duplicate entries.");
    await File.AppendAllTextAsync(passiveFile, "[GIN] unknown format POST \"/api/chat\"\n");
    Check(reader.Read()?.Contains("Unrecognized") == true, "Unrecognized inference access logs must be reported.");
}
finally { File.Delete(passiveFile); }

var incompleteMonitor = new RequestMonitor();
var incompleteId = incompleteMonitor.Start("Proxy", "/api/chat", DateTimeOffset.UtcNow);
using (var observer = new ResponseObserver(incompleteMonitor, incompleteId, Stopwatch.GetTimestamp(), "application/x-ndjson", false))
{
    observer.Append(Encoding.UTF8.GetBytes("{\"message\":{\"content\":\"private test text\"},\"done\":false}\n"));
    observer.Finish();
}
var incomplete = incompleteMonitor.Snapshot().Single();
Check(incomplete.MetricNote?.Contains("without a completion marker") == true &&
      !JsonSerializer.Serialize(incomplete).Contains("private test text"),
    "Incomplete streams must be flagged without retaining response content.");
var compressedId = incompleteMonitor.Start("Proxy", "/api/chat", DateTimeOffset.UtcNow);
using (var observer = new ResponseObserver(incompleteMonitor, compressedId, Stopwatch.GetTimestamp(), "application/json", true))
    observer.Finish();
Check(incompleteMonitor.Snapshot().Single(r => r.Id == compressedId).MetricNote?.Contains("Compressed") == true,
    "Compressed responses must explicitly report unavailable metrics.");

var mockBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
mockBuilder.Logging.ClearProviders();
mockBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
await using (var mock = mockBuilder.Build())
{
    var releaseStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    string? forwardedBody = null;
    string? forwardedQuery = null;
    mock.Run(async context =>
    {
        using var bodyReader = new StreamReader(context.Request.Body);
        forwardedBody = await bodyReader.ReadToEndAsync();
        forwardedQuery = context.Request.QueryString.Value;
        if (context.Request.Path == "/api/chat")
        {
            context.Response.ContentType = "application/x-ndjson";
            await context.Response.WriteAsync("{\"model\":\"test-model\",\"message\":{\"content\":\"hi\"},\"done\":false}\n");
            await context.Response.Body.FlushAsync();
            await releaseStream.Task;
            await context.Response.WriteAsync("{\"done\":true,\"done_reason\":\"length\",\"eval_count\":20,\"eval_duration\":2000000000,\"load_duration\":500000000}\n");
        }
        else if (context.Request.Path == "/api/generate" && forwardedBody == "{\"wait\":true}")
        {
            context.Response.ContentType = "application/x-ndjson";
            await context.Response.WriteAsync("{\"response\":\"first\",\"done\":false}\n");
            await context.Response.Body.FlushAsync();
            try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        }
        else if (context.Request.Path == "/v1/chat/completions")
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\n");
            await context.Response.WriteAsync("data: {\"choices\":[],\"usage\":{\"completion_tokens\":9}}\n\n");
            await context.Response.WriteAsync("data: [DONE]\n\n");
        }
        else
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"response\":\"hello\",\"done\":true,\"eval_count\":4,\"eval_duration\":1000000000}");
        }
    });
    await mock.StartAsync();
    var mockAddress = mock.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using (var occupiedProxy = new OllamaProxy(new RequestMonitor(), new Uri(mockAddress).Port, new Uri(mockAddress)))
    {
        var failed = false;
        try { await occupiedProxy.StartAsync(CancellationToken.None); }
        catch (IOException) { failed = true; }
        Check(failed && occupiedProxy.Address is null, "A proxy port conflict must surface an error without claiming to listen.");
    }
    var proxyMonitor = new RequestMonitor();
    using var proxyTest = new OllamaProxy(proxyMonitor, 0, new Uri(mockAddress));
    await proxyTest.StartAsync(CancellationToken.None);
    using var proxyClient = new HttpClient { BaseAddress = new Uri(proxyTest.Address!) };
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat?test=1")
    {
        Content = new StringContent("{\"model\":\"test\"}", Encoding.UTF8, "application/json")
    };
    using var response = await proxyClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    await using var stream = await response.Content.ReadAsStreamAsync();
    using var responseReader = new StreamReader(stream);
    using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var firstLine = await responseReader.ReadLineAsync(readTimeout.Token);
    Check(firstLine?.Contains("\"hi\"") == true && !releaseStream.Task.IsCompleted,
        "The proxy must forward streaming output before the upstream response completes.");
    Check(SpinWait.SpinUntil(() => proxyMonitor.Snapshot().Any(r =>
            r.Path == "/api/chat" && r.FirstOutputMs is >= 0 && r.LastOutputAt is not null && r.CompletedAt is null), 2000),
        "Streaming progress must be available while the request is still running.");
    releaseStream.SetResult();
    var remaining = await responseReader.ReadToEndAsync();
    Check(remaining.Contains("\"eval_count\":20") && forwardedBody == "{\"model\":\"test\"}" && forwardedQuery == "?test=1",
        "The proxy must forward request and response bodies unchanged.");
    var proxied = proxyMonitor.Snapshot().Single();
    Check(proxied.FirstOutputMs is >= 0 && proxied.TokensPerSecond == 10 && proxied.OutputTokens == 20 &&
          proxied.LoadMs == 500 && proxied.HttpStatus == 200 && proxied.State == "HTTP ended" &&
          proxied.Model == "test-model" && proxied.FinishReason == "length",
        "Streaming response timing and Ollama-reported token metrics must be recorded.");
    using var nonStream = await proxyClient.PostAsync("/api/generate", new StringContent("{}", Encoding.UTF8, "application/json"));
    await nonStream.Content.ReadAsStringAsync();
    var nonStreamSample = proxyMonitor.Snapshot().Single(r => r.Path == "/api/generate");
    Check(nonStreamSample.FirstOutputMs is null && nonStreamSample.TokensPerSecond == 4,
        "Non-streaming responses must not invent a first-token time.");
    using var sseResponse = await proxyClient.PostAsync("/v1/chat/completions", new StringContent("{}", Encoding.UTF8, "application/json"));
    var sseBody = await sseResponse.Content.ReadAsStringAsync();
    var sseSample = proxyMonitor.Snapshot().Single(r => r.Path == "/v1/chat/completions");
    Check(sseBody.Contains("data: [DONE]") && sseSample.FirstOutputMs is >= 0 &&
          sseSample.OutputTokens == 9 && sseSample.TokensPerSecond is null,
        "OpenAI-style streaming must preserve SSE and only report token metrics supplied by the response.");
    using var unsafeOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/chat");
    unsafeOrigin.Headers.Add("Origin", "https://example.com");
    using var rejected = await proxyClient.SendAsync(unsafeOrigin);
    Check(rejected.StatusCode == HttpStatusCode.Forbidden, "The proxy must reject non-local browser origins.");
    using var waitRequest = new HttpRequestMessage(HttpMethod.Post, "/api/generate")
    {
        Content = new StringContent("{\"wait\":true}", Encoding.UTF8, "application/json")
    };
    using var waiting = await proxyClient.SendAsync(waitRequest, HttpCompletionOption.ResponseHeadersRead);
    await using var waitingStream = await waiting.Content.ReadAsStreamAsync();
    using var waitingReader = new StreamReader(waitingStream);
    Check((await waitingReader.ReadLineAsync(readTimeout.Token))?.Contains("\"first\"") == true,
        "An in-flight response must reach the client.");
    await proxyTest.StopAsync();
    Check(proxyMonitor.Snapshot().Any(r => r.Path == "/api/generate" && r.State == "Canceled"),
        "Stopping the proxy must cancel and record in-flight requests.");
    await proxyTest.StartAsync(CancellationToken.None);
    using var restartedClient = new HttpClient { BaseAddress = new Uri(proxyTest.Address!) };
    await mock.StopAsync();
    using var offlineResponse = await restartedClient.PostAsync("/api/generate", new StringContent("{}", Encoding.UTF8, "application/json"));
    Check(offlineResponse.StatusCode == HttpStatusCode.BadGateway &&
          proxyMonitor.Snapshot().Any(r => r.Path == "/api/generate" && r.State == "Connection error" && r.HttpStatus == 502),
        "An unavailable Ollama server must produce a visible proxy error.");
    await proxyTest.StopAsync();
}

var gpus = NvidiaTelemetry.ParseGpus(
    "GPU-a, \"GPU, One\", 24576, 8192, 16384, 25, 90, 50, 100.5, 200, 350, 1800, 2400\n" +
    "GPU-b, GPU Two, [N/A], [N/A], [N/A], [N/A], [N/A], [N/A], [N/A], [N/A], [N/A], [N/A], [N/A]\n");
Check(gpus.Count == 2 && gpus[0].Id != gpus[1].Id && gpus[0].Name == "GPU, One",
    "GPU UUIDs and quoted names must remain distinct.");
Check(gpus[0].TotalMiB == 24576 && gpus[0].FreeMiB == 16384 && gpus[1].TotalMiB is null,
    "GPU memory values and unavailable fields must be preserved.");
Check(gpus[0].PowerLimitW == 200 && gpus[0].DefaultPowerLimitW == 350 && gpus[1].PowerLimitW is null,
    "GPU power limit values and unavailable fields must be preserved.");
Check(gpus[0].SmClockMhz == 1800 && gpus[0].MaxSmClockMhz == 2400 && gpus[0].MemoryUtilization == 90 &&
      gpus[1].SmClockMhz is null,
    "GPU clock and memory-bandwidth values and unavailable fields must be preserved.");
Throws<FormatException>(() => NvidiaTelemetry.ParseGpus("GPU-a, missing fields"));

Check(PowerStateTelemetry.ClassifyWattProfile(390, 350) == WattProfile.Max &&
      PowerStateTelemetry.ClassifyWattProfile(200, 350) == WattProfile.Medium &&
      PowerStateTelemetry.ClassifyWattProfile(125, 350) == WattProfile.Low &&
      PowerStateTelemetry.ClassifyWattProfile(180, 350) == WattProfile.Capped &&
      PowerStateTelemetry.ClassifyWattProfile(null, 350) == WattProfile.Unknown,
    "Watt profile classification must match the Toggle-GpuPower profiles.");
var powerConfig = "[Startup]\nPowerLimit=100\nCoreClkBoost=-250000\nVFCurve=1\n[Defaults]\nPowerLimit=51\nCoreClkBoost=0\nVFCurve=2\n";
var powerState = PowerStateTelemetry.Build(gpus[0], powerConfig);
Check(powerState.UndervoltActive && powerState.CoreClkOffsetMhz == -250 && powerState.CustomVfCurve &&
      powerState.AfterburnerPowerLimitPercent == 100 && powerState.WattProfile == WattProfile.Medium,
    "Afterburner undervolt, curve, and power cap state must be detected.");
var stockState = PowerStateTelemetry.Build(gpus[0], "[Startup]\nPowerLimit=51\nCoreClkBoost=0\nVFCurve=2\n[Defaults]\nPowerLimit=51\nCoreClkBoost=0\nVFCurve=2\n");
Check(!stockState.UndervoltActive && !stockState.CustomVfCurve && stockState.AfterburnerPowerLimitPercent is null,
    "Stock Afterburner settings must not be reported as an undervolt.");

var processes = NvidiaTelemetry.ParseProcesses(
    "GPU-a, 123, C:\\apps\\runner.exe, [N/A]\nGPU-b, 456, C:\\apps\\runner.exe, 512\n");
Check(processes.Count == 2 && processes[0].GpuId != processes[1].GpuId &&
      processes[0].UsedMiB is null && processes[1].UsedMiB == 512,
    "Process memory must retain its GPU identity and unavailable state.");
Throws<FormatException>(() => NvidiaTelemetry.ParseProcesses("GPU-a, not-a-pid, runner, 100"));

using var document = JsonDocument.Parse("""
    {"models":[{"name":"example","context_length":65536,"size":1000,"size_vram":700,"expires_at":"2026-12-19T17:00:00Z",
    "details":{"quantization_level":"Q4"}},{"name":"older-server"}]}
    """);
var models = OllamaTelemetry.ParseModels(document.RootElement);
Check(models.Count == 2 && models[0].ContextLength == 65536 && models[0].VramBytes == 700 &&
      models[0].ExpiresAt == DateTimeOffset.Parse("2026-12-19T17:00:00Z") &&
      models[1].ContextLength is null && models[1].VramBytes is null && models[1].ExpiresAt is null,
    "Ollama values and missing fields must be distinguished.");
using var invalid = JsonDocument.Parse("""{"models":{}}""");
Throws<FormatException>(() => OllamaTelemetry.ParseModels(invalid.RootElement));

using var http = new HttpClient(new StubHandler());
var ollama = new OllamaTelemetry(http);
var result = await ollama.ReadModelsAsync(CancellationToken.None);
Check(result.Value?.Count == 0 && result.Error is null && result.DurationMs >= 0,
    "An empty connected Ollama must not appear disconnected and its metadata request must be timed.");
using var offlineHttp = new HttpClient(new StubHandler(offline: true));
var offline = await new OllamaTelemetry(offlineHttp).ReadModelsAsync(CancellationToken.None);
Check(offline.Value is null && offline.Error is not null, "A disconnected Ollama must be reported as unavailable.");
using var badHttp = new HttpClient(new StubHandler(content: """{"models":{}}"""));
var badResponse = await new OllamaTelemetry(badHttp).ReadModelsAsync(CancellationToken.None);
Check(badResponse.Value is null && badResponse.Error is not null, "Invalid Ollama responses must be reported.");

Check(Diagnostics.Headroom(null, 24) == HeadroomLevel.Unknown &&
      Diagnostics.Headroom(25, 24) == HeadroomLevel.Unknown &&
      Diagnostics.Headroom(3, 24) == HeadroomLevel.Normal &&
      Diagnostics.Headroom(2.4, 24) == HeadroomLevel.Low &&
      Diagnostics.Headroom(1.2, 24) == HeadroomLevel.Critical &&
      Diagnostics.Headroom(0.5, 64) == HeadroomLevel.Critical,
    "Headroom thresholds and invalid readings must be distinguished.");
Check(Diagnostics.ModelNotInVramGiB(new ModelSample("x", null, null, 2L << 30, 1L << 30)) == 1 &&
      Diagnostics.ModelNotInVramGiB(new ModelSample("x", null, null, 1, 2)) is null &&
      Diagnostics.ModelNotInVramGiB(new ModelSample("x", null, null, 1, null)) is null,
    "Model size arithmetic must not invent values.");
Check(SystemTelemetry.CalculateCpu((100, 400, 200), (150, 500, 300)) == 75 &&
      SystemTelemetry.CalculateCpu((100, 400, 200), (99, 500, 300)) is null &&
      SystemTelemetry.CalculateProcessCpu(TimeSpan.Zero, TimeSpan.FromSeconds(1), 2, 4) == 12.5 &&
      SystemTelemetry.CalculateProcessCpu(TimeSpan.Zero, TimeSpan.FromSeconds(1), 0, 4) is null,
    "CPU deltas must use elapsed time and logical CPU count.");

const string crashEvent = """
    <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
      <System><EventID>1000</EventID><TimeCreated SystemTime="2026-12-19T17:00:00Z"/></System>
      <EventData><Data Name="AppName">runner.exe</Data><Data Name="ProcessId">0x7b</Data>
        <Data Name="ProcessCreationTime">0x1234</Data><Data Name="ExceptionCode">0xc0000005</Data>
        <Data Name="ModuleName">runtime.dll</Data></EventData>
    </Event>
    """;
var matchedCrash = AgentTelemetry.ParseEvent(crashEvent, 123, "runner", 0x1234);
Check(matchedCrash is { EventId: 1000, ExceptionCode: "0xc0000005", Module: "runtime.dll" } &&
      AgentTelemetry.ParseEvent(crashEvent, 124, "runner", 0x1234) is null &&
      AgentTelemetry.ParseEvent(crashEvent, 123, "runner", 0x1235) is null &&
      AgentTelemetry.ParseEvent(crashEvent, 123, "other", 0x1234) is null,
    "Windows crash events must match the process ID, creation time and name.");
var hangEvent = crashEvent.Replace("<EventID>1000</EventID>", "<EventID>1002</EventID>")
    .Replace("ProcessCreationTime", "StartTime")
    .Replace("ExceptionCode", "HangType");
Check(AgentTelemetry.ParseEvent(hangEvent, 123, "runner", 0x1234) is { EventId: 1002, HangType: "0xc0000005" },
    "Windows hang reports must use their start-time field.");

var childStart = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
if (Path.GetFileNameWithoutExtension(childStart.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    childStart.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
childStart.ArgumentList.Add("--test-child");
AgentObservation? capturedAgent = null;
using (var child = Process.Start(childStart) ?? throw new InvalidOperationException("Could not start test child."))
using (var agent = new AgentTelemetry())
{
    var tracking = agent.Track(child.Id);
    Check(tracking.Value?.Id == child.Id && tracking.Error is null, $"Could not track test child: {tracking.Error}");
    var observed = agent.Read();
    capturedAgent = observed;
    Check(observed?.Process is { HasExited: false, WorkingSetBytes: > 0, PrivateBytes: > 0 },
        "A running selected process must expose its memory.");
    if (args.Contains("--live"))
        Check(observed?.EventLogError is null, $"The live Windows crash/hang event query failed: {observed?.EventLogError}");
    await child.WaitForExitAsync();
    var ended = agent.Read();
    Check(ended?.Process is { HasExited: true, ExitCode: 7, ExitedAt: not null },
        "The selected process exit code and time must be retained.");
    agent.Stop();
    Check(agent.Read() is null, "Stopping tracking must clear the selected process.");
    Check(agent.Track(-1).Error is not null, "An invalid PID must surface an error.");
}

var logDirectory = Path.Combine(Path.GetTempPath(), $"gpudash-test-{Guid.NewGuid():N}");
try
{
    var recorder = new DiagnosticRecorder(logDirectory);
    var start = DateTimeOffset.UtcNow;
    var session = new SessionInfo("1.0.0", "10.0", "Windows 11", "test-machine", 8, start, "stopped");
    var snapshot = new DiagnosticSnapshot(3, start, session,
        TelemetryResult<IReadOnlyList<GpuSample>>.Success(gpus),
        TelemetryResult<SystemSample>.Failure("system unavailable"),
        TelemetryResult<IReadOnlyList<RuntimeProcessSample>>.Success([]),
        TelemetryResult<IReadOnlyList<ModelSample>>.Success(models), [],
        [new RequestSample(1, "proxy", "/api/chat", start, start, "completed", 200, 120, start, 42.5, 100, 1500, "test-model", "stop", null, 2500, 320)],
        TelemetryResult<IReadOnlyList<GpuProcessSample>>.Success([new GpuProcessSample("0", 4242, "ollama", 8192)]),
        "log reader error", capturedAgent);
    var file = await recorder.RecordAsync(snapshot, CancellationToken.None);
    Check(file is not null && File.Exists(file), "The recorder must create a local log.");
    Check(await recorder.RecordAsync(snapshot with { Timestamp = start.AddSeconds(1) }, CancellationToken.None) is null,
        "Unchanged samples must be rate limited.");
    await recorder.RecordAsync(snapshot with { Timestamp = start.AddSeconds(2), Events = ["Model changed"] }, CancellationToken.None);
    await recorder.RecordAsync(snapshot with { Timestamp = start.AddSeconds(12) }, CancellationToken.None);
    var lines = await File.ReadAllLinesAsync(file!);
    Check(lines.Length == 3 && lines[1].Contains("Model changed") && lines[0].Contains("system unavailable") &&
          lines[0].Contains("\"Agent\":{\"Generation\":") && lines[0].Contains("\"Requests\":[") &&
          lines[0].Contains("\"GpuProcesses\":{\"Value\":[") && lines[0].Contains("\"OllamaLogError\":\"log reader error\"") &&
          lines[0].Contains("\"SchemaVersion\":3") && lines[0].Contains("\"Session\":{\"AppVersion\":\"1.0.0\"") &&
          lines[0].Contains("\"MachineName\":\"test-machine\"") && lines[0].Contains("\"CpuCores\":8"),
        "Logs must include timed samples, agent data, requests, GPU processes, log-reader errors and transitions.");
    File.Delete(file!);
}
finally
{
    if (Directory.Exists(logDirectory)) Directory.Delete(logDirectory);
}

if (args.Contains("--live"))
{
    var nvidia = new NvidiaTelemetry();
    var liveGpus = await nvidia.ReadGpusAsync(CancellationToken.None);
    var liveProcesses = await nvidia.ReadProcessesAsync(CancellationToken.None);
    Check(liveGpus.Error is null && liveGpus.Value is { Count: > 0 } &&
          liveGpus.Value.All(g => g.TotalMiB > 0), $"Live NVIDIA GPU query failed: {liveGpus.Error}");
    Check(liveProcesses.Error is null, $"Live NVIDIA process query failed: {liveProcesses.Error}");
    using var liveHttp = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(4) };
    var liveModels = await new OllamaTelemetry(liveHttp).ReadModelsAsync(CancellationToken.None);
    Check(liveModels.Error is null && liveModels.Value is not null, $"Live Ollama query failed: {liveModels.Error}");
    using (var liveProxy = new OllamaProxy(new RequestMonitor(), 0))
    {
        await liveProxy.StartAsync(CancellationToken.None);
        using var proxyHttp = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(liveProxy.Address!), Timeout = TimeSpan.FromSeconds(4)
        };
        using var directVersion = await liveHttp.GetAsync("http://127.0.0.1:11434/api/version");
        using var proxiedVersion = await proxyHttp.GetAsync("/api/version");
        Check(directVersion.StatusCode == proxiedVersion.StatusCode &&
              await directVersion.Content.ReadAsStringAsync() == await proxiedVersion.Content.ReadAsStringAsync(),
            "The live proxy must forward Ollama's version endpoint unchanged.");
        await liveProxy.StopAsync();
    }
    var systemTelemetry = new SystemTelemetry();
    var liveSystem = systemTelemetry.ReadSystem();
    var liveRuntime = systemTelemetry.ReadRuntimeProcesses();
    Check(liveSystem.Error is null && liveSystem.Value is { PhysicalTotal: > 0, CommitLimit: > 0 } &&
          liveSystem.Value.PhysicalAvailable <= liveSystem.Value.PhysicalTotal,
        $"Live system memory query failed: {liveSystem.Error}");
    Check(liveRuntime.Error is null, $"Live process query failed: {liveRuntime.Error}");
    await Task.Delay(150);
    Check(systemTelemetry.ReadSystem().Value?.CpuPercent is >= 0 and <= 100, "Live system CPU delta failed.");
    Console.WriteLine($"Live telemetry OK: {liveGpus.Value!.Count} GPUs, {liveProcesses.Value!.Count} processes, {liveModels.Value!.Count} models.");
}

Console.WriteLine("Telemetry regression checks passed.");

sealed class StubHandler(bool offline = false, string content = """{"models":[]}""") : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (offline) throw new HttpRequestException("Connection refused.");
        if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath != "/api/ps")
            throw new InvalidOperationException("Unexpected Ollama request.");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
    }
}
