# GPU Dash

GPU Dash is a Windows dashboard for NVIDIA GPUs, Ollama models and processes,
and an optional agent process. It displays local telemetry and records
diagnostic history; it does not change model or runtime settings.

## Requirements

- Windows with the .NET 10 SDK to build and run from source. The published,
  framework-dependent executable requires the .NET 10 Windows Desktop and
  ASP.NET Core runtimes, including when the optional proxy is off.
- An NVIDIA driver with `nvidia-smi.exe` in the Windows system directory or
  `%ProgramFiles%\NVIDIA Corporation\NVSMI` for GPU telemetry.
- Ollama listening at `127.0.0.1:11434` for model and request telemetry.

GPU Dash can still display available system metrics when NVIDIA or Ollama is
unavailable. The dashboard reports unavailable providers and unsupported fields
as errors or `N/A`.

## Run

From the folder containing `GPUDash.csproj`, run:

```powershell
dotnet run --project .\GPUDash.csproj
```

For a desktop shortcut, publish a release build:

```powershell
dotnet publish .\GPUDash.csproj --configuration Release
```

Create a Windows shortcut to
`bin\Release\net10.0-windows\publish\GPUDash.exe`, or use the **GPU Dash**
desktop shortcut if one has already been created. This is not an installer:
the shortcut depends on the published files remaining in place. Republish after
source changes to update the app launched by the shortcut.

To always launch the latest code, use the **GPU Dash (latest)** desktop
shortcut (or run `run-latest.bat` from this folder). It republishes the
current source and then starts the app, so no manual republish step is needed.

Clean/Build alone does not refresh the `publish` folder: it updates the Debug
or Release build output instead. If the desktop shortcut still shows an older
interface, run the publish command above, then close and reopen GPU Dash.

## Dashboard

The dashboard uses the Windows UI font, native buttons and tabs, and the host's
system colors. On Windows 11, it follows the Windows app light/dark setting at
startup; restart GPU Dash after changing that setting. Windows high-contrast
colors are respected. The app runs in Per-Monitor V2 DPI mode, so it renders
sharply on high-DPI displays and mixed-DPI multi-monitor setups. Compact
spacing is retained without shrinking text.
Headers, metric cards, toolbars, and status messages measure their text and
reflow without shrinking the Windows font. The window enforces a usable minimum
size, bounded by the display's working area; if the content cannot fit on the
display, native scrollbars keep it accessible. The footer stays on one line;
hover over shortened status messages or metric values/details for the full text.

The six top cards show free GPU memory, GPU load, CPU load, available system RAM,
Windows commit headroom, and the context length of the first model returned by
Ollama. If multiple models are loaded, the context card also shows the number
of additional models; see **Models** for the full list.

Below the cards, a full-width **power state** strip shows the active watt-limit
profile (Max / Medium 200 W / Low 125 W / custom cap) and the MSI Afterburner
state: undervolt offset in MHz, a custom voltage-frequency curve, and the
Afterburner power-limit percentage when it differs from the default. The watt
profile is classified from `nvidia-smi` power limits; the Afterburner state is
read from the profile config under
`%ProgramFiles(x86)%\MSI Afterburner\Profiles` for the NVIDIA GPU. A capped or
undervolted GPU is expected to be slower; the strip is amber when the GPU is
below its default power limit, neutral otherwise.

The lower tabs show the selected **Agent process**, **Requests**, **Models**,
**NVIDIA GPUs**, **Ollama processes**, and NVIDIA-reported **GPU processes**.
The GPU table includes utilization, memory-bandwidth utilization, SM clocks
(current and maximum), temperature, and power where available.
Telemetry refresh is targeted at every two seconds; slow providers may delay
updates. The observed-events panel shows recent warnings and changes.

GPU memory is NVIDIA-reported dedicated memory, in GiB. Processes and their
memory are limited to what NVIDIA reports for compute applications; Windows
drivers often do not expose per-process VRAM. GPUs are identified by their
NVIDIA UUID, not a Windows physical index. Other GPU vendors are not yet
supported.

The GPU load tile reports NVIDIA compute utilization for the GPU with the
lowest reported free-memory percentage, matching the GPU selected for the
headroom tile and history graph.

