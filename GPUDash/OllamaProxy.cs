using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GPUDash;

internal sealed class OllamaProxy(RequestMonitor monitor, int port = 2786, Uri? upstream = null) : IDisposable
{
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };
    private readonly Uri target = upstream ?? new Uri("http://127.0.0.1:11434");
    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object sync = new();
    private WebApplication? app;
    private CancellationTokenSource? active;
    private string? address;
    private bool starting;
    private bool disposed;
    public string? Address { get { lock (sync) return address; } }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (app is not null || starting) throw new InvalidOperationException("The proxy is already running or starting.");
            starting = true;
        }
        WebApplication? server = null;
        var stopping = new CancellationTokenSource();
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = null;
                options.Limits.MinRequestBodyDataRate = null;
                options.Limits.MinResponseDataRate = null;
                options.Listen(IPAddress.Loopback, port);
            });
            server = builder.Build();
            server.Run(context => ForwardAsync(context, stopping.Token));
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            var listeningAddress = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();
            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                address = listeningAddress;
                active = stopping;
                app = server;
            }
        }
        catch
        {
            stopping.Cancel();
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
            stopping.Dispose();
            throw;
        }
        finally { lock (sync) starting = false; }
    }

    public async Task StopAsync()
    {
        WebApplication? server;
        CancellationTokenSource? stopping;
        lock (sync)
        {
            server = app;
            if (server is null) return;
            stopping = active;
            app = null;
            active = null;
            address = null;
        }
        stopping!.Cancel();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await server.StopAsync(timeout.Token).ConfigureAwait(false); }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            stopping.Dispose();
        }
    }

    public void Dispose()
    {
        lock (sync) disposed = true;
        StopAsync().GetAwaiter().GetResult();
        client.Dispose();
    }

    private async Task ForwardAsync(HttpContext context, CancellationToken stopping)
    {
        if (!IsLocalHost(context.Request.Host.Host) || !IsAllowedOrigin(context.Request.Headers.Origin.ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var path = context.Request.Path.Value ?? "/";
        var observed = HttpMethods.IsPost(context.Request.Method) && OllamaLogReader.IsInferencePath(path);
        var startTimestamp = Stopwatch.GetTimestamp();
        var started = DateTimeOffset.UtcNow;
        var id = observed ? monitor.Start("Proxy", path, started) : 0;
        var targetUri = new Uri(target.GetLeftPart(UriPartial.Authority) + context.Request.GetEncodedPathAndQuery());
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), targetUri);
        if (context.Request.ContentLength.HasValue ||
            context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            request.Content = new StreamContent(context.Request.Body);
        foreach (var header in context.Request.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) || IsHopHeader(context.Request.Headers, header.Key))
                continue;
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token).ConfigureAwait(false);
            context.Response.StatusCode = (int)response.StatusCode;
            if (observed) monitor.Update(id, r => r with { HttpStatus = (int)response.StatusCode });
            foreach (var header in response.Headers.Concat(response.Content.Headers))
                if (!IsHopHeader(response, header.Key)) context.Response.Headers[header.Key] = header.Value.ToArray();

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            using var parser = observed && response.IsSuccessStatusCode
                ? new ResponseObserver(monitor, id, startTimestamp, mediaType, response.Content.Headers.ContentEncoding.Count > 0) : null;
            await using var body = await response.Content.ReadAsStreamAsync(cancel.Token).ConfigureAwait(false);
            var buffer = new byte[16384];
            int count;
            while ((count = await body.ReadAsync(buffer, cancel.Token).ConfigureAwait(false)) != 0)
            {
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, count), cancel.Token).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(cancel.Token).ConfigureAwait(false);
                parser?.Append(buffer.AsSpan(0, count));
            }
            parser?.Finish();
            if (observed) monitor.Update(id, r => r with
            {
                CompletedAt = DateTimeOffset.UtcNow, State = "HTTP ended", HttpStatus = (int)response.StatusCode
            });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (observed) monitor.Update(id, r => r with { CompletedAt = DateTimeOffset.UtcNow, State = "Canceled" });
            context.Abort();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (observed) monitor.Update(id, r => r with
            {
                CompletedAt = DateTimeOffset.UtcNow, State = "Connection error",
                HttpStatus = context.Response.HasStarted ? r.HttpStatus : StatusCodes.Status502BadGateway
            });
            if (!context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsync("Ollama proxy: upstream connection failed.", CancellationToken.None).ConfigureAwait(false);
            }
            else context.Abort();
        }
    }

    private static bool IsLocalHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "::1";

    private static bool IsAllowedOrigin(string origin) =>
        string.IsNullOrEmpty(origin) || Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "http" || uri.Scheme == "https") && IsLocalHost(uri.Host);

    private static bool IsHopHeader(IHeaderDictionary headers, string key) =>
        HopHeaders.Contains(key) || headers.Connection.ToString().Split(',').Any(value => value.Trim().Equals(key, StringComparison.OrdinalIgnoreCase));

    private static bool IsHopHeader(HttpResponseMessage response, string key) =>
        HopHeaders.Contains(key) || response.Headers.Connection.Any(value => value.Equals(key, StringComparison.OrdinalIgnoreCase));
}

internal sealed class ResponseObserver : IDisposable
{
    private const int MaxPayload = 1024 * 1024;
    private readonly RequestMonitor monitor;
    private readonly long id;
    private readonly long started;
    private readonly bool ndjson;
    private readonly bool sse;
    private readonly bool json;
    private readonly MemoryStream pending = new();
    private bool discard;
    private bool finished;

