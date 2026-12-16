using System.IO;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

/// <summary>改动总览一行：某优化项最近一次由本工具写下的改动，原值摘要 vs 当前实时状态。</summary>
public sealed record ChangeAuditRow(
    string ItemId,
    string ItemName,
    string Kind,
    DateTime BackedUpAt,
    string BackupSummary,
    bool OriginalExisted,
    bool OptimizedNow,
    string CurrentNow)
{
    internal string? GameTargetPath { get; init; }
    internal string? TargetPlanGuid { get; init; }
    internal bool MatchesTuning(string? id, string? game, string? plan)
        => ItemId == id && (GameTargetPath is null || string.Equals(GameTargetPath, game, StringComparison.OrdinalIgnoreCase))
            && (Kind != "power-setting" || ChangeAudit.SamePlan(TargetPlanGuid, plan));
    internal string BackupFileName { get; init; } = "";
    internal bool RequiresAdmin { get; init; }
}

/// <summary>
/// 0.2.2 M4：改动总览数据收集——「本工具改过什么」。
/// 只读：不还原、不改任何设置（还原一律走既有入口，见 PLAN-0.2.0 M4 约束）。
/// 同一项多次备份时按目标游戏取最近的待还原记录。
/// </summary>
public static class ChangeAudit
{
    private static string? GameTarget(BackupRecord record) => record.Id switch
    {
        "fso-off" or "gpu-pref" => record.Name,
        "game-priority" => Path.GetFileName(Path.GetDirectoryName(record.Path)),
        _ => null
    };

    internal static bool SamePlan(string? left, string? right) =>
        Guid.TryParse(left, out var a) && Guid.TryParse(right, out var b) && a == b;

    internal static bool ForTuning(BackupRecord record, string path, string? plan) =>
        (GameTarget(record) is not { } game || string.Equals(game, path, StringComparison.OrdinalIgnoreCase))
        && (record.Kind != "power-setting" || SamePlan(record.TargetPlanGuid, plan));

    internal static void VerifyAuditTarget(ChangeAuditRow row, IEnumerable<BackupRecord> records)
    {
        var matches = records.Where(r => !r.Restored && r.Id == row.ItemId).ToArray();
        if (matches.Length == 0 || matches.Any(r => r.Kind != row.Kind ||
            !string.Equals(GameTarget(r), row.GameTargetPath, StringComparison.OrdinalIgnoreCase) ||
            r.Kind == "power-setting" && !SamePlan(r.TargetPlanGuid, row.TargetPlanGuid)))
            throw new BackupCompatibilityException(Str.T("Str.BackupTargetChanged"));
    }

    public static IReadOnlyList<ChangeAuditRow> CollectPending()
    {
        var rows = new List<ChangeAuditRow>();
        foreach (var group in BackupService.EnumeratePendingRecords()
                     .GroupBy(r => (r.Record.Id, Target: GameTarget(r.Record)?.ToUpperInvariant(),
                         Plan: r.Record.Kind == "power-setting" && Guid.TryParse(r.Record.TargetPlanGuid, out var plan) ? plan : Guid.Empty)))
        {
            var best = group.OrderByDescending(g => g.BackedUpAt).First();
            var record = best.Record;
            var def = OptimizationCatalog.Items.FirstOrDefault(x => x.Id == record.Id);
            if (def is null)
                continue;

            var game = GameTarget(record);
            (bool optimized, string current) state;
            try
            {
                state = record.Kind == "power-setting"
                    ? DetectionService.GetProcessorPowerState(record.Id, record.TargetPlanGuid)
                    : DetectionService.GetItemState(def, game);
            }
            catch (Exception) { state = (false, Str.T("Str.AuditUnread")); }
            rows.Add(new ChangeAuditRow(
                record.Id,
                game is null ? def.DisplayName : def.DisplayName + " · " + Path.GetFileName(game),
                record.Kind,
                best.BackedUpAt,
                DescribeBackup(record),
                record.Existed,
                state.optimized,
                state.current)
            {
                GameTargetPath = game,
                TargetPlanGuid = record.Kind == "power-setting" ? record.TargetPlanGuid : null,
                BackupFileName = best.FileName,
                RequiresAdmin = def.Admin || record.Kind != "registry" || record.Hive == "LocalMachine"
            });
        }
        return rows.OrderBy(r => r.ItemName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string DescribeBackup(BackupRecord r) => r.Kind switch
    {
        "registry" => $"{RegistryHiveLabel(r.Hive)}\\{r.Path}\\{r.Name}"
            + (r.Existed ? " " + Str.T("Str.AuditOriginalValue", r.OldValue) : Str.T("Str.AuditValueAbsent")),
        "power-plan" => Str.T("Str.AuditPowerPlan", Short(r.OldActiveGuid)),
        "power-setting" when r.OldPowerValue is int value => Str.T("Str.TunePlanOriginal",
            r.TargetPlanGuid ?? Str.T("Str.TuningUnknown"), DetectionService.DescribePowerValue(r.Id, value)),
        "power-tuning" => Str.T("Str.AuditPowerTuning", Format(r.OldUsbValue), Format(r.OldBoostValue)),
        "power-aspm" => Str.T("Str.AuditAspm", Format(r.OldAspmValue)),
        "service" => Str.T("Str.AuditService", r.ServiceName, r.OldStartMode ?? r.OldStartValue.ToString()),
        MemoryCompression.Kind => Str.T("Str.AuditState", Str.T(r.OldState == "on" ? "Str.CompressionOn" : "Str.CompressionOff")),
        "hibernate" or "bcdedit" => Str.T("Str.AuditState", r.OldState),
        _ => r.Kind,
    };

    private static string RegistryHiveLabel(string hive)
        => hive switch
        {
            "LocalMachine" => "HKLM",
            "CurrentUser" => "HKCU",
            _ => hive,
        };

    private static string Short(string? guid) => string.IsNullOrWhiteSpace(guid) ? "?" : guid.Length <= 8 ? guid : guid[..8] + "...";

    private static string Format(int? v) => v.HasValue ? v.Value.ToString() : Str.T("Str.AuditUnread");
}
