using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>脱敏问诊卡的白名单输入（绝不接收完整游戏路径、用户名、MachineGuid 或备份路径）。</summary>
public sealed record TriageCardInput(
    string AppVersion,
    string Os,
    string Cpu,
    string Gpu,
    string? DriverVersion,
    string RamSummary,
    string DisplaySummary,
    bool IsLaptop,
    bool IsAdmin,
    string? GameDisplayName,
    int OptimizedCount,
    int TotalCount,
    IReadOnlyList<TriageCheckLine> Checks,
    TriageSampleLine? LatestSample = null);

public sealed record TriageCheckLine(string Name, string Status, string Message);

public sealed record TriageSampleLine(
    string GameDisplayName,
    double AvgFps,
    double P1Low,
    double P99Ms,
    int Stutters,
    IReadOnlyList<string> FindingTitles,
    string? EvidenceNote,
    double? DisplayOnlyFps = null);

internal sealed record TriageHardwareSummary(
    string AppVersion,
    string Cpu,
    string Gpu,
    string? DriverVersion,
    string RamSummary,
    string DisplaySummary,
    string? GameDisplayName);

/// <summary>
/// 严格白名单脱敏问诊卡（面向 QQ 群 / AI 助手排障）：
/// 只输出允许字段，经 <see cref="PrivacyScrub"/> 与盘符/UNC/GUID 二次净化，
/// 绝不输出用户名、完整磁盘路径、MachineGuid 或本机备份文件路径。
/// </summary>
public static class TriageCardBuilder
{
    private static readonly Regex DrivePathRegex = new(
        @"[A-Za-z]:[\\/](?:(?:(?![\\/]{2})[^\\/:\*?""<>|\r\n\u4e00-\u9fff])+[\\/])*(?:(?![\\/]{2})[^\\/:\*?""<>|\r\n\u4e00-\u9fff\s])*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UncPathRegex = new(
        @"(?:\\\\|//)[^\\/\r\n""'<>|:\u4e00-\u9fff\s]+(?:[\\/](?:(?![\\/]{2}|[A-Za-z]:[\\/])[^\\/:\*?""'<>|\r\n\u4e00-\u9fff])+)+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GuidRegex = new(
        @"\{?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Build(TriageCardInput input)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine(Str.T("Str.TriageHeader", Clean(input.AppVersion)));
        sb.AppendLine(Str.T("Str.TriageMeta",
            Clean(input.Os),
            Str.T(input.IsLaptop ? "Str.Laptop" : "Str.Desktop"),
            Str.T(input.IsAdmin ? "Str.TriageAdminYes" : "Str.TriageAdminNo")));
        sb.AppendLine(Str.T("Str.TriageHardwareCpu", Clean(input.Cpu)));
        sb.AppendLine(string.IsNullOrWhiteSpace(input.DriverVersion)
            ? Str.T("Str.TriageHardwareGpu", Clean(input.Gpu))
            : Str.T("Str.TriageHardwareGpuDriver", Clean(input.Gpu), Clean(input.DriverVersion)));
        sb.AppendLine(Str.T("Str.TriageHardwareRam", Clean(input.RamSummary)));
        sb.AppendLine(Str.T("Str.TriageHardwareDisplay", Clean(input.DisplaySummary)));

        var game = string.IsNullOrWhiteSpace(input.GameDisplayName)
            ? Str.T("Str.TriageNoGame")
            : Clean(input.GameDisplayName);
        sb.AppendLine(input.TotalCount > 0
            ? Str.T("Str.TriageGameAndTuned", game, input.OptimizedCount, input.TotalCount)
            : Str.T("Str.TriageGameOnly", game));

        var allAttention = input.Checks
            .Where(c => string.Equals(c.Status, "attention", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var shownAttention = allAttention.Take(8).ToArray();
        var okCount = input.Checks.Count(c => string.Equals(c.Status, "ok", StringComparison.OrdinalIgnoreCase));

        sb.AppendLine();
        sb.AppendLine(Str.T("Str.TriageChecksTitle", allAttention.Length, okCount));
        if (allAttention.Length == 0)
        {
            sb.AppendLine("- " + Str.T(input.Checks.Count > 0 ? "Str.TriageChecksAllOk" : "Str.TriageChecksEmpty"));
        }
        else
        {
            foreach (var check in shownAttention)
                sb.AppendLine($"- [{Str.T("Str.TriageStatusAttention")}] {Clean(check.Name)}: {Clean(check.Message)}");
            if (allAttention.Length > shownAttention.Length)
                sb.AppendLine("- " + Str.T("Str.TriageChecksMore", allAttention.Length - shownAttention.Length));
        }

        if (input.LatestSample is { } sample)
        {
            sb.AppendLine();
            sb.AppendLine(Str.T("Str.TriageSampleTitle", Clean(sample.GameDisplayName)));
            if (sample.DisplayOnlyFps is { } displayFps and > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"- {Str.T("Str.TriageSampleDisplayOnly", displayFps)}"));
            }
            else if (sample.AvgFps > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"- {Str.T("Str.TriageSampleNumbers", sample.AvgFps, sample.P1Low, sample.P99Ms, sample.Stutters)}"));
            }
            if (!string.IsNullOrWhiteSpace(sample.EvidenceNote))
                sb.AppendLine("- " + Clean(sample.EvidenceNote));
            foreach (var title in sample.FindingTitles.Take(5))
                sb.AppendLine("- " + Clean(title));
        }

        sb.AppendLine();
        sb.Append(Str.T("Str.TriagePrivacyFooter"));
        return sb.ToString();
    }

    /// <summary>供战报导出复用的轻量硬件与显示快照（不做体检扫描也不读 CSV）。</summary>
    internal static TriageHardwareSummary CaptureHardwareSummary()
    {
        var hw = HardwareInfoService.Get();
        var memTopo = HardwareInfoService.GetMemoryTopology();
        var memPressure = HardwareInfoService.GetMemoryPressure();
        var ramSummary = BuildRamSummary(hw.RamGB, memTopo, memPressure);
        var displaySummary = BuildDisplaySummary();
        var driverVersion = TryReadDriverVersion();
        var gamePath = AppState.GamePath;
        var gameName = string.IsNullOrWhiteSpace(gamePath) ? null : SafeGameDisplayName(gamePath);
        return new(UpdateService.DisplayVersion, hw.Cpu, hw.Gpu, driverVersion, ramSummary, displaySummary, gameName);
    }

    public static TriageCardInput CaptureCurrentState()
    {
        var hw = HardwareInfoService.Get();
        var memTopo = HardwareInfoService.GetMemoryTopology();
        var memPressure = HardwareInfoService.GetMemoryPressure();
        var ramSummary = BuildRamSummary(hw.RamGB, memTopo, memPressure);
        var displaySummary = BuildDisplaySummary();
        var driverVersion = TryReadDriverVersion();
        var gamePath = AppState.GamePath;
        var gameName = string.IsNullOrWhiteSpace(gamePath) ? null : SafeGameDisplayName(gamePath);

        var items = AppState.Items;
        var available = items.Where(i => OptimizationCatalog.Items.FirstOrDefault(d => d.Id == i.Id)?.Available != false).ToArray();
        var tuned = available.Count(i => i.Optimized);

        var checks = ReadChecks(gamePath);
        var sample = TryReadLatestAdvice(gamePath, gameName);

        return new TriageCardInput(
            UpdateService.DisplayVersion,
            hw.Os,
            hw.Cpu,
            hw.Gpu,
            driverVersion,
            ramSummary,
            displaySummary,
            hw.IsLaptop,
            AdminHelper.IsAdministrator(),
            gameName,
            tuned,
            available.Length,
            checks,
            sample);
    }

    private static IReadOnlyList<TriageCheckLine> ReadChecks(string? gamePath)
    {
        var list = new List<TriageCheckLine>();
        var live = new List<TriageCheckLine>();
        try
        {
            foreach (var c in BottleneckDiagnostics.BuildChecks(gamePath))
                live.Add(new TriageCheckLine(c.Name, c.Status, c.Message));
        }
        catch { /* 实时瓶颈探测失败时回退到最近一次扫描快照 */ }

        var liveNames = live.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        // 实时刷新率、游戏盘空间/介质与瓶颈体检优先于缓存快照，避免刷新后仍残留旧告警。
        list.AddRange(live);

        if (AppState.DetectJson?["checks"] is System.Text.Json.Nodes.JsonArray arr && arr.Count > 0)
        {
            foreach (var node in arr)
            {
                var name = node?["name"]?.GetValue<string>() ?? "";
                var status = node?["status"]?.GetValue<string>() ?? "";
                var msg = node?["message"]?.GetValue<string>() ?? "";
                if (name.Length > 0 && msg.Length > 0 && !liveNames.Contains(name))
                    list.Add(new TriageCheckLine(name, status, msg));
            }
        }
        return list;
    }

    private static TriageSampleLine? TryReadLatestAdvice(string? gamePath, string? gameName)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || string.IsNullOrWhiteSpace(gameName))
            return null;
        try
        {
            var gameKey = SessionConditionRules.CaptureGame(gamePath, null).GameKey;
            if (string.IsNullOrWhiteSpace(gameKey)) return null;
            var latest = TuningAdvice.FindLatestResult(gameKey, CancellationToken.None, ignoreConfigScope: true);
            if (latest is null) return null;
            var displayOnly = latest.RenderedFps is null && latest.DisplayedFps is > 0 || latest.Run.Frames < 100;
            if (displayOnly && latest.DisplayedFps is not > 0 && latest.Findings.Count == 0 && string.IsNullOrWhiteSpace(latest.EvidenceNote))
                return null;
            return new TriageSampleLine(
                gameName,
                displayOnly ? 0 : latest.Run.AvgFps,
                displayOnly ? 0 : latest.Run.P1Low,
                displayOnly ? 0 : latest.Run.P99Ms,
                displayOnly ? 0 : latest.Run.Stutters,
                latest.Findings.Select(f => f.Title).ToArray(),
                latest.EvidenceNote,
                displayOnly ? latest.DisplayedFps : null);
        }
        catch { return null; }
    }

    private static string SafeGameDisplayName(string gamePath)
    {
        try
        {
            var name = GameContextService.DisplayNameFor(gamePath);
            if (!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['\\', '/', ':']) < 0)
                return Clean(name);
        }
        catch { /* 退回无路径文件名 */ }
        return Clean(Path.GetFileNameWithoutExtension(gamePath));
    }

    private static string BuildRamSummary(double ramGb, MemoryTopology topo, (double TotalGiB, double FreeGiB, double UsedPercent)? pressure)
    {
        var baseText = topo.FormatShort(ramGb);
        if (topo.StickCount == 1)
            baseText = Str.T("Str.TriageRamSingle", baseText);
        if (pressure is { } p)
            baseText += " · " + Str.T("Str.TriageRamFree", p.FreeGiB, p.UsedPercent);
        return baseText;
    }

    private static string BuildDisplaySummary()
    {
        try
        {
            var primary = DisplayTopology.GetDisplays().FirstOrDefault(d => d.IsPrimary && d.Independent);
            if (primary is not null)
            {
                var api = new WindowsDisplayModeApi();
                var current = api.Read(primary);
                var maxSameRes = api.Modes(primary)
                    .Where(m => m.Width == current.Width && m.Height == current.Height)
                    .Select(m => m.Hz)
                    .DefaultIfEmpty(current.Hz)
                    .Max();
                var summary = maxSameRes > current.Hz
                    ? Str.T("Str.TriageDisplayMismatch", current.Width, current.Height, current.Hz, maxSameRes)
                    : Str.T("Str.TriageDisplayNormal", current.Width, current.Height, current.Hz);
                if (primary.AdvancedColorEnabled == true)
                    summary += " · " + Str.T("Str.TriageDisplayHdrOn");
                return summary;
            }
        }
        catch { /* 退回主屏刷新率 */ }

        var hz = DetectionService.PrimaryDisplayHz();
        return hz is > 0 ? $"{hz} Hz" : Str.T("Str.Unknown");
    }

    private static string? TryReadDriverVersion()
    {
        try
        {
            var key = NativeSystem.GetMainGpuDriverKeyPath();
            return key is null ? null : RegistryHelper.ReadValue(
                Microsoft.Win32.RegistryHive.LocalMachine, key, "DriverVersion")?.ToString();
        }
        catch { return null; }
    }

    /// <summary>白名单字段的二次净化：脱敏用户名并替换任何残留盘符/UNC 路径与 GUID。</summary>
    internal static string Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Str.T("Str.Unknown");
        var text = PrivacyScrub.Sanitize(raw).Replace('\r', ' ').Replace('\n', ' ').Trim();
        text = UncPathRegex.Replace(text, "<path>");
        text = DrivePathRegex.Replace(text, "<path>");
        text = GuidRegex.Replace(text, "<id>");
        return text;
    }
}
