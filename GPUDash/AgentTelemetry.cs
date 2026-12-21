using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace GPUDash;

internal sealed record AgentProcessSample(int Id, string Name, DateTimeOffset StartedAt,
    DateTimeOffset TrackingStartedAt, bool HasExited, DateTimeOffset? ExitedAt, int? ExitCode,
    double? CpuPercent, double? CpuSeconds, DateTimeOffset? LastCpuActivityAt,
    long? WorkingSetBytes, long? PrivateBytes, int? Threads, int? Handles, string? Error);

internal sealed record AgentWindowsEvent(int EventId, DateTimeOffset Timestamp,
    string? ExceptionCode, string? Module, string? HangType);

internal sealed record AgentObservation(long Generation, AgentProcessSample Process,
    string? EventLogError, IReadOnlyList<AgentWindowsEvent> WindowsEvents);

internal sealed class AgentTelemetry : IDisposable
{
    private readonly object sync = new();
    private Process? process;
    private int id;
    private string name = "";
    private DateTimeOffset startedAt;
    private DateTimeOffset trackingStartedAt;
    private long generation;
    private (TimeSpan Cpu, long Timestamp)? previousCpu;
    private DateTimeOffset? lastCpuActivity;
    private AgentProcessSample? exited;
    private long lastEventRecordId;
    private long lastEventCheck;
    private string? eventLogError;

    public long Generation { get { lock (sync) return generation; } }

    public TelemetryResult<AgentProcessSample> Track(int processId)
    {
        Process? candidate = null;
        try
        {
            candidate = Process.GetProcessById(processId);
            _ = candidate.SafeHandle;
            var candidateName = candidate.ProcessName;
            var start = new DateTimeOffset(candidate.StartTime.ToUniversalTime());
            if (candidate.HasExited) throw new InvalidOperationException("The selected process has already exited.");
            lock (sync)
            {
                process?.Dispose();
                process = candidate;
                candidate = null;
                id = processId;
                name = candidateName;
                startedAt = start;
                trackingStartedAt = DateTimeOffset.UtcNow;
                previousCpu = null;
                lastCpuActivity = null;
                exited = null;
                lastEventRecordId = 0;
                lastEventCheck = 0;
                eventLogError = null;
                generation++;
                return TelemetryResult<AgentProcessSample>.Success(EmptySample());
            }
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or
                                   NotSupportedException or UnauthorizedAccessException)
        {
            return TelemetryResult<AgentProcessSample>.Failure(ex.Message);
        }
        finally
        {
            candidate?.Dispose();
        }
    }

    public AgentObservation? Read()
    {
        lock (sync)
        {
            if (process is null) return null;
            var sample = ReadProcess();
            var windowsEvents = ReadWindowsEvents();
            return new AgentObservation(generation, sample, eventLogError, windowsEvents);
        }
    }

    public void Stop()
    {
        lock (sync)
        {
            process?.Dispose();
            process = null;
            generation++;
        }
    }

    public void Dispose() => Stop();

    private AgentProcessSample EmptySample() =>
        new(id, name, startedAt, trackingStartedAt, false, null, null, null, null,
            lastCpuActivity, null, null, null, null, null);

    private AgentProcessSample ReadProcess()
    {
        if (exited is not null) return exited;
        try
        {
            process!.Refresh();
            if (process.HasExited)
            {
                int? code = null;
                DateTimeOffset? exitTime = null;
                var errors = new List<string>();
                try
                {
                    code = process.ExitCode;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    errors.Add($"Exit code unavailable: {ex.Message}");
                }
                try { exitTime = new DateTimeOffset(process.ExitTime.ToUniversalTime()); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    errors.Add($"Exit time unavailable: {ex.Message}");
                }
                exited = EmptySample() with
                {
                    HasExited = true, ExitCode = code, ExitedAt = exitTime,
                    Error = errors.Count == 0 ? null : string.Join(" ", errors)
                };
                return exited;
            }

            var now = DateTimeOffset.UtcNow;
            var cpu = process.TotalProcessorTime;
            var timestamp = Stopwatch.GetTimestamp();
            double? percent = previousCpu is { } previous
                ? SystemTelemetry.CalculateProcessCpu(previous.Cpu, cpu,
                    (timestamp - previous.Timestamp) / (double)Stopwatch.Frequency, Environment.ProcessorCount)
                : null;
            if (previousCpu is { } earlier && cpu > earlier.Cpu) lastCpuActivity = now;
            previousCpu = (cpu, timestamp);
            return EmptySample() with
            {
                CpuPercent = percent, CpuSeconds = cpu.TotalSeconds,
                LastCpuActivityAt = lastCpuActivity, WorkingSetBytes = process.WorkingSet64,
                PrivateBytes = process.PrivateMemorySize64, Threads = process.Threads.Count, Handles = process.HandleCount
            };
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or
                                   UnauthorizedAccessException)
        {
            return EmptySample() with { Error = ex.Message };
        }
    }

