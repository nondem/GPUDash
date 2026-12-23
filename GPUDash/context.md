# GPU Dash: coding-agent context

This document describes the current implementation and its important
constraints. See [README.md](./README.md) for user-facing setup and behavior;
check the code before relying on details that may have changed.

## Purpose and scope

GPU Dash is a local Windows dashboard for observing NVIDIA GPU headroom,
Ollama models and processes, and one user-selected agent process. It helps
correlate request activity and resource usage when a local LLM agent appears
slow or idle. It is an observational tool, not a model manager or a crash
diagnosis engine. It does not change model or client settings.

Measurements are evidence, not proof of a stalled request or the cause of an
exit. Preserve the distinction between unavailable, zero, and valid readings.
Never infer token counts from chunks, active context from configured context,
CPU offload from model-size arithmetic, or agent progress from CPU use.

## Project layout

- [GPUDash.csproj](./GPUDash.csproj): .NET 10 Windows Forms executable with
  nullable reference types and an ASP.NET Core framework reference for Kestrel.
- [run-latest.bat](./run-latest.bat): republishes the Release build and
  launches it; target of the **GPU Dash (latest)** desktop shortcut.
- [Program.cs](./Program.cs): STA WinForms entry point.
- [Form1.cs](./Form1.cs): application composition, refresh orchestration,
  dashboard state, agent selection, proxy controls, event transitions, and
  diagnostic logging.
- [DashboardControls.cs](./DashboardControls.cs): custom metric cards and
  ten-minute, in-memory history charts.
- [RequestTimeline.cs](./RequestTimeline.cs): custom request timeline drawing.
- [NvidiaTelemetry.cs](./NvidiaTelemetry.cs): `nvidia-smi` queries, CSV
  parsing, GPU/process records, and `TelemetryResult<T>`.
- [OllamaTelemetry.cs](./OllamaTelemetry.cs): `/api/ps` request and model
  response parsing.
- [SystemTelemetry.cs](./SystemTelemetry.cs): Windows memory/system CPU APIs
  and sampled Ollama-process metrics.
- [AgentTelemetry.cs](./AgentTelemetry.cs): selected process sampling, exit
  detection, and Windows crash/hang event matching.
- [RequestMonitoring.cs](./RequestMonitoring.cs): thread-safe request store and
  incremental reader for Ollama's access log.
- [OllamaProxy.cs](./OllamaProxy.cs): optional local HTTP proxy and incremental
  response-metadata observer.
- [Diagnostics.cs](./Diagnostics.cs): headroom heuristics, model-size
  arithmetic, diagnostic snapshot, and JSON Lines recorder.
- [PowerStateTelemetry.cs](./PowerStateTelemetry.cs): watt-profile
  classification from `nvidia-smi` power limits and MSI Afterburner profile
  config parsing (undervolt, custom VF curve, Afterburner power cap).
- [how2.html](./how2.html): self-contained troubleshooting guide copied to the
  output directory and opened by the footer **How to use** button.
- [GPUDash.Tests](../GPUDash.Tests/GPUDash.Tests.csproj): sibling console-based
  regression harness; it links application source files rather than referencing
  the application project. Add new source files to its compile list when tests
  need them.

The solution file includes the app, not the sibling regression project.
`bin`, `obj`, and `.vs` are generated or local tooling data.

## Refresh and UI flow

`Form1` starts a two-second WinForms timer on `Shown` and triggers an initial
refresh. `RefreshTelemetryAsync` prevents overlapping refreshes. NVIDIA GPU and
compute-process queries and the Ollama model request run asynchronously;
system/process, selected-agent, and passive-log reads run on a worker via
`Task.Run`. After all finish, the UI continuation updates cards, grids, charts,
warning transitions, request observations, and the diagnostic recorder.
Providers return typed records and explicit errors; `null` metric fields become
`N/A`, not zero. Slow providers can delay the effective refresh interval.

UI controls are created in code. The bottom tabs are a native WinForms
`TabControl` created in `Form1.CreateTabs`; each `TabPage` wraps one of the
existing dashboard `Panel`s, so the page control trees are unchanged. Keep the
panels and their control trees when changing tabs.

The dashboard uses Windows system colors (`SystemColors.Window`, `WindowText`,
`Control`, `ControlText`, `Highlight`) rather than a hardcoded palette.
`Application.SetColorMode(SystemColorMode.System)` in `Program.cs` makes the
app follow the Windows light/dark setting, and `DashboardTheme` in
`DashboardControls.cs` provides the warning/error accents (amber and red, with
high-contrast fallbacks). Do not reintroduce hardcoded dark colors.