Ollama model values come from `/api/ps`. Configured context is not active
context, and loaded size or reported VRAM must not be interpreted as KV-cache
use. Active context and token throughput are not exposed by this endpoint.
Request metrics are available separately when Ollama reports them through the
optional proxy described below.

### Agent process

The **Agent process** tab lists running processes by name and PID. Select the
agent runner and start time from the list, use **Refresh list** to update it,
or enter a PID manually if the process is not listed. Choose the actual agent
runner where possible; an editor, extension host, and model server may be
different processes. Only the chosen process is watched, not its children. The dashboard
records CPU, working set, private bytes, threads, handles, and the last observed
increase in CPU time. CPU activity does not prove that a request progressed;
low CPU does not prove a stall. When the process exits, its exit time and code
are recorded if Windows permits access. An exit code by itself does not prove
the cause.

While tracking, the dashboard checks the Windows Application log for
Application Error 1000 and Application Hang 1002 reports created after tracking
began. A report is attributed only when its process name, PID, and creation
time match; the exception code, faulting module name or hang type are recorded
when present. Event log access errors are displayed. Windows may not generate
such a report, and these events do not cover every failure.

### Models and process metrics

The **Models** tab shows the response time of Ollama's `/api/ps` metadata request,
not inference latency, and the model expiration time Ollama reports. Expiration
can change and is not proof of an unload or failure.

The **Size − VRAM** column is the difference between two Ollama-reported
values. It can suggest something to investigate, but is not a measurement of
CPU offload or RAM consumption. Process working set is resident RAM; private
bytes are private committed memory, not necessarily resident RAM. Process CPU
is a percentage of all logical CPUs. The process tab covers locally observed
`ollama`, `ollama app`, and `llama-server` processes, not the agent client.
System commit is committed virtual memory against the Windows commit limit,
not page-file usage.

### Charts and warnings

Headroom warnings are heuristics, not crash predictions. A reading is critical
if at most 0.5 GiB or 5% remains; otherwise it is low if at most 1 GiB or 10%
remains.

The chart retains up to ten minutes of in-memory history and cycles through:

- **Headroom**: GPU memory, system RAM, and commit headroom percentages.
- **Activity**: GPU utilization, system CPU, and combined Ollama process CPU.
- **Agent**: GPU utilization, selected agent CPU, and combined Ollama process
  CPU. This chart resets when tracking starts or stops.

GPU readings use the GPU with the lowest free-memory percentage at each sample
and may switch GPUs on multi-GPU systems. Process CPU is a share of all logical
CPUs. Low activity alone does not establish that an agent or request stalled.

## Request monitoring

The **Requests** tab shows a ten-minute request timeline and recent request
details. Bars in the system highlight color are proxy observations; gray bars
are completed requests from Ollama's access log; the amber mark is the first
streamed output observed by the proxy. It retains up to 200 recent entries, while preserving active
requests. The request table includes a **Prompt** column with the prompt
token count and prompt-processing time when Ollama reports them.

Stall detection: while a request is active, if no output is observed for more
than 30 seconds, the observed-events panel records a "request stalled" event
with the silent duration; a "request resumed" event is recorded when output
appears again. These are observations of output silence, not proof of the
cause. The existing charts and the agent's last CPU activity can be
compared by timestamp. These observations do not prove which client sent a
request or why an agent stopped.

### Default-URL clients

For clients using Ollama's default URL, the dashboard follows new inference
entries in `%LOCALAPPDATA%\Ollama\server.log` when that file is available.
This provides completed HTTP status, endpoint, and elapsed time, not live
progress, first-output time, model identity, or token throughput. Log timestamps
have one-second precision. Ollama started outside its Windows app may not write
to this file. The dashboard reports log access errors and starts monitoring at
the current end of the file, not its historical contents. A proxied request can
also appear in the Ollama log, so the two rows can describe the same request.
The monitored endpoints are `/api/chat`, `/api/generate`,
`/v1/chat/completions`, `/v1/completions`, and `/v1/responses`. Other HTTP
endpoints pass through the proxy but are not shown in the request timeline.

### Optional proxy

