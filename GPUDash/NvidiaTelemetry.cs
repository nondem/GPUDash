using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.VisualBasic.FileIO;

namespace GPUDash;

internal sealed record GpuSample(string Id, string Name, double? TotalMiB, double? UsedMiB,
    double? FreeMiB, double? Utilization, double? Temperature, double? Power,
    double? PowerLimitW, double? DefaultPowerLimitW,
    double? SmClockMhz, double? MaxSmClockMhz, double? MemoryUtilization);

internal sealed record GpuProcessSample(string GpuId, int ProcessId, string Name, double? UsedMiB);

internal sealed record TelemetryResult<T>(T? Value, string? Error, double? DurationMs = null) where T : class
{
    public static TelemetryResult<T> Success(T value, double? durationMs = null) => new(value, null, durationMs);
    public static TelemetryResult<T> Failure(string error, double? durationMs = null) => new(null, error, durationMs);
}

internal sealed class NvidiaTelemetry
{
    private const string GpuQuery = "--query-gpu=uuid,name,memory.total,memory.used,memory.free,utilization.gpu,utilization.memory,temperature.gpu,power.draw,power.limit,power.default_limit,clocks.sm,clocks.max.sm";
    private const string ProcessQuery = "--query-compute-apps=gpu_uuid,pid,process_name,used_gpu_memory";
    private readonly string executable;

    public NvidiaTelemetry()
    {
        var systemPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
        var legacyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
        executable = File.Exists(systemPath) ? systemPath : legacyPath;
    }

    public Task<TelemetryResult<IReadOnlyList<GpuSample>>> ReadGpusAsync(CancellationToken cancellationToken) =>
        ReadAsync(GpuQuery, ParseGpus, cancellationToken);

    public Task<TelemetryResult<IReadOnlyList<GpuProcessSample>>> ReadProcessesAsync(CancellationToken cancellationToken) =>
        ReadAsync(ProcessQuery, ParseProcesses, cancellationToken);

    private async Task<TelemetryResult<IReadOnlyList<T>>> ReadAsync<T>(
        string query, Func<string, IReadOnlyList<T>> parse, CancellationToken cancellationToken)
    {
        try
        {
            return TelemetryResult<IReadOnlyList<T>>.Success(
                parse(await RunQueryAsync(query, cancellationToken).ConfigureAwait(false)));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TelemetryResult<IReadOnlyList<T>>.Failure("NVIDIA query timed out.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or
                                   UnauthorizedAccessException or MalformedLineException or FormatException)
        {
            return TelemetryResult<IReadOnlyList<T>>.Failure(ex.Message);
        }
    }

    private async Task<string> RunQueryAsync(string query, CancellationToken cancellationToken)
    {
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException("NVIDIA telemetry unavailable: nvidia-smi.exe was not found.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add(query);
        process.StartInfo.ArgumentList.Add("--format=csv,noheader,nounits");
        process.Start();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var outputText = await output.ConfigureAwait(false);
            var errorText = await error.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"nvidia-smi failed (exit {process.ExitCode}): {errorText.Trim()}");
            }
            return outputText;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        }
    }

    internal static IReadOnlyList<GpuSample> ParseGpus(string csv)
    {
        var samples = new List<GpuSample>();
        foreach (var fields in ReadCsv(csv, 13))
        {
            if (string.IsNullOrWhiteSpace(fields[0]) || string.IsNullOrWhiteSpace(fields[1]))
            {
                throw new FormatException("NVIDIA returned a GPU without an identity.");
            }
            samples.Add(new GpuSample(fields[0].Trim(), fields[1].Trim(), Number(fields[2]), Number(fields[3]),
                Number(fields[4]), Number(fields[5]), Number(fields[7]), Number(fields[8]),
                Number(fields[9]), Number(fields[10]), Number(fields[11]), Number(fields[12]), Number(fields[6])));
        }
        return samples;
    }

    internal static IReadOnlyList<GpuProcessSample> ParseProcesses(string csv)
    {
        var samples = new List<GpuProcessSample>();
        foreach (var fields in ReadCsv(csv, 4))
        {
            if (string.IsNullOrWhiteSpace(fields[0]) ||
                !int.TryParse(fields[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            {
                throw new FormatException("NVIDIA returned an invalid GPU process identity.");
            }
            samples.Add(new GpuProcessSample(fields[0].Trim(), pid, Path.GetFileName(fields[2].Trim()), Number(fields[3])));
        }
        return samples;
    }

    private static IEnumerable<string[]> ReadCsv(string csv, int expectedFields)
    {
        using var reader = new StringReader(csv);
        using var parser = new TextFieldParser(reader) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(",");
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields();
            if (fields is null || fields.Length != expectedFields)
            {
                throw new FormatException("Unexpected NVIDIA telemetry format.");
            }
            yield return fields;
        }
    }

    private static double? Number(string value) =>
        double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
        double.IsFinite(number) && number >= 0 ? number : null;
}
