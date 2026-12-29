using System.IO;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 回执只描述采样，绝不跟随其中的路径。页面和 CLI 共用定量采样的 PID、交换链与应用帧口径。
/// 旧回执没有时间时只用文件修改时间排序，不把它标成采样时间。
/// </summary>
internal sealed record LatencyBudgetCapture(FrameColumnSeries Columns, DateTimeOffset? SampleStartedAt)
{
    private sealed record Receipt(int Frames, int? TargetProcessId, string? Error, string? ReasonCode,
        long? EventsLost, bool? ForegroundInterrupted, DateTimeOffset? SampleStartedAt, DateTimeOffset? StartedAt)
    {
        internal bool Successful => Frames is > 0 and <= FrameTimeStats.MaxFrameCount
            && TargetProcessId is null or > 0 && EventsLost is null or 0 && ForegroundInterrupted != true
            && string.IsNullOrWhiteSpace(Error) && string.IsNullOrWhiteSpace(ReasonCode);
    }

    internal static FrameColumnSeries? LoadLatest(string root, CancellationToken token = default) =>
        FindLatest(root, token)?.Columns;

    internal static LatencyBudgetCapture? FindLatest(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) return null;
        var candidates = new List<(string Csv, Receipt Run, DateTimeOffset Order)>();
        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var csv = new FileInfo(Path.Combine(dir.FullName, "frames.csv"));
                var json = new FileInfo(Path.Combine(dir.FullName, "run.json"));
                if (!csv.Exists || !json.Exists || csv.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || json.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                using var input = json.OpenRead();
                if (input.Length is <= 0 or > 8 * 1024 * 1024) continue;
                var run = JsonSerializer.Deserialize<Receipt>(input, CaptureOrchestrator.JsonOpts);
                if (run is { Successful: true })
                    candidates.Add((csv.FullName, run, run.SampleStartedAt ?? run.StartedAt ?? csv.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A missing, locked or half-written pair must not hide a previous valid one.
            }
        }
        foreach (var candidate in candidates.OrderByDescending(c => c.Order))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (Read(candidate.Csv, candidate.Run, token) is { } capture) return capture;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return null;
    }

    internal static LatencyBudgetCapture? FromRun(CaptureRun run, CancellationToken token = default)
    {
        var receipt = new Receipt(run.Frames, run.TargetProcessId, run.Error, run.ReasonCode, run.EventsLost,
            run.ForegroundInterrupted, run.SampleStartedAt, run.StartedAt);
        return receipt.Successful ? Read(run.CsvPath, receipt, token) : null;
    }

    private static LatencyBudgetCapture? Read(string csv, Receipt run, CancellationToken token)
    {
        var parsed = FrameCaptureSeriesReader.Read(Lines(csv, token), token, FrameTimeStats.MaxFrameCount,
            run.TargetProcessId, collectLatency: true);
        if (parsed.Series is not { } series) return null;
        var frames = new List<double>();
        var gpu = new List<double>();
        var cpu = new List<double>();
        foreach (var frame in series.AppFrames)
        {
            token.ThrowIfCancellationRequested();
            frames.Add(frame.FrameTimeMs);
            if (frame.GpuBusyMs is > 0 and var gpuMs) gpu.Add(gpuMs);
            if (frame.CpuBusyMs is > 0 and var cpuMs) cpu.Add(cpuMs);
        }
        // A truncated/replaced CSV must not lend its measurements to a different receipt.
        return frames.Count == run.Frames
            ? new(new FrameColumnSeries(frames, gpu, cpu, series.DisplayLatenciesMs), run.SampleStartedAt ?? run.StartedAt)
            : null;
    }

    // File.ReadLines allocates an entire malformed line before the CSV parser can reject it.
    private static IEnumerable<string> Lines(string path, CancellationToken token)
    {
        using var reader = new StreamReader(path);
        var buffer = new char[8192];
        var line = new StringBuilder();
        int read;
        while ((read = reader.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] is '\r' or '\n')
                {
                    if (line.Length == 0) continue;
                    yield return line.ToString();
                    line.Clear();
                }
                else
                {
                    if (line.Length >= FrameTimeStats.MaxCsvLineChars) throw new InvalidDataException();
                    line.Append(buffer[i]);
                }
            }
        }
        if (line.Length != 0) yield return line.ToString();
    }
}
