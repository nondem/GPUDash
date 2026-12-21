# GPU Dash quickstart: debugging stalled, looping, or crashing coding agents

GPU Dash is an observational dashboard. It shows you what the GPU, Ollama, and
your agent process were doing, so you can tell *why* a local LLM agent stopped
making progress. It does not change any settings and does not prove causation
by itself — it gives you timestamps to correlate.

## 1. Set it up once

1. Start Ollama (it must be listening at `127.0.0.1:11434`).
2. Launch GPU Dash:
   ```powershell
   dotnet run --project .\GPUDash.csproj
   ```
3. **Agent process tab:** pick your agent's runner process from the list
   (or type its PID). Choose the actual runner — an editor, extension host,
   and model server are different processes.
4. **Requests tab (optional but recommended):** click **Start proxy**, then
   point your agent's Ollama base URL at `http://127.0.0.1:2786` (or set
   `OLLAMA_HOST=http://127.0.0.1:2786`). This unlocks first-output time,
   token throughput, and finish reasons. Without the proxy you still get
   completed requests from Ollama's access log, but with less detail.
5. Leave the dashboard open while you reproduce the problem. It samples every
   2 seconds and writes a diagnostic log automatically.

## 2. When the agent stalls (stops responding)

Work through this checklist in order:

1. **Top cards:** Is GPU memory free critical (≤ 0.5 GiB or 5%) or low
   (≤ 1 GiB or 10%)? Is system RAM or commit headroom exhausted? If yes, the
   stall is likely memory pressure — the model may be spilling to CPU.
2. **Agent process tab:** Is the agent's CPU at 0%?
   - CPU at 0% *and* a request is active in the Requests tab → the agent is
     waiting on Ollama. Check the next step.
   - CPU at 0% *and* no active request → the agent is blocked somewhere else
     (network, file lock, waiting on user input). GPU Dash can't see that;
     check the agent's own logs.
   - CPU high → the agent is working (or spinning); compare with the
     **Agent** chart to see if CPU activity stopped at the same time as the
     stall.
3. **Requests tab:** Is there an active (in-progress) request?
   - Active request with no first-output time for a long time → Ollama is
     slow to start generating. Check the **Activity** chart: GPU utilization
     near 0% means the model isn't actually computing (possibly loading,
     swapping, or stuck).
   - Active request with first output long ago but no completion → generation
     is slow. Compare tokens/s against a known-good run.
   - No active request and the agent is idle → the request never reached
     Ollama. The problem is in the agent or its network path, not the model.
4. **Models tab:** Is the model still loaded? If it disappeared, Ollama
   unloaded it (see expiration time) and the next request pays a reload cost.
5. **Ollama processes tab:** Is `ollama`/`llama-server` CPU near 0% while a
   request is active? That points at a hang inside Ollama rather than slow
   inference.

## 3. When the agent loops (repeats the same work)

Loops are usually an agent-logic problem, but GPU Dash can show the pattern:

1. **Requests tab:** look for a repeating sequence of endpoints and models
   (e.g., the same `/api/chat` call every few seconds). The timeline bars make
   the cadence visible.
2. Compare **tokens/s** and **Tokens** across the repeated requests. Identical
   short responses suggest the model is returning the same answer; long
   responses with low throughput suggest the agent is re-processing the same
   context.
3. **Agent process tab:** watch CPU and working set. A steadily growing
   working set across loop iterations suggests unbounded context growth.
4. **Models tab:** confirm the same model is serving every request — a loop
   that alternates models is a routing problem, not a model problem.
5. When you have the pattern, use **Export requests to CSV** to save the
   request history for analysis or to attach to a bug report.

## 4. When the agent crashes or exits

1. **Agent process tab:** when the tracked process exits, GPU Dash records the
   exit time and exit code (if Windows allows). The exit code alone does not
   prove the cause.
2. GPU Dash also checks the Windows Application log for **Application Error
   1000** (crash) and **Application Hang 1002** (hang) reports that match the
   process name, PID, and creation time. If one appears in the observed-events
   panel, it includes the exception code and faulting module when available.
3. **Observed events panel** (top right): scan for warnings around the crash
   time — memory headroom dropping to critical, the model unloading, Ollama
   process changes, or proxy errors.
4. **Diagnostic log:** click **View logs** in the footer to open the latest
   `telemetry-*.jsonl` in Notepad. Each line is a timestamped snapshot with
   GPU, system, model, request, and agent data. Find the lines bracketing the
   crash time — they show the last known-good state.
5. If no crash event was recorded, the process may have been killed externally
   (OOM, user, watchdog). Check the system RAM and commit cards in the log
   lines just before the exit.

## 5. After the incident

- **View logs** (footer) → Notepad with the latest log; **Open log folder** →
  the full history under `%LOCALAPPDATA%\GPUDash\`.
- **Export requests to CSV** (Requests tab) for the request history.
- Right-click any table row to copy it as tab-separated text or CSV.
- Correlate GPU Dash timestamps with the agent's own logs and Ollama's log —
  GPU Dash shows *what was happening*, the agent's logs show *what it was
  trying to do*.

## Things GPU Dash cannot tell you

- Why the agent's internal logic chose an action (it can't see the agent's
  state or prompts).
- Whether a request "succeeded" semantically — HTTP 200 and partial output do
  not prove the agent completed its work.
- Per-process VRAM on most Windows drivers (shown as `N/A`).
- Anything about non-NVIDIA GPUs.

Measurements are evidence, not proof. When in doubt, reproduce with the
proxy enabled and keep the dashboard open the whole time.
