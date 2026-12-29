using System.Diagnostics;
using System.Net.NetworkInformation;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

public sealed record BackgroundProcessSample(int Pid, string Name, double CpuPercent, double? DiskBytesPerSecond);

public sealed record BackgroundCheckResult(
    IReadOnlyList<BackgroundProcessSample> TopCpu,
    IReadOnlyList<BackgroundProcessSample> TopDisk,
    double NetworkBytesPerSecond,
    double SampleSeconds,
    int ProcessCount,
    int Unavailable)
{
    // Preserve the original numeric API. Only display it when both interface sets are comparable.
    public bool NetworkAvailable { get; init; } = true;
    internal int ComparableProcessCount { get; init; }
}

/// <summary>
/// 只读后台资源采样：固定窗口内进程 CPU/磁盘增量 + 系统网络吞吐。
/// 不结束进程、不改任何设置；受保护或已退出进程按"无法读取"如实计数。
/// </summary>
internal static class BackgroundResourceCheck
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
    private const double CpuNoiseFloorPercent = 0.1;   // 低于单核 0.1% 视为无活动
    private const double DiskNoiseFloorBytesPerSecond = 1024;

    internal readonly record struct Sample(int Pid, string Name, TimeSpan TotalCpu, ulong? IoBytes,
        long Started = 0, long? ObservedAt = null);
    internal readonly record struct Traffic(long Received, long Sent);
    internal sealed record Snapshot(long Timestamp, IReadOnlyList<Sample> Processes,
        IReadOnlyDictionary<string, Traffic>? Network, int Unavailable = 0);

    public static Task<BackgroundCheckResult> RunAsync(CancellationToken cancellation)
        => RunAsync(cancellation, Capture, Task.Delay);

    internal static async Task<BackgroundCheckResult> RunAsync(CancellationToken cancellation,
        Func<Snapshot> capture, Func<TimeSpan, CancellationToken, Task> delay)
    {
        cancellation.ThrowIfCancellationRequested();
        var first = capture();
        await delay(Window, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return Compare(first, capture());
    }

    internal static BackgroundCheckResult Compare(Snapshot first, Snapshot second)
    {
        var seconds = Stopwatch.GetElapsedTime(first.Timestamp, second.Timestamp).TotalSeconds;
        if (seconds <= 0) throw new ArgumentException("Non-positive sampling interval.", nameof(second));
        var network = NetworkRate(first.Network, second.Network, seconds);

        var previous = new Dictionary<int, Sample>();
        foreach (var sample in first.Processes) previous.TryAdd(sample.Pid, sample);
        var samples = new List<BackgroundProcessSample>();
        foreach (var after in second.Processes)
        {
            // Windows can recycle a PID within this three-second window, even for the same exe.
            if (!previous.Remove(after.Pid, out var before) || before.Started != after.Started
                || !string.Equals(before.Name, after.Name, StringComparison.OrdinalIgnoreCase)
                || after.TotalCpu < before.TotalCpu) continue;

            var interval = before.ObservedAt is { } start && after.ObservedAt is { } end
                ? Stopwatch.GetElapsedTime(start, end).TotalSeconds : seconds;
            if (interval <= 0) continue;
            var cpu = (after.TotalCpu - before.TotalCpu).TotalSeconds / (interval * Environment.ProcessorCount) * 100;
            double? disk = after.IoBytes is { } ioAfter && before.IoBytes is { } ioBefore && ioAfter >= ioBefore
                ? (ioAfter - ioBefore) / interval
                : null;
            samples.Add(new(after.Pid, after.Name, cpu, disk));
        }

        var topCpu = samples.Where(s => s.CpuPercent >= CpuNoiseFloorPercent)
            .OrderByDescending(s => s.CpuPercent).Take(5).ToArray();
        var topDisk = samples.Where(s => s.DiskBytesPerSecond is >= DiskNoiseFloorBytesPerSecond)
            .OrderByDescending(s => s.DiskBytesPerSecond).Take(5).ToArray();
        return new(topCpu, topDisk, network ?? 0, seconds, second.Processes.Count, Math.Max(first.Unavailable, second.Unavailable))
        { NetworkAvailable = network.HasValue, ComparableProcessCount = samples.Count };
    }

    private static double? NetworkRate(IReadOnlyDictionary<string, Traffic>? first,
        IReadOnlyDictionary<string, Traffic>? second, double seconds)
    {
        if (first is not { Count: > 0 } || first.Count != second?.Count) return null;
        double total = 0;
        foreach (var (id, before) in first)
        {
            if (!second.TryGetValue(id, out var after) || before.Received < 0 || before.Sent < 0
                || after.Received < before.Received || after.Sent < before.Sent) return null;
            total += after.Received - before.Received;
            total += after.Sent - before.Sent;
        }
        return total / seconds;
    }

    private static Snapshot Capture()
    {
        var result = new List<Sample>();
        var unavailable = 0;
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id <= 4) continue; // Idle/System 的 CPU 是内核空闲账目，进入榜单只会误导
                var started = process.StartTime.ToUniversalTime().Ticks;
                var cpu = process.TotalProcessorTime;
                ulong? io;
                try { io = NativeProcessIo.TotalBytes(process.Id); }
                catch { io = null; }
                result.Add(new(process.Id, process.ProcessName, cpu, io, started, Stopwatch.GetTimestamp()));
            }
            catch { unavailable++; }
            finally
            {
                try { process.Dispose(); } catch { /* 已退出时忽略 */ }
            }
        }
        return new(Stopwatch.GetTimestamp(), result, NetworkSnapshot(), unavailable);
    }

    private static Dictionary<string, Traffic>? NetworkSnapshot()
    {
        try
        {
            var traffic = new Dictionary<string, Traffic>(StringComparer.Ordinal);
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var stats = nic.GetIPStatistics();
                traffic.Add(nic.Id, new(stats.BytesReceived, stats.BytesSent));
            }
            return traffic;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return null; // A missing or partial interface inventory cannot yield a system-wide rate.
        }
    }
}
