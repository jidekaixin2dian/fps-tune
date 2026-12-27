using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 从收益档案推出「这个优化项在这台机器上测过没有」的徽标文案。
/// 0.5.0 之前这条信息来自 <c>verdicts.json</c>（A/B 实验写、优化页读）；现在统一读 <c>gain-archive.json</c>，
/// 一个档案既是历史趋势的数据源，也是徽标的数据源——不再有两套判定存储。
/// </summary>
public static class GainBadges
{
    /// <summary>
    /// 取某优化项在当前游戏下的徽标；null = 没有可用的对照记录（界面不显示徽标）。
    /// 仅认可当前机器、当前硬件指纹与同一安装路径（或旧版本地回执匹配）的单项独立实测记录。
    /// </summary>
    public static string? For(string itemId, IReadOnlyList<GainArchiveEntry> entries, string? gameId,
        string? currentFingerprint = null, string? currentMachineKey = null, string? currentGameKey = null,
        GainEnvironment? environment = null)
    {
        if (entries.Count == 0)
            return null;

        currentFingerprint ??= GainArchiveService.CurrentFingerprint();
        currentMachineKey ??= GainArchiveService.CurrentMachineKey();
        if (string.IsNullOrWhiteSpace(currentFingerprint)) return null;
        var hit = entries
            .Where(e => e is { Items.Count: 1 } && e.Items[0] == itemId)
            .Where(e => e.MachineFingerprint == currentFingerprint && MatchesMachine(e, currentMachineKey))
            .Where(e => MatchesGame(e, gameId, currentGameKey))
            .MaxBy(e => e.At);
        if (hit is null || environment?.ChangedFrom(hit.Environment) == true)
            return null;
        if (hit.AcrossReboot)
            return Str.T(RebootComparison.Label(hit.Verdict == "keep" ? "keep" : hit.DetailVerdict ?? hit.Verdict))
                + (hit.RolledBack ? " · " + Str.T("Str.ComparisonRolledBack") : "");

        // A steadier frame-time distribution can justify "keep" even with negligible average FPS change.
        if (hit.Verdict == "keep" || hit.DetailVerdict == VerdictCodes.VerdictConfirmed)
            return hit.AvgDiffPct is { } delta && double.IsFinite(delta) ? Str.T("Str.VerdictBadge", delta) : null;

        return (hit.DetailVerdict ?? hit.Verdict) switch
        {
            VerdictCodes.VerdictNegligible => Str.T("Str.VerdictBadgeNegligible"),
            VerdictCodes.VerdictHarmful or VerdictCodes.VerdictTradeoff or "rollback" => hit.RolledBack
                ? Str.T("Str.VerdictBadgeHarmfulRolledBack") : Str.T("Str.VerdictBadgeRollback"),
            VerdictCodes.VerdictUncertain or VerdictCodes.VerdictInsufficient => Str.T("Str.VerdictBadgeUncertain"),
            _ => null
        };
    }

    private static bool MatchesMachine(GainArchiveEntry entry, string? currentMachineKey)
    {
        if (!string.IsNullOrWhiteSpace(currentMachineKey))
            return string.Equals(entry.MachineKey, currentMachineKey, StringComparison.Ordinal);
        return entry.MachineKey is null;
    }

    private static bool MatchesGame(GainArchiveEntry entry, string? gameId, string? currentGameKey)
    {
        if (string.IsNullOrWhiteSpace(gameId) && string.IsNullOrWhiteSpace(currentGameKey))
            return false;
        if (!string.IsNullOrEmpty(gameId) && !string.Equals(entry.GameId, gameId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(currentGameKey))
            return string.Equals(entry.GameKey, currentGameKey, StringComparison.Ordinal);
        return true;
    }
}
