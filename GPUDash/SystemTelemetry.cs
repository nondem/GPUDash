using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace GPUDash;

internal sealed record SystemSample(ulong PhysicalTotal, ulong PhysicalAvailable,
    ulong CommitTotal, ulong CommitLimit, double? CpuPercent, string? CpuError);

internal sealed record RuntimeProcessSample(int Id, string Name, long? WorkingSetBytes,
    long? PrivateBytes, double? CpuPercent, string? Error);

internal sealed class SystemTelemetry
{
    private (ulong Idle, ulong Kernel, ulong User)? previousCpu;
    private readonly Dictionary<(int Id, long StartTicks), (TimeSpan Cpu, long Timestamp)> previousProcesses = new();

    public TelemetryResult<SystemSample> ReadSystem()
    {
        var info = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        if (!GetPerformanceInfo(ref info, info.Size))
            return TelemetryResult<SystemSample>.Failure(new Win32Exception(Marshal.GetLastWin32Error()).Message);

        double? cpu = null;
        string? cpuError = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var current = (Idle: FileTime(idle), Kernel: FileTime(kernel), User: FileTime(user));
            if (previousCpu is { } previous)
                cpu = CalculateCpu(previous, current);
            previousCpu = current;
        }
        else
        {
            cpuError = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            previousCpu = null;
        }

        var pageSize = (ulong)info.PageSize;
        return TelemetryResult<SystemSample>.Success(new SystemSample(
            (ulong)info.PhysicalTotal * pageSize, (ulong)info.PhysicalAvailable * pageSize,
            (ulong)info.CommitTotal * pageSize, (ulong)info.CommitLimit * pageSize, cpu, cpuError));
    }

    public TelemetryResult<IReadOnlyList<RuntimeProcessSample>> ReadRuntimeProcesses()
    {
        var result = new List<RuntimeProcessSample>();
        var current = new Dictionary<(int Id, long StartTicks), (TimeSpan Cpu, long Timestamp)>();
        try
        {
            foreach (var name in new[] { "ollama", "ollama app", "llama-server" })
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        try
                        {
                            var key = (process.Id, process.StartTime.ToUniversalTime().Ticks);
                            var cpu = process.TotalProcessorTime;
                            var timestamp = Stopwatch.GetTimestamp();
                            double? percent = previousProcesses.TryGetValue(key, out var previous)
                                ? CalculateProcessCpu(previous.Cpu, cpu,
                                    (timestamp - previous.Timestamp) / (double)Stopwatch.Frequency,
                                    Environment.ProcessorCount)
                                : null;
                            current[key] = (cpu, timestamp);
                            result.Add(new RuntimeProcessSample(process.Id, process.ProcessName,
                                process.WorkingSet64, process.PrivateMemorySize64, percent, null));
                        }
                        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or
                                                   NotSupportedException or UnauthorizedAccessException)
                        {
                            result.Add(new RuntimeProcessSample(process.Id, name, null, null, null, ex.Message));
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            previousProcesses.Clear();
            return TelemetryResult<IReadOnlyList<RuntimeProcessSample>>.Failure(ex.Message);
        }

        previousProcesses.Clear();
        foreach (var entry in current) previousProcesses.Add(entry.Key, entry.Value);
        return TelemetryResult<IReadOnlyList<RuntimeProcessSample>>.Success(result);
    }

    internal static double? CalculateCpu((ulong Idle, ulong Kernel, ulong User) previous,
        (ulong Idle, ulong Kernel, ulong User) current)
    {
        if (current.Idle < previous.Idle || current.Kernel < previous.Kernel || current.User < previous.User)
            return null;
        var idle = current.Idle - previous.Idle;
        var total = (double)(current.Kernel - previous.Kernel) + (current.User - previous.User);
        return total > 0 && idle <= total ? (total - idle) / total * 100 : null;
    }

    internal static double? CalculateProcessCpu(TimeSpan previous, TimeSpan current, double elapsedSeconds, int cores)
    {
        if (current < previous || elapsedSeconds <= 0 || cores <= 0) return null;
        return Math.Clamp((current - previous).TotalSeconds / elapsedSeconds / cores * 100, 0, 100);
    }

    private static ulong FileTime(FILETIME time) => ((ulong)(uint)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(ref PerformanceInformation info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }
}