    private IReadOnlyList<AgentWindowsEvent> ReadWindowsEvents()
    {
        var now = Stopwatch.GetTimestamp();
        if (lastEventCheck != 0 && (now - lastEventCheck) / (double)Stopwatch.Frequency < 10) return [];
        lastEventCheck = now;
        try
        {
            var since = trackingStartedAt.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
            var filter = $"*[System[((Provider[@Name='Application Error'] and EventID=1000) or " +
                $"(Provider[@Name='Application Hang'] and EventID=1002)) and TimeCreated[@SystemTime >= '{since}']]]";
            var query = new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var found = new List<AgentWindowsEvent>();
            var newest = lastEventRecordId;
            var count = 0;
            EventRecord? item;
            while ((item = reader.ReadEvent()) is not null)
            {
                using (item)
                {
                    if (item.RecordId is not { } recordId) continue;
                    if (recordId <= lastEventRecordId) break;
                    if (++count > 256)
                    {
                        eventLogError = "More than 256 application error/hang events arrived between checks; some may have been missed.";
                        lastEventRecordId = newest;
                        return found;
                    }
                    newest = Math.Max(newest, recordId);
                    var parsed = ParseEvent(item.ToXml(), id, name, startedAt.UtcDateTime.ToFileTimeUtc());
                    if (parsed is not null) found.Add(parsed);
                }
            }
            lastEventRecordId = newest;
            eventLogError = null;
            return found;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or
                                   System.Security.SecurityException or IOException or XmlException)
        {
            eventLogError = ex.Message;
            return [];
        }
    }

    internal static AgentWindowsEvent? ParseEvent(string xml, int processId, string processName, long creationFileTime)
    {
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        var root = XDocument.Parse(xml).Root;
        var system = root?.Element(ns + "System");
        if (!int.TryParse(system?.Element(ns + "EventID")?.Value, out var eventId) || eventId is not (1000 or 1002) ||
            !DateTimeOffset.TryParse((string?)system?.Element(ns + "TimeCreated")?.Attribute("SystemTime"),
                CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
            return null;
        var fields = root?.Element(ns + "EventData")?.Elements(ns + "Data")
            .Where(e => e.Attribute("Name") is not null)
            .GroupBy(e => (string)e.Attribute("Name")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
        if (fields is null || !fields.TryGetValue("ProcessId", out var pid) ||
            !ParseInteger(pid, out var actualPid) || actualPid != processId ||
            !fields.TryGetValue("AppName", out var appName) ||
            !string.Equals(Path.GetFileNameWithoutExtension(appName), processName, StringComparison.OrdinalIgnoreCase) ||
            !fields.TryGetValue(eventId == 1000 ? "ProcessCreationTime" : "StartTime", out var creation) ||
            !ParseInteger(creation, out var actualCreation) || actualCreation != creationFileTime)
            return null;
        fields.TryGetValue("ExceptionCode", out var code);
        fields.TryGetValue("ModuleName", out var module);
        fields.TryGetValue("HangType", out var hang);
        return new AgentWindowsEvent(eventId, timestamp, code, module is null ? null : Path.GetFileName(module), hang);
    }

    private static bool ParseInteger(string value, out long number) =>
        value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number)
            : long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
}
