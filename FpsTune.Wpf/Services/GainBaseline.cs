using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>最近一次跨版本只读复测。单独记录读数，不修改优化对照的结论、徽标或备份凭证。</summary>
public sealed record GainRetest(DateTimeOffset At, GainEnvironment Previous, GainEnvironment Current,
    double AvgBefore, double AvgAfter, double P1Before, double P1After, bool RolledBack)
{
    internal bool Regressed => AvgAfter < AvgBefore || P1After < P1Before;
}

internal sealed record GainBaseline(GainArchiveEntry Entry, GainEnvironment Versions, double Average, double P1, string Hardware)
{
    internal static GainBaseline? Select(IEnumerable<GainArchiveEntry> entries, string? machineKey,
        string? gameKey, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(machineKey) || string.IsNullOrWhiteSpace(gameKey)) return null;
        var entry = entries.Where(e => e is { Environment: not null } && e.MachineKey == machineKey
            && e.GameKey == gameKey && SameHardware(e.MachineFingerprint, fingerprint))
            .MaxBy(e => e.At);
        if (entry?.Environment is null) return null;
        if (entry.LastRetest is { Previous: not null, Current: not null } last && last.At >= entry.At
            && last.RolledBack == entry.RolledBack && Positive(last.AvgAfter) && Positive(last.P1After))
            return new(entry, last.Current, last.AvgAfter, last.P1After, fingerprint);
        var avg = entry.RolledBack ? entry.AvgBase : entry.AvgTest;
        var p1 = entry.RolledBack ? entry.P1Base : entry.P1Test;
        return Positive(avg) && Positive(p1) ? new(entry, entry.Environment, avg!.Value, p1!.Value, fingerprint) : null;
    }

    private static bool Positive(double? value) => value is > 0 and < double.PositiveInfinity;

    private static bool SameHardware(string? oldFingerprint, string current)
    {
        if (string.IsNullOrWhiteSpace(oldFingerprint)) return false;
        if (oldFingerprint == current) return true;
        // 原有指纹包含驱动版本。仅允许这一段变化，不能把换硬件的记录当作驱动对比。
        var old = oldFingerprint.Split('|');
        var now = current.Split('|');
        return old.Length == 4 && now.Length == 4 && old[0] == now[0] && old[2] == now[2] && old[3] == now[3];
    }

    internal static string? Digest(ComparisonCaptureConditions? conditions)
    {
        if (conditions is null || conditions.GameSettings is null && conditions.ConfigKey is null) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            conditions.ConfigKey,
            Settings = conditions.GameSettings?.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray()
        });
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static string DescribeChanges(GainEnvironment previous, GainEnvironment current)
    {
        var changes = new List<string>();
        Add("Str.GainDriverVersion", previous.DriverVersion, current.DriverVersion);
        Add("Str.GainGameVersion", previous.GameVersion, current.GameVersion);
        Add("Str.GainSystemVersion", previous.SystemVersion, current.SystemVersion);
        return string.Join(" · ", changes);

        void Add(string label, string? before, string? after)
        {
            if (GainEnvironment.Changed(before, after))
                changes.Add(Str.T("Str.GainVersionDelta", Str.T(label), before, after));
        }
    }
}

public static partial class ComparisonPlanner
{
    /// <summary>用户主动发起的一段只读采样。只使用当前库中的游戏路径，绝不执行档案中的项目或还原路径。</summary>
    internal static async Task<string?> RetestVersionAsync(string path, GainBaseline baseline,
        GainEnvironment expected, CancellationToken ct)
    {
        var entry = baseline.Entry;
        var key = ConsoleDashboardData.GameKey(path);
        bool SameEnvironment() => entry.MachineKey == GainArchiveService.CurrentMachineKey()
            && baseline.Hardware == GainArchiveService.CurrentFingerprint() && GainEnvironment.Read(path) == expected;

        if (entry.SampleSeconds != 60 || entry.Setup is not { IsComplete: true } setup
            || key is null || key != entry.GameKey || entry.MachineKey is null
            || !expected.ChangedFrom(baseline.Versions) || !SameEnvironment())
            return Str.T("Str.GainBaselineStale");

        var conditions = ComparisonCaptureConditions.Collect(path, setup);
        if (entry.SettingsDigest != GainBaseline.Digest(conditions)) return Str.T("Str.ComparisonConditionsChanged");
        var run = await CaptureAsync(new ComparisonRequest([], path), conditions, ct).ConfigureAwait(false);
        if (run.Error is not null) return run.Error;
        var frames = await ReadFramesAsync(run, ct).ConfigureAwait(false);
        if (!HasSamples(frames)) return Str.T(ParseFailureKey(frames.Error, isBefore: false));
        if (CheckWindow(run, frames, conditions, key, baseline: false) is { } issue)
            return Str.T(issue.Key);
        if (!SameEnvironment() ||
            ComparisonCaptureConditions.Issue(conditions, ComparisonCaptureConditions.Collect(path, setup)) is not null)
            return Str.T("Str.ComparisonConditionsChanged");

        var sample = FrameTimeStats.Summarize(frames.Series!.AppFrames.Select(f => f.FrameTimeMs).ToArray());
        ct.ThrowIfCancellationRequested();
        var result = new GainRetest(DateTimeOffset.Now, baseline.Versions, expected, baseline.Average,
            sample.AvgFps, baseline.P1, sample.P1Low, entry.RolledBack);
        return GainArchiveService.SaveRetest(entry, result) ? null : Str.T("Str.GainBaselineStale");
    }
}