    public ResponseObserver(RequestMonitor monitor, long id, long started, string? contentType, bool compressed)
    {
        this.monitor = monitor;
        this.id = id;
        this.started = started;
        ndjson = !compressed && string.Equals(contentType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase);
        sse = !compressed && string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
        json = !compressed && string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase);
        if (!ndjson && !sse && !json)
            SetWarning(compressed ? "Compressed response; metrics unavailable" : "Unsupported response format; metrics unavailable");
    }

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (!ndjson && !sse && !json) return;
        foreach (var b in bytes)
        {
            if ((ndjson || sse) && b == '\n')
            {
                if (!discard) Parse(pending.ToArray(), streaming: true);
                pending.SetLength(0);
                discard = false;
            }
            else if (!discard)
            {
                if (pending.Length < MaxPayload) pending.WriteByte(b);
                else
                {
                    pending.SetLength(0);
                    discard = true;
                    SetWarning("Response item too large; some metrics unavailable");
                }
            }
        }
    }

    public void Finish()
    {
        if (!discard && pending.Length > 0) Parse(pending.ToArray(), ndjson || sse);
        if ((ndjson || sse) && !finished)
            SetWarning("Stream ended without a completion marker");
    }

    public void Dispose() => pending.Dispose();

    private void Parse(byte[] bytes, bool streaming)
    {
        var text = Encoding.UTF8.GetString(bytes).Trim();
        if (sse)
        {
            if (!text.StartsWith("data:", StringComparison.Ordinal)) return;
            text = text[5..].Trim();
            if (text == "[DONE]") { finished = true; return; }
        }
        if (text.Length == 0) return;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True ||
                root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() is "response.completed" or "response.failed") finished = true;
            if (root.TryGetProperty("type", out var eventType) && eventType.ValueKind == JsonValueKind.String &&
                eventType.GetString() == "response.failed") SetWarning("Response reported an error");
            if (root.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
                SetWarning("Response reported an error");
            var output = HasOutput(root);
            var now = DateTimeOffset.UtcNow;
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var count = Integer(root, "eval_count") ?? UsageCount(root);
            var duration = Integer(root, "eval_duration");
            var load = Integer(root, "load_duration");
            var promptCount = Integer(root, "prompt_eval_count") ?? PromptCount(root);
            var promptDuration = Integer(root, "prompt_eval_duration");
            var model = String(root, "model");
            var reason = FinishReason(root);
            monitor.Update(id, r => r with
            {
                FirstOutputMs = streaming && output ? r.FirstOutputMs ?? elapsed : r.FirstOutputMs,
                LastOutputAt = output ? now : r.LastOutputAt,
                OutputTokens = count ?? r.OutputTokens,
                TokensPerSecond = count is >= 0 && duration is > 0 ? count.Value * 1_000_000_000d / duration.Value : r.TokensPerSecond,
                LoadMs = load.HasValue ? load.Value / 1_000_000d : r.LoadMs,
                Model = model ?? r.Model,
                FinishReason = reason ?? r.FinishReason,
                PromptTokens = promptCount ?? r.PromptTokens,
                PromptMs = promptDuration.HasValue ? promptDuration.Value / 1_000_000d : r.PromptMs
            });
        }
        catch (JsonException)
        {
            SetWarning("Invalid response data; some metrics unavailable");
        }
    }

    private void SetWarning(string message) => monitor.Update(id, r => r with
    {
        MetricNote = r.MetricNote is null ? message :
            r.MetricNote.Contains(message, StringComparison.Ordinal) ? r.MetricNote : $"{r.MetricNote}; {message}"
    });

    private static long? Integer(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static string? String(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is { Length: > 0 and <= 256 } && !text.Any(char.IsControl) ? text : null;
    }

    private static string? FinishReason(JsonElement root)
    {
        var reason = String(root, "done_reason");
        if (reason is null && root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            foreach (var choice in choices.EnumerateArray())
                if (choice.ValueKind == JsonValueKind.Object && (reason = String(choice, "finish_reason")) is not null) break;
        return reason is "stop" or "length" or "tool_calls" or "function_call" or "content_filter" or
            "load" or "unload" or "error" ? reason : null;
    }

    private static long? UsageCount(JsonElement root)
    {
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            return Integer(usage, "completion_tokens") ?? Integer(usage, "output_tokens");
        if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
            return UsageCount(response);
        return null;
    }

    private static long? PromptCount(JsonElement root)
    {
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            return Integer(usage, "prompt_tokens") ?? Integer(usage, "input_tokens");
        if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
            return PromptCount(response);
        return null;
    }

    private static bool HasOutput(JsonElement root)
    {
        if (NonEmptyString(root, "response") || NonEmptyString(root, "thinking")) return true;
        if (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
            type.GetString() is "response.output_text.delta" or "response.reasoning_text.delta" or "response.function_call_arguments.delta" &&
            NonEmptyString(root, "delta")) return true;
        if (root.TryGetProperty("message", out var message) && HasMessageOutput(message)) return true;
        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            foreach (var choice in choices.EnumerateArray())
                if (choice.ValueKind == JsonValueKind.Object &&
                    (NonEmptyString(choice, "text") ||
                     choice.TryGetProperty("delta", out var delta) && HasMessageOutput(delta) ||
                     choice.TryGetProperty("message", out var item) && HasMessageOutput(item))) return true;
        return false;
    }

    private static bool HasMessageOutput(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object &&
        (NonEmptyString(item, "content") || NonEmptyString(item, "thinking") ||
         NonEmptyString(item, "reasoning") || NonEmptyString(item, "reasoning_content") ||
         item.TryGetProperty("tool_calls", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0);

    private static bool NonEmptyString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString());
}
