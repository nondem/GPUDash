using System.Diagnostics;
using System.ComponentModel;
using System.Text;

namespace GPUDash;

public sealed class Form1 : Form
{
    private const double GiB = 1073741824d;
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 2000 };
    private bool monitoringStarted;
    private readonly CancellationTokenSource shutdown = new();
    private readonly HttpClient httpClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(4) };
    private readonly NvidiaTelemetry nvidia = new();
    private readonly SystemTelemetry systemTelemetry = new();
    private readonly AgentTelemetry agentTelemetry = new();
    private readonly OllamaTelemetry ollama;
    private readonly RequestMonitor requestMonitor = new();
    private readonly OllamaLogReader ollamaLog;
    private readonly OllamaProxy proxy;
    private readonly DiagnosticRecorder recorder = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GPUDash"));
    private static readonly DateTimeOffset sessionStartedUtc = DateTimeOffset.UtcNow;
    private static readonly string appVersion = typeof(Form1).Assembly.GetName().Version?.ToString() ?? "unknown";
    private readonly MetricCard vramCard = new("GPU memory free");
    private readonly MetricCard ramCard = new("System RAM available");
    private readonly MetricCard commitCard = new("Commit headroom");
    private readonly MetricCard contextCard = new("Loaded model context");
    private readonly MetricCard gpuLoadCard = new("GPU load");
    private readonly MetricCard cpuLoadCard = new("CPU load");
    private readonly Label powerState = new()
    {
        Text = "Power state: waiting for telemetry",
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        BackColor = SystemColors.Control,
        ForeColor = SystemColors.ControlText,
        AutoSize = true,
        Font = DashboardSizing.Font(8.5f, FontStyle.Bold),
        Padding = new Padding(14, 0, 8, 0)
    };
    private readonly HistoryChart history = new();
    private readonly HistoryChart activityHistory = new();
    private readonly HistoryChart agentHistory = new();
    private readonly RichTextBox events = new();
    private readonly List<string> eventMessages = new();
    private readonly Label footer = CreateStatus();
    private readonly ToolTip footerToolTip = new();
    private readonly Label gpuStatus = CreateStatus();
    private readonly Label processStatus = CreateStatus();
    private readonly Label modelStatus = CreateStatus();
    private readonly Label runtimeStatus = CreateStatus();
    private readonly Label agentStatus = CreateStatus();
    private readonly Label requestStatus = CreateStatus();
    private readonly Label proxyStatus = CreateStatus();
    private readonly RequestTimeline requestTimeline = new() { Dock = DockStyle.Fill };
    private readonly ComboBox agentPid = new()
    {
        Width = 280,
        DropDownStyle = ComboBoxStyle.DropDown,
        AutoCompleteMode = AutoCompleteMode.SuggestAppend,
        AutoCompleteSource = AutoCompleteSource.ListItems,
        FlatStyle = FlatStyle.Standard
    };
    private readonly Button openLogFolder = new()
    {
        Text = "Open log folder",
        AutoSize = true,
        Margin = new Padding(8, 0, 0, 0)
    };
    private readonly Button viewLogs = new()
    {
        Text = "View logs",
        AutoSize = true,
        Margin = new Padding(8, 0, 0, 0)
    };
    private readonly Button clearLogs = new()
    {
        Text = "Clear logs",
        AutoSize = true,
        Margin = new Padding(8, 0, 0, 0)
    };
    private readonly Button howTo = new()
    {
        Text = "How to use",
        AutoSize = true,
        Margin = new Padding(8, 0, 0, 0)
    };
    private readonly DataGridView gpuGrid = CreateGrid("GPU", "GPU UUID", "Used", "Total", "Free", "Utilization", "Mem util", "Clocks", "Temperature", "Power");
    private readonly DataGridView processGrid = CreateGrid("GPU UUID", "PID", "Process", "VRAM");
    private readonly DataGridView modelGrid = CreateGrid("Model", "Quantization", "Context", "Loaded size", "Reported VRAM", "Size − VRAM*", "Expires at");
    private readonly DataGridView runtimeGrid = CreateGrid("Process", "PID", "CPU (host %)", "Working set", "Private bytes", "Status");
    private readonly DataGridView agentGrid = CreateGrid("Process", "PID", "Started", "State", "CPU %", "RAM (WS)", "Private", "Threads", "Handles", "Exit");
    private readonly DataGridView requestGrid = CreateGrid("Source", "Started", "Model", "Endpoint", "State", "Elapsed", "First output", "Last output", "Tokens/s", "Tokens", "Prompt", "Load");
    private readonly Dictionary<string, string> activeWarnings = new();
    private HashSet<string>? previousModels;
    private HashSet<string>? previousProcesses;
    private readonly List<string> pendingAgentEvents = new();
    private readonly List<string> unsavedEvents = new();
    private readonly Dictionary<long, string> requestStates = new();
    private readonly Dictionary<long, bool> requestStalled = new();
    private static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(30);
    private AgentProcessSample? selectedAgent;
    private (int Id, DateTimeOffset Start)? reportedExit;
    private string? agentInputError;
    private bool refreshing;
    private bool resourcesDisposed;
    private bool updatingLayout;
    private string? lastLogError;
    private string logPath = "Preparing local log…";

    public Form1()
    {
        ollama = new OllamaTelemetry(httpClient);
        ollamaLog = new OllamaLogReader(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ollama", "server.log"), requestMonitor);
        proxy = new OllamaProxy(requestMonitor);
        Text = "GPU Dash — Local LLM telemetry";
        BackColor = SystemColors.Control;
        ForeColor = SystemColors.ControlText;
        ClientSize = new Size(992, 720);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = DashboardSizing.Font(9);
        Padding = new Padding(1);
        AutoScroll = true;

        var root = new TableLayoutPanel
        {
            Padding = new Padding(16, 11, 16, 10), Margin = Padding.Empty,
            ColumnCount = 1, RowCount = 5
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(CreateHeader(), 0, 0);
        root.Controls.Add(CreateCards(), 0, 1);
        root.Controls.Add(CreateOverview(), 0, 2);
        var tabs = CreateTabs();
        root.Controls.Add(tabs, 0, 3);
        footer.AutoSize = false;
        footer.AutoEllipsis = true;
        footer.UseMnemonic = false;
        footer.Margin = Padding.Empty;
        footer.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        footer.TextAlign = ContentAlignment.MiddleLeft;
        footer.Text = "Waiting for telemetry…";
        footer.Font = DashboardSizing.Font(8.5f);
        footer.Height = footer.Font.Height + 2;
        footer.FontChanged += (_, _) => footer.Height = footer.Font.Height + 2;
        footer.Padding = new Padding(4, 0, 8, 0);
        footer.TextChanged += (_, _) => footerToolTip.SetToolTip(footer, footer.Text);
        footerToolTip.SetToolTip(footer, footer.Text);
        var footerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 5,
            RowCount = 1,
            Margin = Padding.Empty
        };
        footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerLayout.Controls.Add(footer, 0, 0);
        StyleButton(clearLogs);
        clearLogs.Click += (_, _) => ClearLogs();
        footerLayout.Controls.Add(clearLogs, 1, 0);
        StyleButton(howTo);
        howTo.Click += (_, _) => OpenHowTo();
        footerLayout.Controls.Add(howTo, 2, 0);
        StyleButton(openLogFolder);
        openLogFolder.Click += (_, _) => OpenLogFolder();
        footerLayout.Controls.Add(openLogFolder, 3, 0);
        StyleButton(viewLogs);
        viewLogs.Click += (_, _) => ViewLogs();
        footerLayout.Controls.Add(viewLogs, 4, 0);
        root.Controls.Add(footerLayout, 0, 4);
        Controls.Add(root);
        footer.Height = footer.Font.Height + 2;
        powerState.MinimumSize = new Size(0, powerState.Font.Height + DashboardSizing.Pixels(8, DeviceDpi));
        foreach (var grid in new[] { gpuGrid, processGrid, modelGrid, runtimeGrid, agentGrid, requestGrid })
        {
            foreach (DataGridViewColumn column in grid.Columns)
                column.MinimumWidth = DashboardSizing.Pixels(75, DeviceDpi);
        }
        root.Layout += (_, _) => UpdateDashboardLayout(root, footerLayout, tabs);
        Layout += (_, _) => UpdateDashboardLayout(root, footerLayout, tabs);
        Load += (_, _) =>
        {
            UpdateDashboardLayout(root, footerLayout, tabs);
            var area = Screen.FromControl(this).WorkingArea;
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(
                Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width)),
                Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height)));
        };
        UpdateDashboardLayout(root, footerLayout, tabs);

        gpuStatus.Text = processStatus.Text = modelStatus.Text = runtimeStatus.Text = "Waiting for telemetry…";
        refreshTimer.Tick += async (_, _) => await RefreshTelemetryAsync();
        Shown += async (_, _) =>
        {
            if (!monitoringStarted)
            {
                monitoringStarted = true;
                AddEvent("Monitoring started. Measurements do not prove why an agent stopped.");
            }
            refreshTimer.Start();
            await RefreshTelemetryAsync();
        };
    }

    private void UpdateDashboardLayout(TableLayoutPanel root, TableLayoutPanel footerLayout, TabControl tabs)
    {
        if (updatingLayout || Disposing || IsDisposed || tabs.Disposing || tabs.IsDisposed) return;
        updatingLayout = true;
        try
        {
            var scale = DashboardSizing.Scale * DeviceDpi / 96f;
            var footerWidth = footerLayout.Controls.OfType<Button>()
                .Sum(button => button.GetPreferredSize(Size.Empty).Width + button.Margin.Horizontal);
            var tabWidth = tabs.TabPages.Cast<TabPage>().Sum(page =>
                TextRenderer.MeasureText(page.Text, tabs.Font).Width + tabs.Padding.X * 2 +
                    SystemInformation.Border3DSize.Width * 2);
            var requiredWidth = Math.Max((int)Math.Ceiling(960 * scale),
                Math.Max(footerWidth + (int)Math.Ceiling(240 * scale), tabWidth));
            var cards = (TableLayoutPanel)root.GetControlFromPosition(0, 1)!;
            var cardItems = cards.Controls.OfType<MetricCard>().ToArray();
            requiredWidth = Math.Max(requiredWidth,
                cardItems.Max(card => card.GetPreferredSize(Size.Empty).Width) * cardItems.Length +
                    cardItems.Sum(card => card.Margin.Horizontal));
            foreach (var page in tabs.TabPages.Cast<TabPage>().SelectMany(page => page.Controls.Cast<Control>()))
            {
                foreach (var layout in page.Controls.OfType<TableLayoutPanel>())
                {
                    foreach (var toolbar in layout.Controls.OfType<FlowLayoutPanel>())
                        requiredWidth = Math.Max(requiredWidth,
                            FlowWidth(toolbar) + page.Padding.Horizontal + layout.Margin.Horizontal);
                }
            }

            var rootWidth = Math.Max(ClientSize.Width - Padding.Horizontal,
                requiredWidth + root.Padding.Horizontal);
            var contentWidth = rootWidth - root.Padding.Horizontal;
            var cardWidth = Math.Max(1, contentWidth / cardItems.Length - cardItems.Max(card => card.Margin.Horizontal));
            var cardHeight = cardItems.Max(card => card.GetPreferredSize(new Size(cardWidth, 0)).Height);
            powerState.MinimumSize = new Size(0, powerState.Font.Height + DashboardSizing.Pixels(8, DeviceDpi));
            cards.RowStyles[0].SizeType = SizeType.Absolute;
            cards.RowStyles[0].Height = cardHeight;
            var cardsHeight = cardHeight + Math.Max(powerState.MinimumSize.Height,
                powerState.GetPreferredSize(new Size(contentWidth, 0)).Height) + powerState.Margin.Vertical;
            cards.MinimumSize = new Size(0, cardsHeight);
            var header = root.GetControlFromPosition(0, 0)!;
            var headerHeight = header.GetPreferredSize(new Size(contentWidth, 0)).Height;
            var overview = (TableLayoutPanel)root.GetControlFromPosition(0, 2)!;
            var chartPanel = (TableLayoutPanel)overview.GetControlFromPosition(0, 0)!;
            var legend = chartPanel.GetControlFromPosition(0, 0)!;
            var legendHeight = legend.GetPreferredSize(new Size((int)(contentWidth * 0.63f), 0)).Height;
            var overviewHeight = legendHeight + history.Font.Height * 4 +
                DashboardSizing.Pixels(40, DeviceDpi) + overview.Padding.Vertical;
            var tabsHeight = (int)Math.Ceiling(240 * scale);
            foreach (var page in tabs.TabPages.Cast<TabPage>().SelectMany(page => page.Controls.Cast<Control>()))
            {
                foreach (var layout in page.Controls.OfType<TableLayoutPanel>())
                {
                    var pageWidth = Math.Max(1, contentWidth - page.Padding.Horizontal - layout.Margin.Horizontal);
                    var statusHeight = layout.Controls.Cast<Control>()
                        .Where(control => control is Label or FlowLayoutPanel)
                        .Sum(control => control.GetPreferredSize(new Size(pageWidth, 0)).Height + control.Margin.Vertical);
                    var grid = layout.Controls.OfType<DataGridView>().Single();
                    var gridHeight = grid.ColumnHeadersHeight + grid.RowTemplate.Height * 3;
                    var timelineHeight = layout.Controls.OfType<RequestTimeline>().Any() ? requestTimeline.Font.Height * 4 : 0;
                    tabsHeight = Math.Max(tabsHeight, statusHeight + gridHeight + timelineHeight +
                        page.Padding.Vertical + layout.Margin.Vertical + tabs.Height - tabs.DisplayRectangle.Height);
                }
            }
            var flexibleHeight = Math.Max((overviewHeight + overview.Margin.Vertical) / 0.42f, tabsHeight / 0.58f);
            var footerHeight = footerLayout.GetPreferredSize(Size.Empty).Height;
            var minimumRootSize = new Size(requiredWidth + root.Padding.Horizontal,
                headerHeight + header.Margin.Vertical + cardsHeight + cards.Margin.Vertical +
                    (int)Math.Ceiling(flexibleHeight) + footerHeight + root.Padding.Vertical);
            root.Size = new Size(rootWidth, Math.Max(ClientSize.Height - Padding.Vertical, minimumRootSize.Height));
            AutoScrollMinSize = minimumRootSize + new Size(Padding.Horizontal, Padding.Vertical);
            var requiredWindowSize = SizeFromClientSize(AutoScrollMinSize);
            var area = Screen.FromControl(this).WorkingArea;
            var minimumSize = new Size(Math.Min(requiredWindowSize.Width, area.Width),
                Math.Min(requiredWindowSize.Height, area.Height));
            if (MinimumSize != minimumSize)
                MinimumSize = minimumSize;
        }
        finally
        {
            updatingLayout = false;
        }
    }

    private static int FlowWidth(FlowLayoutPanel flow) =>
        flow.Padding.Horizontal + flow.Margin.Horizontal + flow.Controls.Cast<Control>()
            .Sum(control => (control.AutoSize ? control.GetPreferredSize(Size.Empty).Width : control.Width) +
                control.Margin.Horizontal);

    private Control CreateHeader()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 2, Margin = new Padding(0, 0, 0, 6)
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(new Label
        {
            Text = "GPU DASH", AutoSize = true, Margin = Padding.Empty,
            ForeColor = SystemColors.ControlText, Font = DashboardSizing.Font(20, FontStyle.Bold),
            Anchor = AnchorStyles.Left
        }, 0, 0);
        var subtitle = new Label
        {
            Text = "LOCAL MODEL HEALTH  /  LIVE RESOURCE TELEMETRY",
            AutoSize = true, Margin = new Padding(0, 4, 0, 0),
            ForeColor = SystemColors.ControlText, Font = DashboardSizing.Font(8.5f)
        };
        panel.Controls.Add(subtitle, 0, 1);
        panel.SetColumnSpan(subtitle, 2);
        var live = new Label
        {
            Text = "●  LIVE",
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            ForeColor = SystemColors.ControlText,
            Font = DashboardSizing.Font(9, FontStyle.Bold),
            Margin = new Padding(0)
        };
        panel.Controls.Add(live, 1, 0);
        return panel;
    }

    private Control CreateCards()
    {
        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 6, RowCount = 2 };
        for (var i = 0; i < 6; i++) cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 6));
        cards.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        cards.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var cardItems = new[] { vramCard, gpuLoadCard, cpuLoadCard, ramCard, commitCard, contextCard };
        for (var i = 0; i < cardItems.Length; i++)
        {
            cardItems[i].Dock = DockStyle.Fill;
            cardItems[i].Margin = new Padding(i == 0 ? 0 : 4, 0, i == cardItems.Length - 1 ? 0 : 4, 0);
            cards.Controls.Add(cardItems[i]);
        }
        cards.SetColumnSpan(powerState, 6);
        cards.Controls.Add(powerState, 0, 1);
        return cards;
    }

    private Control CreateOverview()
    {
        var overview = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 12, 0, 8) };
        overview.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 63));
        overview.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
        var chartPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            BackColor = SystemColors.Window, Margin = new Padding(0, 0, 8, 0)
        };
        chartPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        chartPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        chartPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var legend = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(12, 4, 0, 0), WrapContents = true };
        var chartTitle = Legend("HEADROOM", SystemColors.WindowText);
        var gpuLegend = Legend("● GPU", HistoryChart.VramColor);
        var ramLegend = Legend("● RAM", HistoryChart.RamColor);
        var commitLegend = Legend("● COMMIT", HistoryChart.CommitColor);
        var toggle = new Button
        {
            Text = "Activity →", AutoSize = true
        };
        StyleButton(toggle);
        legend.Controls.AddRange([chartTitle, gpuLegend, ramLegend, commitLegend, toggle]);
        chartPanel.Controls.Add(legend, 0, 0);
        history.Dock = DockStyle.Fill;
        activityHistory.Dock = DockStyle.Fill;
        agentHistory.Dock = DockStyle.Fill;
        var chartHost = new Panel { Dock = DockStyle.Fill };
        chartHost.Controls.Add(agentHistory);
        chartHost.Controls.Add(activityHistory);
        chartHost.Controls.Add(history);
        activityHistory.Visible = false;
        agentHistory.Visible = false;
        var chartView = 0;
        toggle.Click += (_, _) =>
        {
            chartView = (chartView + 1) % 3;
            history.Visible = chartView == 0;
            activityHistory.Visible = chartView == 1;
            agentHistory.Visible = chartView == 2;
            chartTitle.Text = chartView == 0 ? "HEADROOM" : chartView == 1 ? "ACTIVITY" : "AGENT";
            gpuLegend.Text = "● GPU";
            ramLegend.Text = chartView == 0 ? "● RAM" : chartView == 1 ? "● SYS CPU" : "● AGENT CPU";
            commitLegend.Text = chartView == 0 ? "● COMMIT" : "● OLLAMA CPU";
            toggle.Text = chartView == 0 ? "Activity →" : chartView == 1 ? "Agent →" : "Headroom →";
        };
        chartPanel.Controls.Add(chartHost, 0, 1);
        overview.Controls.Add(chartPanel, 0, 0);

        var eventPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = SystemColors.Window };
        eventPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        eventPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        eventPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        eventPanel.Controls.Add(new Label
        {
            Text = "OBSERVED EVENTS", Dock = DockStyle.Fill, AutoSize = true,
            Padding = new Padding(10, 6, 10, 6), TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = SystemColors.WindowText, Font = DashboardSizing.Font(9, FontStyle.Bold)
        }, 0, 0);
        events.Dock = DockStyle.Fill;
        events.BackColor = SystemColors.Window;
        events.ForeColor = SystemColors.WindowText;
        events.BorderStyle = BorderStyle.None;
        events.ReadOnly = true;
        events.DetectUrls = false;
        events.ScrollBars = RichTextBoxScrollBars.Vertical;
        events.WordWrap = true;
        eventPanel.Controls.Add(events, 0, 1);
        overview.Controls.Add(eventPanel, 1, 0);
        return overview;
    }

    private static Label Legend(string text, Color color) => new()
    {
        Text = text, AutoSize = true, ForeColor = color,
        Font = DashboardSizing.Font(8.5f, FontStyle.Bold), Margin = new Padding(0, 0, 12, 0)
    };

    private TabControl CreateTabs()
    {
        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            Font = DashboardSizing.Font(9),
            Margin = new Padding(0)
        };
        var pages = new[]
        {
            CreateAgentTab(),
            CreateRequestsTab(),
            CreateTab("Models", modelStatus, modelGrid),
            CreateTab("NVIDIA GPUs", gpuStatus, gpuGrid),
            CreateTab("Ollama processes", runtimeStatus, runtimeGrid),
            CreateTab("GPU processes", processStatus, processGrid)
        };
        foreach (var page in pages)
        {
            page.Dock = DockStyle.Fill;
            var tab = new TabPage(page.Text)
            {
                BackColor = SystemColors.Control,
                ForeColor = SystemColors.ControlText,
                Padding = Padding.Empty
            };
            tab.Controls.Add(page);
            tabs.TabPages.Add(tab);
        }
        return tabs;
    }

    private Panel CreateRequestsTab()
    {
        var tab = new Panel { Text = "Requests", BackColor = SystemColors.Control, Padding = new Padding(8) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        var toggle = new Button { Text = "Start proxy", AutoSize = true };
        var copyAddress = new Button { Text = "Copy address", AutoSize = true, Enabled = false };
        var exportRequests = new Button { Text = "Export requests to CSV", AutoSize = true };
        StyleButton(toggle);
        StyleButton(copyAddress);
        StyleButton(exportRequests);
        copyAddress.Click += (_, _) =>
        {
            if (proxy.Address is null) return;
            Clipboard.SetText(proxy.Address);
            proxyStatus.Text = $"Proxy listening at {proxy.Address}. Configure OLLAMA_HOST={proxy.Address}";
        };
        exportRequests.Click += (_, _) => ExportRequests();
        toggle.Click += async (_, _) =>
        {
            toggle.Enabled = false;
            try
            {
                if (proxy.Address is null)
                {
                    await proxy.StartAsync(shutdown.Token);
                    if (shutdown.IsCancellationRequested || IsDisposed) { await proxy.StopAsync(); return; }
                    toggle.Text = "Stop proxy";
                    copyAddress.Enabled = true;
                    proxyStatus.Text = $"Proxy listening at {proxy.Address}. Configure OLLAMA_HOST={proxy.Address}";
                    AddEvent("Ollama proxy started on 127.0.0.1:2786.");
                    unsavedEvents.Add("Ollama proxy started on 127.0.0.1:2786.");
                }
                else
                {
                    await proxy.StopAsync();
                    if (IsDisposed) return;
                    toggle.Text = "Start proxy";
                    copyAddress.Enabled = false;
                    proxyStatus.Text = "Proxy stopped. Clients using its address cannot connect.";
                    AddEvent("Ollama proxy stopped.");
                    unsavedEvents.Add("Ollama proxy stopped.");
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (OperationCanceledException)
            {
                if (IsDisposed) return;
                toggle.Text = "Start proxy";
                proxyStatus.Text = "Proxy shutdown timed out.";
                AddEvent("Ollama proxy shutdown timed out.");
                unsavedEvents.Add("Ollama proxy shutdown timed out.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                if (IsDisposed) return;
                toggle.Text = proxy.Address is null ? "Start proxy" : "Stop proxy";
                proxyStatus.Text = $"Proxy error: {ex.Message}";
                AddEvent($"Ollama proxy error: {ex.Message}");
                unsavedEvents.Add($"Ollama proxy error: {ex.Message}");
            }
            finally { if (!IsDisposed) toggle.Enabled = true; }
        };
        controls.Controls.Add(toggle);
        controls.Controls.Add(copyAddress);
        controls.Controls.Add(exportRequests);
        proxyStatus.Text = "Proxy off. Start it to monitor configured clients at 127.0.0.1:2786.";
        requestStatus.Text = "Waiting for Ollama request telemetry.";
        layout.Controls.Add(controls, 0, 0);
        layout.Controls.Add(proxyStatus, 0, 1);
        layout.Controls.Add(requestStatus, 0, 2);
        layout.Controls.Add(requestTimeline, 0, 3);
        layout.Controls.Add(requestGrid, 0, 4);
        tab.Controls.Add(layout);
        return tab;
    }

    private Panel CreateAgentTab()
    {
        var tab = new Panel { Text = "Agent process", BackColor = SystemColors.Control, Padding = new Padding(8) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var controls = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        controls.Controls.Add(new Label
        {
            Text = "Agent process:", ForeColor = SystemColors.ControlText, AutoSize = true,
            Margin = new Padding(0, 7, 8, 0)
        });
        agentPid.BackColor = SystemColors.Window;
        agentPid.ForeColor = SystemColors.WindowText;
        agentPid.Font = DashboardSizing.Font(9);
        RefreshAgentProcesses();
        agentPid.DropDown += (_, _) => RefreshAgentProcesses();
        controls.Controls.Add(agentPid);
        agentPid.TextChanged += (_, _) => agentInputError = null;
        var refreshProcesses = new Button { Text = "Refresh list", AutoSize = true };
        refreshProcesses.Click += (_, _) =>
        {
            RefreshAgentProcesses();
            agentStatus.Text = "Running process list refreshed.";
        };
        StyleButton(refreshProcesses);
        controls.Controls.Add(refreshProcesses);
        var track = new Button { Text = "Track", AutoSize = true };
        StyleButton(track);
        track.Click += async (_, _) =>
        {
            TrackAgent();
            await RefreshTelemetryAsync();
        };
        controls.Controls.Add(track);
        var stop = new Button { Text = "Stop tracking", AutoSize = true };
        StyleButton(stop);
        stop.Click += async (_, _) =>
        {
            if (selectedAgent is null) return;
            pendingAgentEvents.Add($"Stopped tracking agent process {selectedAgent.Name} (PID {selectedAgent.Id}).");
            agentTelemetry.Stop();
            selectedAgent = null;
            agentHistory.Clear();
            reportedExit = null;
            agentInputError = null;
            ShowAgent(null);
            await RefreshTelemetryAsync();
        };
        controls.Controls.Add(stop);
        agentStatus.Text = "Choose the agent runner process, not necessarily its model server. Child processes are not included.";
        layout.Controls.Add(controls, 0, 0);
        layout.Controls.Add(agentStatus, 0, 1);
        layout.Controls.Add(agentGrid, 0, 2);
        tab.Controls.Add(layout);
        return tab;
    }

    private void TrackAgent()
    {
        var pid = agentPid.SelectedItem is AgentProcessChoice choice
            ? choice.Id
            : int.TryParse(agentPid.Text.Trim(), out var manualPid) ? manualPid : 0;
        if (pid <= 0)
        {
            agentInputError = "Choose a running process or enter a positive process ID.";
            agentStatus.Text = agentInputError;
            return;
        }
        var result = agentTelemetry.Track(pid);
        if (result.Error is not null)
        {
            agentInputError = $"Cannot track PID {pid}: {result.Error}" +
                (selectedAgent is null ? "" : " Previous tracking remains active.");
            agentStatus.Text = agentInputError;
            pendingAgentEvents.Add($"Could not track agent PID {pid}: {result.Error}");
            return;
        }
        selectedAgent = result.Value!;
        agentHistory.Clear();
        agentInputError = null;
        reportedExit = null;
        pendingAgentEvents.Add($"Tracking agent process {selectedAgent.Name} (PID {selectedAgent.Id}).");
        agentStatus.Text = $"Tracking {selectedAgent.Name} (PID {selectedAgent.Id}); waiting for the first sample.";
    }

    private static Panel CreateTab(string title, Label status, DataGridView grid)
    {
        var tab = new Panel { Text = title, BackColor = SystemColors.Control, Padding = new Padding(8) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(status, 0, 0);
        layout.Controls.Add(grid, 0, 1);
        tab.Controls.Add(layout);
        return tab;
    }

    private async Task RefreshTelemetryAsync()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            var gpusTask = nvidia.ReadGpusAsync(shutdown.Token);
            var processesTask = nvidia.ReadProcessesAsync(shutdown.Token);
            var modelsTask = ollama.ReadModelsAsync(shutdown.Token);
            var localTask = Task.Run(() =>
                (systemTelemetry.ReadSystem(), systemTelemetry.ReadRuntimeProcesses(), agentTelemetry.Read(), ollamaLog.Read()), shutdown.Token);
            await Task.WhenAll(gpusTask, processesTask, modelsTask, localTask);
            if (IsDisposed || shutdown.IsCancellationRequested) return;
            var gpus = await gpusTask;
            var processes = await processesTask;
            var models = await modelsTask;
            var (system, runtime, agent, logError) = await localTask;
            var power = BuildPowerState(gpus.Value);
            if (agent is not null && agent.Generation != agentTelemetry.Generation) agent = null;
            var timestamp = DateTimeOffset.UtcNow;
            var requests = requestMonitor.Snapshot();

            UpdateCards(gpus, system, models, power);
            ShowTables(gpus, processes, models, system, runtime);
            if (agent is not null || selectedAgent is null) ShowAgent(agent);
            ShowRequests(requests, timestamp, logError, agent);
            var changes = ObserveChanges(gpus, system, runtime, models, agent, power);
            changes.AddRange(ObserveRequests(requests, timestamp));
            changes.InsertRange(0, pendingAgentEvents);
            pendingAgentEvents.Clear();
            foreach (var change in changes) AddEvent(change);
            unsavedEvents.AddRange(changes);
            var gpu = LowestHeadroomGpu(gpus.Value);
            history.Add(timestamp, Percent(gpu?.FreeMiB, gpu?.TotalMiB),
                Percent(system.Value?.PhysicalAvailable, system.Value?.PhysicalTotal),
                system.Value is { } s ? Percent(CommitFree(s), s.CommitLimit) : null);
            activityHistory.Add(timestamp, gpu?.Utilization, system.Value?.CpuPercent, RuntimeCpu(runtime.Value));
            agentHistory.Add(timestamp, gpu?.Utilization, agent?.Process.CpuPercent, RuntimeCpu(runtime.Value));
            footer.Text = $"Updated {timestamp.ToLocalTime():HH:mm:ss}   |   {logPath}";

            try
            {
                var recordedEvents = unsavedEvents.ToArray();
                var path = await recorder.RecordAsync(new DiagnosticSnapshot(3, timestamp, BuildSessionInfo(), gpus, system, runtime, models, recordedEvents,
                        requests, processes, logError, agent, power), shutdown.Token);
                if (IsDisposed || shutdown.IsCancellationRequested) return;
                if (path is not null)
                {
                    logPath = $"Local log: {path}";
                    unsavedEvents.RemoveRange(0, recordedEvents.Length);
                }
                if (lastLogError is not null)
                {
                    AddEvent("Local diagnostic logging resumed.");
                    unsavedEvents.Add("Local diagnostic logging resumed.");
                    lastLogError = null;
                }
                footer.ForeColor = SystemColors.ControlText;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (lastLogError != ex.Message) AddEvent($"Local logging failed: {ex.Message}");
                lastLogError = ex.Message;
                logPath = $"LOGGING FAILED: {ex.Message}";
                footer.ForeColor = DashboardTheme.Error;
            }
            footer.Text = $"Updated {timestamp.ToLocalTime():HH:mm:ss}   |   {logPath}";
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
        }
        finally
        {
            refreshing = false;
        }
    }

    private void ShowRequests(IReadOnlyList<RequestSample> requests, DateTimeOffset now, string? logError, AgentObservation? agent)
    {
        var passive = logError is null ? "Ollama log active (completed requests only)" : $"Ollama log unavailable: {logError}";
        var cpu = agent?.Process.LastCpuActivityAt is { } last ? last.ToLocalTime().ToString("HH:mm:ss") : "not observed";
        requestStatus.Text = $"{passive}. Agent CPU last increased: {cpu}. Log entries can include proxied requests.";
        requestTimeline.Set(requests, now);
        ReplaceRows(requestGrid, [0, 1, 3, 11], requests.Select(r => new object[]
        {
            r.Source, r.StartedAt.ToLocalTime().ToString("HH:mm:ss.fff"), r.Model ?? "N/A", r.Path,
            (r.HttpStatus is { } status ? $"{r.State} ({status})" : r.State) +
                (r.FinishReason is null ? "" : $" — {r.FinishReason}") +
                (r.MetricNote is null ? "" : $" — {r.MetricNote}"),
            $"{Math.Max(0, ((r.CompletedAt ?? now) - r.StartedAt).TotalSeconds):0.0} s",
            r.FirstOutputMs is { } first ? $"{first / 1000:0.00} s" : "N/A",
            r.LastOutputAt is { } last ? last.ToLocalTime().ToString("HH:mm:ss.fff") : "N/A",
            r.TokensPerSecond is { } rate ? $"{rate:0.0}" : "N/A",
            r.OutputTokens?.ToString() ?? "N/A",
            r.PromptTokens is { } prompt ? $"{prompt}" + (r.PromptMs is { } promptMs ? $" ({promptMs / 1000:0.00}s)" : "") : "N/A",
            r.LoadMs is { } load ? $"{load / 1000:0.00} s" : "N/A"
        }));
    }

    private IEnumerable<string> ObserveRequests(IReadOnlyList<RequestSample> requests, DateTimeOffset now)
    {
        var changes = new List<string>();
        foreach (var request in requests)
        {
            var state = request.CompletedAt is null ? "Running" : request.State;
            if (!requestStates.TryGetValue(request.Id, out var previous))
                changes.Add($"{request.Source} request started: {request.Path} at {request.StartedAt.ToLocalTime():HH:mm:ss.fff}.");
            if (request.CompletedAt is null)
            {
                var silentFor = request.LastOutputAt is { } lastAt
                    ? now - lastAt
                    : now - request.StartedAt;
                var stalled = silentFor > StallThreshold;
                if (stalled && !requestStalled.GetValueOrDefault(request.Id))
                {
                    requestStalled[request.Id] = true;
                    changes.Add($"{request.Source} request stalled: {request.Path}; no output for {silentFor.TotalSeconds:0}s " +
                        $"(started {request.StartedAt.ToLocalTime():HH:mm:ss.fff}; model {request.Model ?? "N/A"}).");
                }
                else if (!stalled && requestStalled.GetValueOrDefault(request.Id))
                {
                    requestStalled[request.Id] = false;
                    changes.Add($"{request.Source} request resumed: {request.Path}; output observed again at {request.LastOutputAt?.ToLocalTime():HH:mm:ss.fff}.");
                }
            }
            if (request.CompletedAt is not null && previous != state)
            {
                requestStalled.Remove(request.Id);
                var elapsed = (request.CompletedAt.Value - request.StartedAt).TotalSeconds;
                var first = request.FirstOutputMs is { } ms ? $"{ms / 1000:0.00}s" : "N/A";
                var rate = request.TokensPerSecond is { } value ? $"{value:0.0}" : "N/A";
                var last = request.LastOutputAt is { } at ? at.ToLocalTime().ToString("HH:mm:ss.fff") : "N/A";
                var load = request.LoadMs is { } loadMs ? $"{loadMs / 1000:0.00}s" : "N/A";
                var prompt = request.PromptTokens is { } promptTokens
                    ? $"{promptTokens} prompt tokens" + (request.PromptMs is { } promptMs ? $", {promptMs / 1000:0.00}s prompt processing" : "")
                    : "prompt N/A";
                changes.Add($"{request.Source} request {request.State.ToLowerInvariant()}: {request.Path}; " +
                    $"HTTP {request.HttpStatus?.ToString() ?? "N/A"}; {elapsed:0.00}s; first output {first}; " +
                    $"last output {last}; {request.OutputTokens?.ToString() ?? "N/A"} tokens; {rate} tokens/s; " +
                    $"{prompt}; load {load}; model {request.Model ?? "N/A"}; finish reason {request.FinishReason ?? "N/A"}." +
                    (request.MetricNote is null ? "" : $" {request.MetricNote}."));
            }
            requestStates[request.Id] = state;
        }
        var retained = requests.Select(r => r.Id).ToHashSet();
        foreach (var id in requestStates.Keys.Where(id => !retained.Contains(id)).ToArray()) requestStates.Remove(id);
        foreach (var id in requestStalled.Keys.Where(id => !retained.Contains(id)).ToArray()) requestStalled.Remove(id);
        return changes;
    }

    private PowerStateSample? BuildPowerState(IReadOnlyList<GpuSample>? gpus)
    {
        var gpu = gpus?.FirstOrDefault(g => g.PowerLimitW is not null);
        if (gpu is null) return null;
        var profiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "MSI Afterburner", "Profiles");
        var configPath = PowerStateTelemetry.FindProfileConfig(profiles, gpu.Id);
        string? config = null;
        if (configPath is not null)
        {
            try { config = File.ReadAllText(configPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return PowerStateTelemetry.Build(gpu, config);
    }

    private SessionInfo BuildSessionInfo()
    {
        return new SessionInfo(
            appVersion,
            Environment.Version.ToString(),
            System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim(),
            Environment.MachineName,
            Environment.ProcessorCount,
            sessionStartedUtc,
            proxy.Address is null ? "stopped" : $"running at {proxy.Address}");
    }

    private void UpdatePowerState(PowerStateSample? power)
    {
        if (power is null)
        {
            powerState.Text = "Power state: waiting for telemetry";
            powerState.ForeColor = SystemColors.ControlText;
            return;
        }
        var watt = power.WattProfile switch
        {
            WattProfile.Max => "⚡ Max (default limit)",
            WattProfile.Medium => "⚡ 200 W (Medium)",
            WattProfile.Low => "⚡ 125 W (Low)",
            WattProfile.Capped => $"⚡ {power.ActivePowerLimitW:0} W (custom cap)",
            _ => "⚡ watt limit unavailable"
        };
        var undervolt = power.UndervoltActive
            ? $"🔋 undervolt {power.CoreClkOffsetMhz} MHz{(power.CustomVfCurve ? " + custom curve" : "")}"
            : "🔋 stock clocks";
        var ab = power.AfterburnerPowerLimitPercent is { } percent ? $" · AB cap {percent}%" : "";
        powerState.Text = $"{watt}  ·  {undervolt}{ab}";
        powerState.ForeColor = power.WattProfile is WattProfile.Low or WattProfile.Medium or WattProfile.Capped
            ? DashboardTheme.Warning
            : SystemColors.ControlText;
    }

    private void UpdateCards(TelemetryResult<IReadOnlyList<GpuSample>> gpus,
        TelemetryResult<SystemSample> system, TelemetryResult<IReadOnlyList<ModelSample>> models,
        PowerStateSample? power)
    {
        UpdatePowerState(power);
        var gpu = LowestHeadroomGpu(gpus.Value);
        var vramFree = gpu?.FreeMiB / 1024;
        var vramTotal = gpu?.TotalMiB / 1024;
        var gpuDetail = gpu is null ? (gpus.Error is null ? "No usable NVIDIA reading" : "NVIDIA unavailable") :
            $"{gpu.Name}  •  {MiB(gpu.UsedMiB)} used / {MiB(gpu.TotalMiB)}";
        vramCard.Set(Gigabytes(vramFree), gpuDetail, Fraction(vramFree, vramTotal), Diagnostics.Headroom(vramFree, vramTotal));

        var gpuLoad = gpu?.Utilization;
        gpuLoadCard.Set(gpuLoad.HasValue ? $"{gpuLoad:0.0}%" : "N/A",
            gpu is null ? (gpus.Error is null ? "No usable NVIDIA reading" : "NVIDIA unavailable") :
                $"{gpu.Name}  •  compute utilization",
            gpuLoad is >= 0 and <= 100 ? gpuLoad / 100 : null,
            gpuLoad.HasValue ? HeadroomLevel.Normal : HeadroomLevel.Unknown);

        var cpuLoad = system.Value?.CpuPercent;
        cpuLoadCard.Set(cpuLoad.HasValue ? $"{cpuLoad:0.0}%" : "N/A",
            system.Value is null ? "System telemetry unavailable" :
            system.Value.CpuError is { } cpuError ? $"CPU unavailable ({cpuError})" :
            $"{Environment.ProcessorCount} logical processors  •  all cores",
            cpuLoad is >= 0 and <= 100 ? cpuLoad / 100 : null,
            cpuLoad.HasValue ? HeadroomLevel.Normal : HeadroomLevel.Unknown);

        var ramFree = system.Value?.PhysicalAvailable / GiB;
        var ramTotal = system.Value?.PhysicalTotal / GiB;
        ramCard.Set(Gigabytes(ramFree), system.Value is null ? "System memory unavailable" :
            $"{Gigabytes((system.Value.PhysicalTotal - system.Value.PhysicalAvailable) / GiB)} used / {Gigabytes(ramTotal)}",
            Fraction(ramFree, ramTotal), Diagnostics.Headroom(ramFree, ramTotal));

        var commitFree = system.Value is { } s ? CommitFree(s) / GiB : (double?)null;
        var commitLimit = system.Value?.CommitLimit / GiB;
        commitCard.Set(Gigabytes(commitFree), system.Value is null ? "Windows commit unavailable" :
            $"{Gigabytes(system.Value.CommitTotal / GiB)} committed / {Gigabytes(commitLimit)} limit",
            Fraction(commitFree, commitLimit), Diagnostics.Headroom(commitFree, commitLimit));

        var model = models.Value?.FirstOrDefault();
        contextCard.Set(model?.ContextLength is { } length ? $"{length:N0} tokens" : "N/A",
            models.Error is not null ? "Ollama unavailable" :
            model is null ? "No model loaded" :
            $"{model.Name}  •  {model.Quantization ?? "N/A"}{(models.Value!.Count > 1 ? $"  +{models.Value.Count - 1} models" : "")}",
            null, HeadroomLevel.Unknown);
    }

    private void ShowTables(TelemetryResult<IReadOnlyList<GpuSample>> gpus,
        TelemetryResult<IReadOnlyList<GpuProcessSample>> processes,
        TelemetryResult<IReadOnlyList<ModelSample>> models, TelemetryResult<SystemSample> system,
        TelemetryResult<IReadOnlyList<RuntimeProcessSample>> runtime)
    {
        gpuStatus.Text = gpus.Error is not null ? $"Unavailable: {gpus.Error}" :
            gpus.Value!.Count == 0 ? "No NVIDIA GPUs reported." : "Dedicated GPU memory; UUIDs distinguish adapters.";
        ReplaceRows(gpuGrid, [1], gpus.Value?.Select(g => new object[]
        {
            g.Name, g.Id, MiB(g.UsedMiB), MiB(g.TotalMiB), MiB(g.FreeMiB),
            Number(g.Utilization, "%"), Number(g.MemoryUtilization, "%"),
            g.SmClockMhz is { } sm && g.MaxSmClockMhz is { } maxSm ? $"{sm:0} / {maxSm:0} MHz" : "N/A",
            Number(g.Temperature, "°C"), Number(g.Power, "W")
        }));
        processStatus.Text = processes.Error is not null ? $"Unavailable: {processes.Error}" :
            "NVIDIA-reported processes; per-process VRAM is often unavailable on Windows.";
        ReplaceRows(processGrid, [0, 1], processes.Value?.Select(p => new object[]
            { p.GpuId, p.ProcessId, p.Name, MiB(p.UsedMiB) }));
        var apiTime = models.DurationMs is { } duration ? $"{duration:0} ms" : "N/A";
        modelStatus.Text = models.Error is not null ? $"Ollama /api/ps unavailable ({apiTime}): {models.Error}" :
            models.Value!.Count == 0 ? $"Ollama /api/ps: {apiTime}; no models loaded." :
            $"/api/ps: {apiTime}. * Size − VRAM is arithmetic, not measured CPU spill; inference activity is not exposed.";
        ReplaceRows(modelGrid, [0], models.Value?.Select(m => new object[]
        {
            m.Name, m.Quantization ?? "N/A", m.ContextLength?.ToString("N0") ?? "N/A",
            Bytes(m.SizeBytes), Bytes(m.VramBytes), Gigabytes(Diagnostics.ModelNotInVramGiB(m)),
            m.ExpiresAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "N/A"
        }));
        var cpu = system.Value?.CpuError is { } error ? $"unavailable ({error})" : Number(system.Value?.CpuPercent, "%");
        runtimeStatus.Text = runtime.Error is not null ? $"Unavailable: {runtime.Error}" :
            $"System CPU: {cpu}. Process CPU is a share of all logical CPUs; working set is resident RAM.";
        ReplaceRows(runtimeGrid, [1], runtime.Value?.Select(p => new object[]
            { p.Name, p.Id, Number(p.CpuPercent, "%"), Bytes(p.WorkingSetBytes), Bytes(p.PrivateBytes), p.Error ?? "Observed" }));
    }

    private void ShowAgent(AgentObservation? observation)
    {
        if (observation is null)
        {
            agentStatus.Text = agentInputError ?? "Choose the agent runner process, not necessarily its model server. Child processes are not included.";
            ReplaceRows(agentGrid, [1], null);
            return;
        }
        var p = observation.Process;
        var activity = p.LastCpuActivityAt is { } last ? last.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "not observed yet";
        var windowsStatus = observation.EventLogError is null ? "Windows crash/hang event check active." :
            $"Windows event check unavailable: {observation.EventLogError}";
        agentStatus.Text = agentInputError ?? (p.Error is not null ? $"{p.Error} {windowsStatus}" :
            $"CPU last increased: {activity} (not proof of request progress). {windowsStatus}");
        agentStatus.Text += agentInputError is null ? "" : " Fix the PID and try again.";
        var exitCode = p.HasExited ? p.ExitCode is { } code ? $"0x{unchecked((uint)code):X8}" : "N/A" : "—";
        ReplaceRows(agentGrid, [1], [new object[]
        {
            p.Name, p.Id, p.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            p.HasExited ? "Exited" : p.Error is not null ? "Unknown" : "Running", Number(p.CpuPercent, "%"),
            Bytes(p.WorkingSetBytes), Bytes(p.PrivateBytes), p.Threads?.ToString() ?? "N/A",
            p.Handles?.ToString() ?? "N/A", exitCode
        }]);
    }

    private List<string> ObserveChanges(TelemetryResult<IReadOnlyList<GpuSample>> gpus,
        TelemetryResult<SystemSample> system, TelemetryResult<IReadOnlyList<RuntimeProcessSample>> runtime,
        TelemetryResult<IReadOnlyList<ModelSample>> models, AgentObservation? agent, PowerStateSample? power)
    {
        var warnings = new Dictionary<string, string>();
        if (gpus.Error is not null) warnings["gpu"] = $"NVIDIA telemetry unavailable: {gpus.Error}";
        else if (gpus.Value!.Count == 0) warnings["gpu"] = "No NVIDIA GPU was reported.";
        else foreach (var gpu in gpus.Value)
        {
            var level = Diagnostics.Headroom(gpu.FreeMiB / 1024, gpu.TotalMiB / 1024);
            if (level is HeadroomLevel.Low or HeadroomLevel.Critical)
                warnings[$"vram:{gpu.Id}"] = $"{level} GPU memory headroom on {gpu.Name}.";
        }
        if (power is { WattProfile: not WattProfile.Max and not WattProfile.Unknown } &&
            gpus.Value is { } list)
        {
            var capped = list.FirstOrDefault(g => g.PowerLimitW is not null);
            if (capped is not null)
            {
                var level = Diagnostics.Headroom(capped.FreeMiB / 1024, capped.TotalMiB / 1024);
                if (level is HeadroomLevel.Low or HeadroomLevel.Critical)
                    warnings["power-cap"] = $"{level} GPU memory headroom while a watt limit is active " +
                        $"({capped.PowerLimitW:0} W of {capped.DefaultPowerLimitW:0} W default); " +
                        "the cap may be throttling the model server.";
            }
        }
        if (system.Error is not null) warnings["system"] = $"System telemetry unavailable: {system.Error}";
        else if (system.Value is { } s)
        {
            var ram = Diagnostics.Headroom(s.PhysicalAvailable / GiB, s.PhysicalTotal / GiB);
            var commit = Diagnostics.Headroom(CommitFree(s) / GiB, s.CommitLimit / GiB);
            if (ram is HeadroomLevel.Low or HeadroomLevel.Critical) warnings["ram"] = $"{ram} available system RAM.";
            if (commit is HeadroomLevel.Low or HeadroomLevel.Critical) warnings["commit"] = $"{commit} Windows commit headroom.";
            if (s.CpuError is not null) warnings["cpu"] = $"System CPU unavailable: {s.CpuError}";
        }
        if (models.Error is not null) warnings["ollama"] = $"Ollama unavailable: {models.Error}";
        if (runtime.Error is not null) warnings["runtime"] = $"Ollama process telemetry unavailable: {runtime.Error}";
        else if (runtime.Value!.Any(p => p.Error is not null)) warnings["runtime"] = "Some Ollama process metrics are unavailable.";
        if (models.Value is { Count: > 0 } && runtime.Value is { Count: 0 })
            warnings["runtime-missing"] = "Ollama reports a loaded model, but no matching local runtime process was observed.";
        if (agent?.Process.Error is { } agentError) warnings["agent"] = $"Agent process details unavailable: {agentError}";
        if (agent?.EventLogError is { } eventError) warnings["agent-events"] = $"Windows crash/hang event check unavailable: {eventError}";

        var changes = new List<string>();
        foreach (var warning in warnings)
        {
            if (!activeWarnings.TryGetValue(warning.Key, out var previous) || previous != warning.Value)
                changes.Add($"Warning: {warning.Value}");
        }
        foreach (var previous in activeWarnings)
            if (!warnings.ContainsKey(previous.Key)) changes.Add($"Resolved: {previous.Value}");
        activeWarnings.Clear();
        foreach (var warning in warnings) activeWarnings.Add(warning.Key, warning.Value);

        if (agent is not null)
        {
            var p = agent.Process;
            var key = (p.Id, p.StartedAt);
            if (p.HasExited && reportedExit != key)
            {
                var code = p.ExitCode is { } exitCode ? $"0x{unchecked((uint)exitCode):X8}" : "unavailable";
                var exitTime = p.ExitedAt is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "time unavailable";
                changes.Add($"Agent process {p.Name} (PID {p.Id}) exited at {exitTime}; code {code}.");
                reportedExit = key;
            }
            foreach (var item in agent.WindowsEvents)
            {
                var description = item.EventId == 1000
                    ? $"crash, exception {item.ExceptionCode ?? "N/A"}, module {item.Module ?? "N/A"}"
                    : $"hang, type {item.HangType ?? "N/A"}";
                changes.Add($"Windows reported {description} for agent PID {p.Id} at {item.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");
            }
        }

        if (models.Value is not null)
        {
            var current = models.Value.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            if (previousModels is not null)
            {
                changes.AddRange(current.Except(previousModels).Select(name => $"Model appeared: {name}"));
                changes.AddRange(previousModels.Except(current).Select(name => $"Model no longer loaded: {name}"));
            }
            previousModels = current;
        }
        if (runtime.Value is not null)
        {
            var current = runtime.Value.Select(p => $"{p.Name} (PID {p.Id})").ToHashSet(StringComparer.Ordinal);
            if (previousProcesses is not null)
            {
                changes.AddRange(current.Except(previousProcesses).Select(name => $"Runtime process appeared: {name}"));
                changes.AddRange(previousProcesses.Except(current).Select(name => $"Runtime process no longer observed: {name}"));
            }
            previousProcesses = current;
        }
        return changes;
    }

    private void AddEvent(string message)
    {
        eventMessages.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        if (eventMessages.Count > 100) eventMessages.RemoveAt(eventMessages.Count - 1);
        events.Lines = eventMessages.ToArray();
    }

    private static GpuSample? LowestHeadroomGpu(IReadOnlyList<GpuSample>? gpus) =>
        gpus?.Where(g => Fraction(g.FreeMiB, g.TotalMiB).HasValue)
            .OrderBy(g => Fraction(g.FreeMiB, g.TotalMiB)).FirstOrDefault();
    private static double CommitFree(SystemSample sample) =>
        sample.CommitLimit > sample.CommitTotal ? sample.CommitLimit - sample.CommitTotal : 0;
    private static double? Fraction(double? free, double? total) =>
        free is >= 0 && total is > 0 && free <= total ? free / total : null;
    private static double? Percent(double? free, double? total) => Fraction(free, total) * 100;
    private static double? RuntimeCpu(IReadOnlyList<RuntimeProcessSample>? processes) =>
        processes is { Count: > 0 } && processes.All(p => p.CpuPercent.HasValue)
            ? Math.Min(100, processes.Sum(p => p.CpuPercent!.Value)) : null;
    private static string Number(double? value, string unit) => value.HasValue ? $"{value:0.0} {unit}" : "N/A";
    private static string Gigabytes(double? value) => value.HasValue ? $"{value:0.00} GiB" : "N/A";
    private static string MiB(double? value) => Gigabytes(value / 1024);
    private static string Bytes(long? value) => Gigabytes(value / GiB);

    private static void ReplaceRows(DataGridView grid, int[] identityColumns, IEnumerable<object[]>? rows)
    {
        var newRows = rows?.ToList() ?? [];
        var sameIdentities = grid.RowCount == newRows.Count &&
            Enumerable.Range(0, newRows.Count).All(row =>
                identityColumns.All(column => Equals(grid.Rows[row].Cells[column].Value, newRows[row][column])));
        if (sameIdentities)
        {
            for (var row = 0; row < newRows.Count; row++)
                for (var column = 0; column < newRows[row].Length; column++)
                    if (!Equals(grid.Rows[row].Cells[column].Value, newRows[row][column]))
                        grid.Rows[row].Cells[column].Value = newRows[row][column];
            return;
        }
        var firstRow = grid.FirstDisplayedScrollingRowIndex;
        grid.Rows.Clear();
        foreach (var row in newRows) grid.Rows.Add(row);
        if (firstRow >= 0 && firstRow < grid.RowCount) grid.FirstDisplayedScrollingRowIndex = firstRow;
    }

    private void RefreshAgentProcesses()
    {
        var text = agentPid.Text;
        var choices = new List<AgentProcessChoice>();
        foreach (var process in Process.GetProcesses().OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var started = process.StartTime.ToLocalTime();
                choices.Add(new AgentProcessChoice(process.Id, process.ProcessName,
                    $"{process.ProcessName} (PID {process.Id}) — started {started:yyyy-MM-dd HH:mm:ss}"));
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or
                                       NotSupportedException)
            {
                choices.Add(new AgentProcessChoice(process.Id, process.ProcessName,
                    $"{process.ProcessName} (PID {process.Id})"));
            }
            finally
            {
                process.Dispose();
            }
        }
        agentPid.BeginUpdate();
        agentPid.Items.Clear();
        foreach (var choice in choices) agentPid.Items.Add(choice);
        agentPid.EndUpdate();
        agentPid.Text = text;
    }

    private void OpenLogFolder()
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GPUDash");
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{folder}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException or InvalidOperationException or Win32Exception)
        {
            agentStatus.Text = $"Could not open the log folder: {ex.Message}";
        }
    }

    private void ViewLogs()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GPUDash");
        var latest = Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "telemetry-*.jsonl").OrderByDescending(p => p).FirstOrDefault()
            : null;
        if (latest is null)
        {
            MessageBox.Show(this, "No local log has been written yet. It appears after the first successful refresh.",
                "GPUDash logs", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "notepad.exe",
                Arguments = $"\"{latest}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException or InvalidOperationException or Win32Exception)
        {
            agentStatus.Text = $"Could not open the log in Notepad: {ex.Message}";
        }
    }

    private void ClearLogs()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GPUDash");
        if (!Directory.Exists(folder))
        {
            MessageBox.Show(this, "No logs to clear — the log folder does not exist yet.",
                "Clear logs", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var confirm = MessageBox.Show(this,
            "Delete all GPU Dash telemetry logs? This cannot be undone.",
            "Clear logs", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
                File.Delete(file);
            agentStatus.Text = "All logs cleared.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException or Win32Exception)
        {
            agentStatus.Text = $"Could not clear all logs: {ex.Message}";
        }
    }

    private void OpenHowTo()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "how2.html");
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "how2.html was not found next to the app. Copy it into the output folder to use this button.",
                "GPUDash guide", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.SecurityException or InvalidOperationException or Win32Exception)
        {
            agentStatus.Text = $"Could not open the guide: {ex.Message}";
        }
    }

    private void ExportRequests()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Export GPU Dash requests",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            DefaultExt = "csv",
            FileName = $"GPUDash-requests-{DateTime.Now:yyyy-MM-dd-HHmmss}.csv"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var requests = requestMonitor.Snapshot();
        var csv = new StringBuilder();
        csv.AppendLine("Source,Started,Model,Endpoint,State,Http status,Elapsed seconds,First output seconds," +
                       "Last output,Tokens per second,Output tokens,Prompt tokens,Prompt seconds,Load seconds,Finish reason,Metric note");
        foreach (var r in requests)
        {
            var elapsed = Math.Max(0, ((r.CompletedAt ?? DateTimeOffset.UtcNow) - r.StartedAt).TotalSeconds);
            var fields = new string[]
            {
                r.Source, r.StartedAt.ToLocalTime().ToString("O"), r.Model ?? "N/A", r.Path,
                r.State, r.HttpStatus?.ToString() ?? "N/A", elapsed.ToString("0.###"),
                r.FirstOutputMs is { } first ? (first / 1000d).ToString("0.###") : "N/A",
                r.LastOutputAt?.ToLocalTime().ToString("O") ?? "N/A",
                r.TokensPerSecond?.ToString("0.###") ?? "N/A",
                r.OutputTokens?.ToString() ?? "N/A",
                r.PromptTokens?.ToString() ?? "N/A",
                r.PromptMs is { } promptMs ? (promptMs / 1000d).ToString("0.###") : "N/A",
                r.LoadMs is { } load ? (load / 1000d).ToString("0.###") : "N/A",
                r.FinishReason ?? "N/A", r.MetricNote ?? "N/A"
            };
            csv.AppendLine(string.Join(",", fields.Select(CsvField)));
        }
        try
        {
            File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(false));
            AddEvent($"Exported {requests.Length} requests to CSV.");
            unsavedEvents.Add($"Exported {requests.Length} requests to CSV.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            agentStatus.Text = $"Could not export requests: {ex.Message}";
        }
    }

    private static string CsvField(string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private sealed record AgentProcessChoice(int Id, string Name, string Display)
    {
        public override string ToString() => Display;
    }

    private static Label CreateStatus() => new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right,
        ForeColor = SystemColors.ControlText, Margin = new Padding(0, 0, 0, 7)
    };

    private static void StyleButton(Button button)
    {
        button.FlatStyle = FlatStyle.System;
        button.UseVisualStyleBackColor = true;
        button.ForeColor = SystemColors.ControlText;
        button.Font = DashboardSizing.Font(9);
        button.Padding = new Padding(10, 4, 10, 4);
        button.Margin = new Padding(0, 3, 8, 3);
        button.Height = Math.Max(button.Height, 30);
    }

    private static void CopyGridRow(DataGridView grid, bool csv)
    {
        if (grid.CurrentRow is null) return;
        var values = grid.CurrentRow.Cells.Cast<DataGridViewCell>()
            .Select(cell => Convert.ToString(cell.Value) ?? "")
            .ToArray();
        Clipboard.SetText(csv
            ? string.Join(",", values.Select(CsvField))
            : string.Join("\t", values));
    }

    private static DataGridView CreateGrid(params string[] columns)
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.None,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
            EnableHeadersVisualStyles = true, GridColor = SystemColors.ControlDark
        };
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders;
        grid.ColumnHeadersDefaultCellStyle.BackColor = SystemColors.Control;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.ControlText;
        grid.ColumnHeadersDefaultCellStyle.Font = DashboardSizing.Font(8.5f, FontStyle.Bold);
        grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
        grid.ColumnHeadersHeight = 34;
        grid.DefaultCellStyle.BackColor = SystemColors.Window;
        grid.DefaultCellStyle.ForeColor = SystemColors.WindowText;
        grid.DefaultCellStyle.Font = DashboardSizing.Font(8.5f);
        grid.DefaultCellStyle.SelectionBackColor = SystemColors.Highlight;
        grid.DefaultCellStyle.SelectionForeColor = SystemColors.HighlightText;
        grid.RowTemplate.Height = Math.Max(30, grid.Font.Height + 8);
        var copyMenu = new ContextMenuStrip();
        var copyText = new ToolStripMenuItem("Copy row");
        var copyCsv = new ToolStripMenuItem("Copy row as CSV");
        copyText.Click += (_, _) => CopyGridRow(grid, false);
        copyCsv.Click += (_, _) => CopyGridRow(grid, true);
        copyMenu.Items.Add(copyText);
        copyMenu.Items.Add(copyCsv);
        grid.ContextMenuStrip = copyMenu;
        grid.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
            {
                grid.ClearSelection();
                grid.Rows[e.RowIndex].Selected = true;
                grid.CurrentCell = grid.Rows[e.RowIndex].Cells[Math.Max(0, e.ColumnIndex)];
            }
        };
        foreach (var name in columns)
        {
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = name, MinimumWidth = 75, SortMode = DataGridViewColumnSortMode.NotSortable,
                FillWeight = name switch
                {
                    "GPU" or "Process" => 150, "GPU UUID" => 180, "Model" or "Started" => 200,
                    "PID" or "State" or "CPU %" or "Threads" or "Handles" => 75, _ => 100
                }
            });
        }
        return grid;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!e.Cancel && proxy.Address is not null &&
            MessageBox.Show(this,
                "The Ollama proxy is running. Closing GPU Dash will interrupt proxied requests and make the proxy address unavailable.",
                "Close GPU Dash?",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !resourcesDisposed)
        {
            resourcesDisposed = true;
            shutdown.Cancel();
            refreshTimer.Stop();
            refreshTimer.Dispose();
            footerToolTip.Dispose();
            agentTelemetry.Dispose();
            proxy.Dispose();
            httpClient.Dispose();
            shutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}
