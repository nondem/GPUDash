using System.Text.Json;

namespace GPUDash;

internal enum HeadroomLevel { Unknown, Normal, Low, Critical }

internal static class Diagnostics
{
    internal static HeadroomLevel Headroom(double? free, double? total)
    {
        if (free is null || total is null || !double.IsFinite(free.Value) || !double.IsFinite(total.Value) ||
            free < 0 || total <= 0 || free > total) return HeadroomLevel.Unknown;
        if (free <= 0.5 || free / total <= 0.05) return HeadroomLevel.Critical;
        if (free <= 1 || free / total <= 0.10) return HeadroomLevel.Low;
        return HeadroomLevel.Normal;
    }

    internal static double? ModelNotInVramGiB(ModelSample model)
    {
        if (model.SizeBytes is null || model.VramBytes is null || model.VramBytes > model.SizeBytes)
            return null;
        return (model.SizeBytes.Value - model.VramBytes.Value) / 1073741824d;
    }
}

/// <summary>
/// Stable, per-session context so a chatbot can correlate lines across restarts
/// and know exactly which machine/runtime produced them.
/// </summary>
internal sealed record SessionInfo(
    string AppVersion,
    string DotnetVersion,
    string OsDescription,
    string MachineName,
    int CpuCores,
    DateTimeOffset StartedAtUtc,
    string ProxyState);

internal sealed record DiagnosticSnapshot(int SchemaVersion,
    DateTimeOffset Timestamp,
    SessionInfo Session,
    TelemetryResult<IReadOnlyList<GpuSample>> Gpus,
    TelemetryResult<SystemSample> System,
    TelemetryResult<IReadOnlyList<RuntimeProcessSample>> Runtime,
    TelemetryResult<IReadOnlyList<ModelSample>> Models,
    IReadOnlyList<string> Events,
    IReadOnlyList<RequestSample> Requests,
    TelemetryResult<IReadOnlyList<GpuProcessSample>> GpuProcesses,
    string? OllamaLogError,
    AgentObservation? Agent = null,
    PowerStateSample? Power = null);

internal sealed class DiagnosticRecorder(string directory)
{
    private DateTimeOffset? lastRecorded;

    public async Task<string?> RecordAsync(DiagnosticSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (lastRecorded is { } last && snapshot.Timestamp - last < TimeSpan.FromSeconds(10) &&
            snapshot.Events.Count == 0) return null;

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"telemetry-{snapshot.Timestamp.ToLocalTime():yyyy-MM-dd}.jsonl");
        var line = JsonSerializer.Serialize(snapshot) + Environment.NewLine;
        await File.AppendAllTextAsync(path, line, cancellationToken).ConfigureAwait(false);
        lastRecorded = snapshot.Timestamp;
        return path;
    }
}
