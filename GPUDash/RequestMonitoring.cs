using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GPUDash;

internal sealed record RequestSample(long Id, string Source, string Path, DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt, string State, int? HttpStatus, double? FirstOutputMs,
    DateTimeOffset? LastOutputAt, double? TokensPerSecond, long? OutputTokens, double? LoadMs,
    string? Model, string? FinishReason, string? MetricNote,
    long? PromptTokens, double? PromptMs);

internal sealed class RequestMonitor
{
    private readonly object sync = new();
    private readonly List<RequestSample> requests = [];
    private long nextId;

    public long Start(string source, string path, DateTimeOffset startedAt)
    {
        lock (sync)
        {
            var id = ++nextId;
            requests.Add(new RequestSample(id, source, path, startedAt, null, "Running", null, null, null, null, null, null, null, null, null, null, null));
            Trim();
            return id;
        }
    }

    public void Update(long id, Func<RequestSample, RequestSample> update)
    {
        lock (sync)
        {
            var index = requests.FindIndex(r => r.Id == id);
            if (index >= 0) requests[index] = update(requests[index]);
            Trim();
        }
    }

    public void AddCompleted(string source, string path, DateTimeOffset ended, double durationMs, int status)
    {
        var id = Start(source, path, ended.AddMilliseconds(-durationMs));
        Update(id, r => r with { CompletedAt = ended, State = "HTTP ended", HttpStatus = status });
    }

    public RequestSample[] Snapshot()
    {
        lock (sync) return requests.OrderByDescending(r => r.StartedAt).ToArray();
    }

    private void Trim()
    {
        while (requests.Count > 200)
        {
            var index = requests.FindIndex(r => r.CompletedAt is not null);
            if (index < 0) break;
            requests.RemoveAt(index);
        }
    }
}

internal sealed class OllamaLogReader(string path, RequestMonitor monitor)
{
    private const int MaxReadBytes = 256 * 1024;
    private const int MaxLineLength = 8192;
    private static readonly Regex AccessLine = new(
        @"^\[GIN\]\s+(?<time>\d{4}/\d{2}/\d{2} - \d{2}:\d{2}:\d{2})\s*\|\s*(?<status>\d{3})\s*\|\s*(?<duration>[^|]+)\|\s*[^|]*\|\s*POST\s+""(?<path>[^""?]+)(?:\?[^""]*)?""\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DurationPart = new(
        @"(?<value>\d+(?:\.\d+)?)(?<unit>ns|µs|μs|us|ms|s|m|h)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly string[] InferencePaths =
        ["/api/chat", "/api/generate", "/v1/chat/completions", "/v1/completions", "/v1/responses"];
    private readonly StringBuilder line = new();
    private Decoder decoder = Encoding.UTF8.GetDecoder();
    private long? position;
    private DateTime creationTime;
    private bool discardLine;
    private string? formatError;

    public string? Read()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var creation = File.GetCreationTimeUtc(path);
            if (position is null)
            {
                position = stream.Length;
                creationTime = creation;
                return null;
            }
            if (creation != creationTime || stream.Length < position)
            {
                position = 0;
                creationTime = creation;
                line.Clear();
                decoder = Encoding.UTF8.GetDecoder();
                discardLine = false;
                formatError = null;
            }
            stream.Position = position.Value;
            var buffer = new byte[MaxReadBytes];
            var count = stream.Read(buffer, 0, buffer.Length);
            position += count;
            var chars = new char[Encoding.UTF8.GetMaxCharCount(count)];
            var charCount = decoder.GetChars(buffer, 0, count, chars, 0);
            for (var i = 0; i < charCount; i++)
            {
                if (chars[i] == '\n')
                {
                    if (!discardLine)
                    {
                        var text = line.ToString().TrimEnd('\r');
                        if (TryParse(text, out var sample))
                        {
                            monitor.AddCompleted("Ollama log", sample.Path, sample.Ended, sample.DurationMs, sample.Status);
                            formatError = null;
                        }
                        else if (text.StartsWith("[GIN]", StringComparison.Ordinal) &&
                                 text.Contains("POST", StringComparison.Ordinal) &&
                                 InferencePaths.Any(path => text.Contains($"\"{path}", StringComparison.Ordinal)))
                            formatError = "Unrecognized Ollama inference log format; some requests may be missing.";
                    }
                    line.Clear();
                    discardLine = false;
                }
                else if (!discardLine)
                {
                    if (line.Length < MaxLineLength) line.Append(chars[i]);
                    else { line.Clear(); discardLine = true; }
                }
            }
            return formatError;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return ex.Message;
        }
    }

    internal static bool TryParse(string text, out (string Path, DateTimeOffset Ended, double DurationMs, int Status) sample)
    {
        sample = default;
        var match = AccessLine.Match(text);
        if (!match.Success || !IsInferencePath(match.Groups["path"].Value) ||
            !DateTime.TryParseExact(match.Groups["time"].Value, "yyyy/MM/dd - HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) ||
            !int.TryParse(match.Groups["status"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var status) ||
            !TryDuration(match.Groups["duration"].Value.Trim(), out var duration)) return false;
        sample = (match.Groups["path"].Value, new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local)), duration, status);
        return true;
    }

    internal static bool IsInferencePath(string path) =>
        InferencePaths.Contains(path, StringComparer.Ordinal);

    private static bool TryDuration(string text, out double milliseconds)
    {
        milliseconds = 0;
        var offset = 0;
        foreach (Match part in DurationPart.Matches(text))
        {
            if (part.Index != offset || !double.TryParse(part.Groups["value"].Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var value)) return false;
            milliseconds += value * (part.Groups["unit"].Value switch
            {
                "ns" => 0.000001, "µs" or "μs" or "us" => 0.001, "ms" => 1,
                "s" => 1000, "m" => 60000, "h" => 3600000, _ => 0
            });
            offset += part.Length;
        }
        return offset == text.Length && offset > 0 && double.IsFinite(milliseconds) &&
            milliseconds >= 0 && milliseconds <= TimeSpan.FromDays(7).TotalMilliseconds;
    }
}
