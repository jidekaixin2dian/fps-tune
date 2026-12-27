using System.Globalization;
using System.Text.Json.Serialization;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

/// <summary>一次前后对照的收益记录（0.5.0 M3 收益档案的最小条目）。数值口径与对照结论卡一致。</summary>
public sealed record GainArchiveEntry(
    string GameId,
    DateTimeOffset At,
    IReadOnlyList<string> Items,
    string Verdict,
    double? AvgBase,
    double? AvgTest,
    double? AvgDiffPct,
    double? AvgDiffLowerPct,
    double? AvgDiffUpperPct,
    double? P1DiffPct,
    double? P99DiffPct,
    int SegmentsBefore,
    int SegmentsAfter,
    int SampleSeconds,
    string? BackupFile,
    bool RolledBack,
    string MachineFingerprint)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameKey { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MachineKey { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DetailVerdict { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? P1Base { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? P1Test { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GainEnvironment? Environment { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComparisonSetup? Setup { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcrossReboot { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GainRetest? LastRetest { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SettingsDigest { get; init; }

    /// <summary>
    /// 去重键 = 测量内容键（不含时间与回滚状态）：同一游戏、同一批项目、同一结论与数值的对照视为同一条，
    /// 重复追加或回滚后重导旧导出文件只留一份；不同内容的对照即使同一分钟也是两条独立记录。
    /// </summary>
    internal string DedupeKey => string.Create(CultureInfo.InvariantCulture,
        $"{GameId}|{string.Join(",", Items)}|{Verdict}|{AvgBase:0.##}|{AvgTest:0.##}|{AvgDiffPct:0.##}|{AvgDiffLowerPct:0.##}|{AvgDiffUpperPct:0.##}|{P1DiffPct:0.##}|{P99DiffPct:0.##}|{SegmentsBefore}|{SegmentsAfter}|{SampleSeconds}|{MachineFingerprint}|{GameKey}|{MachineKey}|{P1Base:0.##}|{P1Test:0.##}")
        // Equal measurements from separate runs may have different rollback targets.
        + (DetailVerdict is null ? "" : $"|{DetailVerdict}|{BackupFile}")
        + (Environment is null ? "" : $"|{Environment.DriverVersion}|{Environment.GameVersion}|{Environment.SystemVersion}|{AcrossReboot}");

    internal static string Fingerprint(string gpu, string cpu, string driverVersion) =>
        string.Create(CultureInfo.InvariantCulture, $"{gpu}|{driverVersion}|{cpu}|{System.Environment.ProcessorCount}");
}

/// <summary>收益档案文件模型。未来版本整体拒绝并留档，不静默改写。</summary>
public sealed record GainArchive(int SchemaVersion, IReadOnlyList<GainArchiveEntry> Entries)
{
    public const int CurrentSchemaVersion = 1;
}