Sizing is DPI-aware: `DashboardSizing` in `DashboardControls.cs` exposes
`Pixels(pixels, deviceDpi)` for converting the design-pixel constants used
throughout the layout, and `SystemFont` (`SystemFonts.MessageBoxFont`) is the
app-wide default font set in `Program.cs`. The project sets
`ApplicationHighDpiMode` to `PerMonitorV2`. `Form1.UpdateDashboardLayout`
measures the footer, tabs, cards, and toolbars to compute the required
dashboard size, sets `AutoScrollMinSize` for native scrolling, and clamps
`MinimumSize` to the display working area so the window is always usable.

The regression harness constructs the form on an STA thread, switches the
tabs, and draws the request view; a successful build alone does not test form
startup.

The Agent tab uses a process picker with PID/manual-PID fallback. The Requests
tab provides proxy-address copy, CSV export, and row-copy context menus. The
footer has a **Clear logs** button (confirmation prompt, then deletes every
file in the log folder), a **How to use** button (opens `how2.html` next to the
app), an **Open log folder** button that opens the local diagnostic-log
directory in File Explorer, and a **View logs** button that opens the latest
`telemetry-*.jsonl` in Notepad (or reports that no log exists yet). Closing
with the proxy active requires confirmation.

Under the metric cards, a full-width `powerState` label (column span 6) shows
the classified watt profile and Afterburner state. `BuildPowerState` picks the
first GPU with a valid power limit, locates the NVIDIA profile config under
`%ProgramFiles(x86)%\MSI Afterburner\Profiles` (matching `VEN_10DE`, preferring
the GPU's device ID), and `PowerStateTelemetry.Build` classifies the profile:
`Max` when the active limit is within 10 W of the default, `Medium` near 200 W,
`Low` near 125 W, otherwise `Capped`. Undervolt is active when the Startup
`CoreClkBoost` is negative (or zero against a positive default); a custom VF
curve is Startup `VFCurve` differing from Defaults; the Afterburner cap is
reported when Startup `PowerLimit` differs from Defaults. The label is amber
for Low/Medium/Capped, neutral otherwise.

The GPU card and both activity views use the GPU with the lowest valid
free-memory percentage, which can change between samples. The model-context
card uses the first model returned by `/api/ps`. `HistoryChart` retains ten
minutes and breaks a line for missing readings or sample gaps over six seconds.
The agent chart resets when tracking starts or stops.

`Form1` owns shutdown cancellation, its HTTP client, timer, agent tracker, and
proxy. Preserve UI-thread updates, cancellation, disposal, and the
`AgentObservation.Generation` check that rejects a stale sample after tracking
changes.

## Telemetry and metric semantics

- NVIDIA data comes from two independent `nvidia-smi` CSV queries, one for
  GPUs and one for compute processes. The GPU query requests 13 fields:
  uuid, name, memory total/used/free, `utilization.gpu`,
  `utilization.memory`, temperature, power draw/limit/default limit,
  `clocks.sm`, and `clocks.max.sm`. The executable is looked up in the
  Windows system directory and then `%ProgramFiles%\NVIDIA Corporation\NVSMI`;
  queries have a five-second timeout. Preserve quoted CSV fields, UUID-based
  GPU identity, and nullable driver-dependent metrics.
- `OllamaTelemetry` requests `http://127.0.0.1:11434/api/ps` with a four-second
  client timeout. The response duration is metadata-request latency, not
  inference latency. An empty model list is different from an unavailable or
  malformed provider response.
- `SystemTelemetry` uses Windows `GetPerformanceInfo` and `GetSystemTimes`.
  It samples processes named `ollama`, `ollama app`, and `llama-server`;
  process identity uses PID plus start time. Process CPU is a percentage of all
  logical CPUs, calculated from CPU-time deltas and monotonic elapsed time.
  The first CPU sample has no rate. Working set is resident RAM; private bytes
  and Windows commit are not equivalent to resident RAM or page-file usage.
- `AgentTelemetry` tracks only the chosen PID, not children. It keeps a process
  handle and generation, and retains observed exit information. Windows
  Application Error 1000 and Application Hang 1002 reports are attributed only
  when name, PID, and creation time all match. Event-log errors are surfaced;
  not every failure produces a matching event.
- `Diagnostics.Headroom` is a heuristic: critical at <= 0.5 GiB or <= 5%
  free; otherwise low at <= 1 GiB or <= 10% free. `ModelNotInVramGiB` is
  arithmetic on two reported numbers, not a measurement of CPU spill.
- `PowerStateTelemetry` classifies the watt profile from `nvidia-smi`
  `power.limit` / `power.default_limit` (Max within 10 W of default, Medium
  near 200 W, Low near 125 W, otherwise Capped) and parses the MSI Afterburner
  profile config for undervolt (`CoreClkBoost`), custom VF curve, and the
  Afterburner power cap. The config is read-only; GPUDash never writes it.

## Request monitoring and privacy

Two independent observation paths feed `RequestMonitor` and can describe the
same request:

1. `OllamaLogReader` follows new, complete access-log lines from
   `%LOCALAPPDATA%\Ollama\server.log`, starting at the current end. It handles
   partial reads and rotation/truncation. It can report completed HTTP endpoint,
   status, and elapsed time, not live token data or client identity. Ollama
   may not write this file; access and recognizable-format errors are reported.
2. The opt-in `OllamaProxy` listens on `127.0.0.1:2786` and forwards to
   `127.0.0.1:11434`. It is off on startup, checks local Host/Origin, and is
   accessible to local processes. Clients must be configured to use it.
   Stopping it or closing the app interrupts proxied requests.

Both paths monitor POSTs to `/api/chat`, `/api/generate`,
`/v1/chat/completions`, `/v1/completions`, and `/v1/responses`. Other HTTP
paths are forwarded by the proxy but not placed on the request timeline.
`RequestMonitor` is shared across background request handlers and the UI;
its lock protects mutations and snapshots. It trims completed entries toward
200 while retaining active requests.

Proxy forwarding streams data to the client before inspecting it, without
rewriting response bodies. Preserve streaming, HTTP status, query strings,
header handling, cancellation, connection errors, and bounded observation
buffers. `ResponseObserver` understands native NDJSON/JSON and supported
OpenAI-style SSE. It records only response metadata: first streamed
text/thinking/tool output, last output, reported counts and durations, model,
and recognized finish reason. First output is not necessarily the first token;
non-streaming responses do not have a first-output measurement. Native
`eval_count / eval_duration` gives tokens per second after converting
nanoseconds; `prompt_eval_count` / `prompt_eval_duration` supply the
prompt-token count and prompt-processing time. OpenAI-compatible responses
supply the prompt-token count from `usage.prompt_tokens` or
`usage.input_tokens` (via the `PromptCount` helper, which also recurses into
`response`). Compressed, malformed, oversized, or unsupported responses may
still be forwarded but have incomplete metrics and a visible note.

Do not persist prompts, responses, raw access-log lines, or client credentials
in GPUDash telemetry. The proxy must transiently inspect response data to detect
output and extract metrics. Ollama's own logs are separate and outside
GPUDash's control.

## Diagnostic persistence

`DiagnosticRecorder` writes daily
`%LOCALAPPDATA%\GPUDash\telemetry-YYYY-MM-DD.jsonl` files. Snapshots normally
occur about every ten seconds; pending events cause an earlier write on a
refresh. Events include warnings, model/process changes, agent and request
transitions (including stall/resume), and proxy status. Each snapshot carries
a `SchemaVersion` (currently 3) and records the request samples (model,
endpoint, state, HTTP status, first/last output, tokens/s, output tokens,
prompt tokens, prompt seconds, load, finish reason), GPU compute processes,
the Ollama log-reader error when present, and the selected-agent observation.
No automatic log retention is implemented.

`Form1.ObserveRequests` tracks per-request output silence: a running request
with no output for more than 30 seconds (`StallThreshold`) emits a one-time
"request stalled" event; output resuming emits "request resumed". Flags are
kept in `requestStalled` and cleared on completion or when the request is no
longer retained.
Logging errors appear in the UI and pending events remain for retry.

`Form1` snapshots `unsavedEvents` before awaiting a write and removes only that
recorded prefix after success. Preserve this when changing logging: UI actions
can append new events while the write is in flight.

## Build, run, and verify

Run these commands from the directory containing `GPUDash.csproj`, on Windows
with the .NET 10 SDK:

```powershell
dotnet build .\GPUDash.slnx
dotnet run --project .\GPUDash.csproj
dotnet run --project ..\GPUDash.Tests
```

The regression harness is an executable, not an xUnit/NUnit/MSTest project.
It covers form construction/tab switching, parsing and error paths, diagnostics,
a child process, and local mock-proxy streaming/lifecycle cases. For optional
live checks against the installed NVIDIA driver and Ollama server:

```powershell
dotnet run --project ..\GPUDash.Tests -- --live
```

Live checks depend on local hardware/services. Prefer the non-live checks for
repeatable development; do not generate model requests or alter a user's Ollama
configuration merely to test. The tests use temporary files, ephemeral loopback
ports, and a short-lived child process.

For the desktop shortcut, publish with
`dotnet publish .\GPUDash.csproj --configuration Release`. Its target is
`bin\Release\net10.0-windows\publish\GPUDash.exe`; a normal debug build does
not update that published executable. `run-latest.bat` (the **GPU Dash
(latest)** desktop shortcut) republishes and launches in one step, so it always
runs the current code. The framework-dependent app requires the
.NET 10 Windows Desktop and ASP.NET Core runtimes, even when the proxy is off.