For more detail, select **Start proxy** in the Requests tab and configure a
client's Ollama base URL to `http://127.0.0.1:2786`. Use **Copy address** to
copy the current proxy URL, or set `OLLAMA_HOST=http://127.0.0.1:2786` for
clients that support that environment variable. The proxy forwards HTTP
requests to `http://127.0.0.1:11434`; it listens only on IPv4 loopback and
rejects non-local browser origins. Any local process can use the proxy while
it is running. The proxy starts off each time GPUDash opens. Clients that cannot
be reconfigured continue using Ollama directly and remain visible only through
the passive data above. Stopping the proxy or closing GPUDash interrupts proxied
requests and leaves clients configured to use it unable to connect until it is
started again. GPUDash does not modify client configuration.
Closing while the proxy is running asks for confirmation because active proxied
requests will be interrupted.

Use **Export requests to CSV** to save the current request snapshot. Right-click
any dashboard table row to copy it as tab-separated text or CSV.

For streamed native Ollama and supported OpenAI-compatible responses, first
output is the time from the proxy receiving the request until it observes a
response item containing text, thinking, or a tool call. It is not necessarily
the first generated token. For non-streaming responses it is `N/A`. Last output
is the time of the most recently observed output item. Native Ollama responses
can provide output-token count, generation tokens/second
(`eval_count / eval_duration`), prompt-token count and prompt-processing time
(`prompt_eval_count` / `prompt_eval_duration`), and model load time on
completion, plus the model name and recognized finish reason when supplied.
OpenAI-compatible responses can supply an output-token count, prompt-token
count (`usage.prompt_tokens` / `usage.input_tokens`), and finish reason;
throughput is `N/A` unless Ollama supplies the required timing. No token count
is inferred from stream chunks. Compressed, oversized, malformed, or unsupported
response formats are forwarded unchanged, with a metrics limitation shown in
the request row. A stream that ends without a recognized completion marker is
flagged. Partial output, HTTP success, and low activity do not prove that an
agent completed its work.

## Diagnostic logs

While the dashboard is open, a JSON Lines log is written under
`%LOCALAPPDATA%\GPUDash\telemetry-YYYY-MM-DD.jsonl`. It records samples
approximately every ten seconds and writes observed events on a refresh.
Use **Open log folder** in the footer to open this directory in File Explorer,
or **View logs** to open the latest log file in Notepad. **Clear logs**
deletes every file in the log folder after a confirmation prompt. **How to use**
opens the bundled `how2.html` troubleshooting guide in the default browser.
Entries can include model names, GPU identifiers (with clocks and
memory-bandwidth utilization), process names and IDs, memory and CPU
measurements, provider errors, matching Windows crash/hang details, request
endpoints, timings, status, output and prompt token metrics, and
stall/resume events. Each snapshot carries a `SchemaVersion` (currently 3)
so log consumers can detect format changes.
The GPUDash logs do **not** contain prompts or responses. The proxy reads
response content transiently to detect output and extract metrics. Ollama's
own logs are separate and are not controlled by GPUDash.

GPUDash log files are not automatically deleted. Logging errors appear in the
dashboard, and observed events are retried when logging resumes. Sampling can
miss short spikes; a model unloading or process disappearing does not establish
a crash. The dashboard cannot observe the agent's internal state or reliably
identify its requests. Correlate timestamps with the agent and Ollama logs.

## Troubleshooting

- **NVIDIA unavailable:** check the driver and the `nvidia-smi.exe` locations
  under [Requirements](#requirements). Per-process VRAM may still be `N/A`.
- **Ollama unavailable or no request rows:** check that Ollama is running at
  `127.0.0.1:11434`. Passive monitoring only reads new, supported inference
  entries from the local Ollama log, and that log may not be present.
- **Proxy cannot start:** check the Requests tab for the error and whether
  another process is already listening on port `2786`.
- **First output or token metrics show `N/A`:** direct requests do not provide
  these metrics to GPUDash. Proxy metrics also depend on response format,
  streaming, and the fields Ollama returns.
- **Desktop shortcut runs an older build:** republish as described in
  [Run](#run); rebuilding the source alone does not update the published app.

## Regression checks

From the folder containing `GPUDash.csproj`, run:

```powershell
dotnet run --project ..\GPUDash.Tests
```

Add `-- --live` to also check the installed NVIDIA driver, Ollama server, and
live Ollama proxy passthrough. The ordinary checks use a local mock server for
proxy streaming and failure cases.

For a guided walkthrough of using the dashboard to debug stalled, looping, or
crashing coding agents, see [QUICKSTART.md](./QUICKSTART.md). For
implementation architecture and coding-agent context, see
[context.md](./context.md).
