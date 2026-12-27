using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 严格脱敏的可复核战报数据（用于 PNG 战报图与可选复核 JSON）：
/// 绝不包含 MachineGuid、BackupFile、完整 GamePath 或用户名。
/// </summary>
public sealed record ProofCardData(
    string AppVersion,
    DateTimeOffset CapturedAt,
    string GameDisplayName,
    string Scene,
    string ItemSummary,
    bool IsSingleItem,
    string HardwareCpu,
    string HardwareGpu,
    string HardwareDriver,
    string HardwareRam,
    string HardwareDisplay,
    double AvgBefore,
    double AvgAfter,
    double P1Before,
    double P1After,
    double P99Before,
    double P99After,
    int StuttersBefore,
    int StuttersAfter,
    double? AvgDiffPct,
    double? AvgDiffLowerPct,
    double? AvgDiffUpperPct,
    double? P1DiffPct,
    double? P99DiffPct,
    int SegmentsBefore,
    int SegmentsAfter,
    int SampleSeconds,
    string VerdictCode,
    bool RolledBack,
    IReadOnlyList<string> ProgramVerified,
    IReadOnlyList<string> PlayerConfirmed,
    IReadOnlyList<string> UnverifiedBounds,
    int SampleSecondsAfter = 0)
{
    public bool AcrossReboot { get; init; }
}

/// <summary>
/// 纯 WPF 可复核蓝图战报生成器（零第三方图像处理包）：
/// 输出 1080px 宽钴蓝蓝图风格 PNG 长图与可选脱敏 JSON，透明分三栏展示
/// 「程序已核对」「玩家已确认」「未核对与边界」，不宣称防伪不可篡改。
/// </summary>
public static class ComparisonProofCard
{
    public const int CardWidth = 1080;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ProofCardData FromComparison(
        ComparisonResult result,
        string? gamePath,
        ComparisonSetup? setup = null,
        IReadOnlyList<string>? itemDisplayNames = null)
        => FromComparison(result, gamePath, setup, itemDisplayNames, TriageCardBuilder.CaptureHardwareSummary());

    internal static ProofCardData FromComparison(ComparisonResult result, string? gamePath, ComparisonSetup? setup,
        IReadOnlyList<string>? itemDisplayNames, TriageHardwareSummary hw)
    {
        var gameName = !string.IsNullOrWhiteSpace(gamePath)
            ? SafeDisplayName(gamePath)
            : hw.GameDisplayName ?? Str.T("Str.Unknown");

        var ids = result.AppliedIds ?? [];
        var names = itemDisplayNames is { Count: > 0 }
            ? itemDisplayNames.Select(TriageCardBuilder.Clean).ToArray()
            : ids.Select(id => OptimizationCatalog.Items.FirstOrDefault(i => i.Id == id)?.DisplayName ?? id)
                .Select(TriageCardBuilder.Clean)
                .ToArray();
        var isSingle = ids.Count == 1;
        var itemSummary = names.Length switch
        {
            0 => Str.T("Str.Unknown"),
            1 => names[0],
            <= 3 => string.Join(" / ", names),
            _ => Str.T("Str.ProofItemBundle", names[0], names.Length),
        };

        var verdict = result.Verdict;
        var before = result.Before;
        var after = result.After;
        var hasEvidence = verdict?.FrameEvidence is not null;
        var avgBefore = verdict?.FrameEvidence?.Before.AvgFps ?? verdict?.Analysis.AvgBase ?? before?.AvgFps ?? 0;
        var avgAfter = verdict?.FrameEvidence?.After.AvgFps ?? verdict?.Analysis.AvgTest ?? after?.AvgFps ?? 0;
        var p1Before = verdict?.FrameEvidence?.Before.P1Low ?? before?.P1Low ?? 0;
        var p1After = verdict?.FrameEvidence?.After.P1Low ?? after?.P1Low ?? 0;
        var p99Before = verdict?.FrameEvidence?.Before.P99Ms ?? before?.P99Ms ?? 0;
        var p99After = verdict?.FrameEvidence?.After.P99Ms ?? after?.P99Ms ?? 0;
        var stutBefore = before?.Stutters ?? 0;
        var stutAfter = after?.Stutters ?? 0;

        // 当展示完整采样数值时，KPI 百分比也按完整采样计算，确保复算口径完全一致；下方 95% 区间单独标明分段口径。
        var avgDiffPct = hasEvidence ? PercentDiff(avgBefore, avgAfter) : verdict?.Analysis.AvgDiffPct;
        var p1DiffPct = hasEvidence ? PercentDiff(p1Before, p1After) : verdict?.Analysis.P1DiffPct;
        var p99DiffPct = hasEvidence ? PercentDiff(p99Before, p99After) : verdict?.Analysis.P99DiffPct;

        var beforeSec = ActualSeconds(before);
        var afterSec = ActualSeconds(after);
        var programVerified = new List<string>
        {
            beforeSec > 0 && afterSec > 0
                ? Str.T("Str.ProofCheckActualDuration", beforeSec, afterSec)
                : Str.T("Str.ProofCheckDuration", before?.DurationSec ?? 60),
            result.AcrossReboot ? Str.T("Str.RebootComparisonTitle")
                : Str.T(isSingle ? "Str.ProofCheckSingleItem" : "Str.ProofCheckBundleItem", ids.Count),
        };
        var hasEvidenceIssue = !string.IsNullOrWhiteSpace(result.ReasonCode)
            || verdict?.Decision == GainDecision.Insufficient;
        if (!result.AcrossReboot && !hasEvidenceIssue && before?.TargetProcessId is > 0 && before.TargetProcessId == after?.TargetProcessId)
            programVerified.Add(Str.T("Str.ProofCheckSamePid"));
        if (before is { EventsLost: null or 0 } && after is { EventsLost: null or 0 })
            programVerified.Add(Str.T("Str.ProofCheckNoDrop"));
        if (before?.ForegroundInterrupted == false && after?.ForegroundInterrupted == false)
            programVerified.Add(Str.T("Str.ProofCheckForeground"));

        var playerConfirmed = new List<string>();
        var sceneText = TriageCardBuilder.Clean(setup?.Scene ?? before?.Conditions?.Setup.Scene);
        if (!string.IsNullOrWhiteSpace(setup?.Scene ?? before?.Conditions?.Setup.Scene))
            playerConfirmed.Add(Str.T("Str.ProofConfirmScene", sceneText));
        var qualityText = setup?.Quality ?? before?.Conditions?.Setup.Quality;
        if (!string.IsNullOrWhiteSpace(qualityText))
            playerConfirmed.Add(Str.T("Str.ProofConfirmQuality", TriageCardBuilder.Clean(qualityText)));
        var fg = setup?.FrameGeneration ?? before?.Conditions?.Setup.FrameGeneration ?? ComparisonFrameGeneration.Unknown;
        playerConfirmed.Add(Str.T(fg switch
        {
            ComparisonFrameGeneration.Off => "Str.ProofConfirmFgOff",
            ComparisonFrameGeneration.On => "Str.ProofConfirmFgOn",
            _ => "Str.ProofConfirmFgUnknown",
        }));

        var unverified = new List<string>();
        if (result.AcrossReboot) unverified.Add(Str.T("Str.RebootBoundary"));
        if (hasEvidenceIssue && !string.IsNullOrWhiteSpace(verdict?.ReasonKey))
            unverified.Add(Str.T(verdict.ReasonKey));
        if (!string.IsNullOrWhiteSpace(result.RollbackError))
            unverified.Add(Str.T("Str.ProofBoundRollbackFailed", TriageCardBuilder.Clean(result.RollbackError)));
        unverified.Add(Str.T("Str.ProofBoundSegments"));
        unverified.Add(Str.T("Str.ProofBoundUnparsedConfig"));
        unverified.Add(Str.T("Str.ProofBoundLocalOnly"));

        // 对照卡把“帧时间显著更稳”也判为 Keep，战报必须与对照卡结论一致，不能把 Keep 降格为无收益。
        var detailCode = verdict?.Decision == GainDecision.Keep
            ? VerdictCodes.VerdictConfirmed
            : verdict?.Analysis.Verdict ?? (verdict?.Decision switch
            {
                GainDecision.Rollback => VerdictCodes.VerdictHarmful,
                _ => VerdictCodes.VerdictInsufficient,
            });

        return new ProofCardData(
            AppVersion: hw.AppVersion,
            CapturedAt: after?.StartedAt ?? DateTimeOffset.Now,
            GameDisplayName: gameName,
            Scene: sceneText,
            ItemSummary: itemSummary,
            IsSingleItem: isSingle,
            HardwareCpu: hw.Cpu,
            HardwareGpu: hw.Gpu,
            HardwareDriver: hw.DriverVersion ?? Str.T("Str.Unknown"),
            HardwareRam: hw.RamSummary,
            HardwareDisplay: hw.DisplaySummary,
            AvgBefore: avgBefore,
            AvgAfter: avgAfter,
            P1Before: p1Before,
            P1After: p1After,
            P99Before: p99Before,
            P99After: p99After,
            StuttersBefore: stutBefore,
            StuttersAfter: stutAfter,
            AvgDiffPct: avgDiffPct,
            AvgDiffLowerPct: verdict?.Analysis.AvgDiffLowerPct,
            AvgDiffUpperPct: verdict?.Analysis.AvgDiffUpperPct,
            P1DiffPct: p1DiffPct,
            P99DiffPct: p99DiffPct,
            SegmentsBefore: verdict?.Analysis.RoundsBase ?? 0,
            SegmentsAfter: verdict?.Analysis.RoundsTest ?? 0,
            SampleSeconds: beforeSec > 0 ? (int)Math.Round(beforeSec) : before?.DurationSec ?? 60,
            VerdictCode: detailCode,
            RolledBack: result.RolledBack,
            ProgramVerified: programVerified,
            PlayerConfirmed: playerConfirmed,
            UnverifiedBounds: unverified,
            SampleSecondsAfter: afterSec > 0 ? (int)Math.Round(afterSec) : after?.DurationSec ?? before?.DurationSec ?? 60)
            { AcrossReboot = result.AcrossReboot };
    }

    internal static ProofCardData FromBenchmarkPair(
        TuningAdviceResult before,
        TuningAdviceResult after,
        BenchmarkDelta delta,
        string gamePath)
    {
        var hw = TriageCardBuilder.CaptureHardwareSummary();
        var gameName = SafeDisplayName(gamePath);
        var scene = TriageCardBuilder.Clean(after.Run.Conditions?.Setup.Scene ?? GameTuning.Scene(gamePath));
        var isSameConfigRetest = string.IsNullOrWhiteSpace(delta.Changed);
        var changed = isSameConfigRetest
            ? Str.T("Str.ProofBenchSameConfig")
            : string.Equals(delta.Changed, "resolution", StringComparison.Ordinal)
                ? Str.T("Str.TuneResolutionLabel")
                : GameVideoConfig.Label(delta.Changed!);

        var avgPct = PercentDiff(before.Run.AvgFps, after.Run.AvgFps);
        var p1Pct = PercentDiff(before.Run.P1Low, after.Run.P1Low);
        var p99Pct = PercentDiff(before.Run.P99Ms, after.Run.P99Ms);

        // 同配置零改动复测只作为可重复性参考，绝不宣称“本机有效·建议保留”。
        var verdictCode = isSameConfigRetest
            ? "same-config-retest"
            : avgPct switch
            {
                >= 2.0 when p99Pct is null or <= 3.0 => VerdictCodes.VerdictConfirmed,
                <= -2.0 => VerdictCodes.VerdictHarmful,
                _ when p99Pct is > 5.0 => VerdictCodes.VerdictTradeoff,
                not null when Math.Abs(avgPct.Value) < 2.0 => VerdictCodes.VerdictNegligible,
                _ => VerdictCodes.VerdictUncertain,
            };

        var beforeSec = ActualSeconds(before.Run);
        var afterSec = ActualSeconds(after.Run);
        var programVerified = new List<string>
        {
            beforeSec > 0 && afterSec > 0
                ? Str.T("Str.ProofCheckActualDuration", beforeSec, afterSec)
                : Str.T("Str.ProofCheckDuration", after.Run.DurationSec),
            Str.T("Str.ProofCheckSameConfig"),
        };
        if (before.Run is { EventsLost: null or 0 } && after.Run is { EventsLost: null or 0 })
            programVerified.Add(Str.T("Str.ProofCheckNoDrop"));
        if (before.Run.ForegroundInterrupted == false && after.Run.ForegroundInterrupted == false)
            programVerified.Add(Str.T("Str.ProofCheckForeground"));

        var unverified = new List<string>();
        if (isSameConfigRetest)
            unverified.Add(Str.T("Str.ProofBoundSameConfigRetest"));
        unverified.Add(Str.T("Str.ProofBoundTwoRuns"));
        unverified.Add(Str.T("Str.ProofBoundUnparsedConfig"));
        unverified.Add(Str.T("Str.ProofBoundLocalOnly"));

        return new ProofCardData(
            AppVersion: hw.AppVersion,
            CapturedAt: after.Run.StartedAt,
            GameDisplayName: gameName,
            Scene: scene,
            ItemSummary: changed,
            IsSingleItem: !isSameConfigRetest,
            HardwareCpu: hw.Cpu,
            HardwareGpu: hw.Gpu,
            HardwareDriver: hw.DriverVersion ?? Str.T("Str.Unknown"),
            HardwareRam: hw.RamSummary,
            HardwareDisplay: hw.DisplaySummary,
            AvgBefore: before.Run.AvgFps,
            AvgAfter: after.Run.AvgFps,
            P1Before: before.Run.P1Low,
            P1After: after.Run.P1Low,
            P99Before: before.Run.P99Ms,
            P99After: after.Run.P99Ms,
            StuttersBefore: before.Run.Stutters,
            StuttersAfter: after.Run.Stutters,
            AvgDiffPct: avgPct,
            AvgDiffLowerPct: null,
            AvgDiffUpperPct: null,
            P1DiffPct: p1Pct,
            P99DiffPct: p99Pct,
            SegmentsBefore: 0,
            SegmentsAfter: 0,
            SampleSeconds: beforeSec > 0 ? (int)Math.Round(beforeSec) : before.Run.DurationSec,
            VerdictCode: verdictCode,
            RolledBack: false,
            ProgramVerified: programVerified,
            PlayerConfirmed:
            [
                Str.T("Str.ProofConfirmScene", scene),
                Str.T(after.Run.Conditions?.Setup.FrameGeneration switch
                {
                    ComparisonFrameGeneration.Off => "Str.ProofConfirmFgOff",
                    ComparisonFrameGeneration.On => "Str.ProofConfirmFgOn",
                    _ => "Str.ProofConfirmFgUnknown",
                }),
            ],
            UnverifiedBounds: unverified,
            SampleSecondsAfter: afterSec > 0 ? (int)Math.Round(afterSec) : after.Run.DurationSec);
    }

    private static double? PercentDiff(double before, double after)
        => before > 0 && double.IsFinite(before) && double.IsFinite(after)
            ? (after - before) / before * 100.0
            : null;

    private static double ActualSeconds(CaptureRun? run)
        => run?.SampleElapsedMs is { } ms and > 0 ? ms / 1000.0 : 0;

    public static string BuildSanitizedJson(ProofCardData data)
        => JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            exportedAt = DateTimeOffset.Now,
            data.AppVersion,
            data.CapturedAt,
            game = TriageCardBuilder.Clean(data.GameDisplayName),
            scene = TriageCardBuilder.Clean(data.Scene),
            itemSummary = TriageCardBuilder.Clean(data.ItemSummary),
            data.IsSingleItem,
            hardware = new
            {
                cpu = TriageCardBuilder.Clean(data.HardwareCpu),
                gpu = TriageCardBuilder.Clean(data.HardwareGpu),
                driver = TriageCardBuilder.Clean(data.HardwareDriver),
                ram = TriageCardBuilder.Clean(data.HardwareRam),
                display = TriageCardBuilder.Clean(data.HardwareDisplay),
            },
            metrics = new
            {
                data.AvgBefore,
                data.AvgAfter,
                data.P1Before,
                data.P1After,
                data.P99Before,
                data.P99After,
                data.StuttersBefore,
                data.StuttersAfter,
                data.AvgDiffPct,
                data.AvgDiffLowerPct,
                data.AvgDiffUpperPct,
                data.P1DiffPct,
                data.P99DiffPct,
                data.SegmentsBefore,
                data.SegmentsAfter,
                data.SampleSeconds,
                sampleSecondsAfter = data.SampleSecondsAfter > 0 ? data.SampleSecondsAfter : data.SampleSeconds,
            },
            verdict = new { data.VerdictCode, data.RolledBack, data.AcrossReboot },
            transparency = new
            {
                programVerified = data.ProgramVerified.Select(TriageCardBuilder.Clean).ToArray(),
                playerConfirmed = data.PlayerConfirmed.Select(TriageCardBuilder.Clean).ToArray(),
                unverifiedBounds = data.UnverifiedBounds.Select(TriageCardBuilder.Clean).ToArray(),
            },
        }, JsonOpts);

    public static string JsonPathFor(string pngPath)
        => Path.ChangeExtension(Path.GetFullPath(pngPath), ".proof.json");

    public static void Export(ProofCardData data, string pngPath, bool includeJson = true, bool darkTheme = true)
    {
        var fullPng = Path.GetFullPath(pngPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPng)!);
        var bytes = RenderPng(data, darkTheme);
        if (!includeJson)
        {
            AtomicFile.WriteAllBytes(fullPng, bytes);
            return;
        }

        var jsonPath = JsonPathFor(fullPng);
        var json = BuildSanitizedJson(data);
        byte[]? previousPng = File.Exists(fullPng) ? File.ReadAllBytes(fullPng) : null;
        AtomicFile.WriteAllBytes(fullPng, bytes);
        try
        {
            AtomicFile.WriteAllTextDurable(jsonPath, json, new UTF8Encoding(false));
        }
        catch
        {
            // 若配套 JSON 写失败，尽力还原 PNG，避免新图配旧数据。
            try
            {
                if (previousPng is not null) AtomicFile.WriteAllBytes(fullPng, previousPng);
                else if (File.Exists(fullPng)) File.Delete(fullPng);
            }
            catch { }
            throw;
        }
    }

    public static byte[] RenderPng(ProofCardData data, bool darkTheme = true)
    {
        var visual = BuildVisual(data, darkTheme);
        visual.Measure(new Size(CardWidth, double.PositiveInfinity));
        var height = Math.Max(640, (int)Math.Ceiling(visual.DesiredSize.Height));
        visual.Arrange(new Rect(0, 0, CardWidth, height));
        visual.UpdateLayout();

        var rtb = new RenderTargetBitmap(CardWidth, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static FrameworkElement BuildVisual(ProofCardData data, bool dark)
    {
        var bg = BrushOf(dark ? "#0E131D" : "#F7F9FC");
        var surface = BrushOf(dark ? "#151D2B" : "#FFFFFF");
        var line = BrushOf(dark ? "#25324A" : "#D8E1EE");
        var textPrimary = BrushOf(dark ? "#EEF3FC" : "#0F172A");
        var textMuted = BrushOf(dark ? "#95A4BE" : "#51607A");
        var accent = BrushOf(dark ? "#5B92FF" : "#183FB9");
        var accentSoft = BrushOf(dark ? "#1B2A46" : "#E8EFFD");
        var okBrush = BrushOf(dark ? "#34D399" : "#0D7A53");
        var warnBrush = BrushOf(dark ? "#F59E0B" : "#B45309");
        var dangerBrush = BrushOf(dark ? "#F87171" : "#B91C1C");

        var (stampText, stampBrush) = ResolveStamp(data.VerdictCode, data.RolledBack, okBrush, warnBrush, dangerBrush, accent);
        if (data.AcrossReboot)
            stampText = Str.T(RebootComparison.Label(data.VerdictCode)) +
                (data.RolledBack ? " · " + Str.T("Str.ComparisonRolledBack") : "");
        var bodyFont = TryFont("ConsoleFont") ?? new FontFamily("Microsoft YaHei UI");
        var numFont = TryFont("ConsoleNumbers") ?? new FontFamily("Consolas");

        var root = new Border
        {
            Width = CardWidth,
            Background = bg,
            Padding = new Thickness(36, 32, 36, 28),
        };
        var stack = new StackPanel();
        root.Child = stack;

        // 1. 顶部品牌与结论印章
        var header = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock
        {
            Text = Str.T("Str.ProofCardBrand", data.AppVersion),
            FontFamily = bodyFont, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = accent,
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = $"{TriageCardBuilder.Clean(data.GameDisplayName)} · {TriageCardBuilder.Clean(data.ItemSummary)}",
            FontFamily = bodyFont, FontSize = 26, FontWeight = FontWeights.SemiBold, Foreground = textPrimary,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 18, 0),
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = $"{TriageCardBuilder.Clean(data.Scene)}  |  {data.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm}",
            FontFamily = bodyFont, FontSize = 13.5, Foreground = textMuted, Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titleStack);

        var stamp = new Border
        {
            Background = accentSoft, BorderBrush = stampBrush, BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(18, 10, 18, 10),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = stampText, FontFamily = bodyFont, FontSize = 16, FontWeight = FontWeights.SemiBold,
                Foreground = stampBrush,
            },
        };
        Grid.SetColumn(stamp, 1);
        header.Children.Add(stamp);
        stack.Children.Add(header);

        // 2. 硬件与环境概要条
        var hwBar = new Border
        {
            Background = surface, BorderBrush = line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(18, 12, 18, 12),
            Margin = new Thickness(0, 0, 0, 16),
        };
        var hwGrid = new Grid();
        for (var i = 0; i < 4; i++) hwGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddHwCell(hwGrid, 0, "CPU", data.HardwareCpu, bodyFont, textMuted, textPrimary);
        AddHwCell(hwGrid, 1, "GPU", $"{data.HardwareGpu} ({data.HardwareDriver})", bodyFont, textMuted, textPrimary);
        AddHwCell(hwGrid, 2, Str.T("Str.Memory"), data.HardwareRam, bodyFont, textMuted, textPrimary);
        AddHwCell(hwGrid, 3, Str.T("Str.ConsoleDisplay"), data.HardwareDisplay, bodyFont, textMuted, textPrimary);
        hwBar.Child = hwGrid;
        stack.Children.Add(hwBar);

        // 3. 核心实测对比卡（Avg / 1% Low / P99 + 条形对照）
        var metricsCard = new Border
        {
            Background = surface, BorderBrush = line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(20, 16, 20, 16),
            Margin = new Thickness(0, 0, 0, 16),
        };
        var metricsStack = new StackPanel();
        var kpiGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        for (var i = 0; i < 3; i++) kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddMetricCell(kpiGrid, 0, Str.T("Str.ComparisonCardAvgFps"),
            $"{data.AvgBefore:0.0} → {data.AvgAfter:0.0} FPS",
            FormatSignedPct(data.AvgDiffPct, higherIsBetter: true, okBrush, dangerBrush, textMuted),
            bodyFont, numFont, textMuted, textPrimary);
        AddMetricCell(kpiGrid, 1, Str.T("Str.ComparisonCardP1Low"),
            $"{data.P1Before:0.0} → {data.P1After:0.0} FPS",
            FormatSignedPct(data.P1DiffPct, higherIsBetter: true, okBrush, dangerBrush, textMuted),
            bodyFont, numFont, textMuted, textPrimary);
        AddMetricCell(kpiGrid, 2, Str.T("Str.ComparisonCardP99"),
            $"{data.P99Before:0.0} → {data.P99After:0.0} ms",
            FormatSignedPct(data.P99DiffPct, higherIsBetter: false, okBrush, dangerBrush, textMuted),
            bodyFont, numFont, textMuted, textPrimary);
        metricsStack.Children.Add(kpiGrid);

        // 对比横条
        AddBarRow(metricsStack, Str.T("Str.ComparisonCardAvgFps"), data.AvgBefore, data.AvgAfter, "FPS", bodyFont, numFont, textMuted, textPrimary, line, accent);
        AddBarRow(metricsStack, Str.T("Str.ComparisonCardP1Low"), data.P1Before, data.P1After, "FPS", bodyFont, numFont, textMuted, textPrimary, line, accent);

        var afterSeconds = data.SampleSecondsAfter > 0 ? data.SampleSecondsAfter : data.SampleSeconds;
        var detailLine = data.AvgDiffLowerPct is { } lo && data.AvgDiffUpperPct is { } hi
            ? Str.T("Str.ProofStatLineCi", lo, hi, data.SegmentsBefore, data.SegmentsAfter, data.StuttersBefore, data.StuttersAfter)
            : afterSeconds != data.SampleSeconds
                ? Str.T("Str.ProofStatLinePair", data.SampleSeconds, afterSeconds, data.StuttersBefore, data.StuttersAfter)
                : Str.T("Str.ProofStatLineSimple", data.SampleSeconds, data.StuttersBefore, data.StuttersAfter);
        metricsStack.Children.Add(new TextBlock
        {
            Text = detailLine, FontFamily = bodyFont, FontSize = 13, Foreground = textMuted,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
        });
        metricsCard.Child = metricsStack;
        stack.Children.Add(metricsCard);

        // 4. 三栏条件透明度
        var transGrid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        transGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        transGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        transGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        transGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        transGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddTransparencyColumn(transGrid, 0, Str.T("Str.ProofColProgram"), data.ProgramVerified, surface, line, okBrush, textPrimary, textMuted, bodyFont);
        AddTransparencyColumn(transGrid, 2, Str.T("Str.ProofColPlayer"), data.PlayerConfirmed, surface, line, accent, textPrimary, textMuted, bodyFont);
        AddTransparencyColumn(transGrid, 4, Str.T("Str.ProofColBounds"), data.UnverifiedBounds, surface, line, warnBrush, textPrimary, textMuted, bodyFont);
        stack.Children.Add(transGrid);

        // 5. 底部声明
        stack.Children.Add(new TextBlock
        {
            Text = Str.T("Str.ProofFooter"),
            FontFamily = bodyFont, FontSize = 12.5, Foreground = textMuted, TextWrapping = TextWrapping.Wrap,
        });

        return root;
    }

    private static (string Text, Brush Brush) ResolveStamp(
        string code, bool rolledBack, Brush ok, Brush warn, Brush danger, Brush accent) => code switch
    {
        VerdictCodes.VerdictConfirmed or "keep" => (Str.T("Str.ProofStampKeep"), ok),
        "same-config-retest" => (Str.T("Str.ProofStampSameConfigRetest"), accent),
        VerdictCodes.VerdictNegligible => (Str.T(rolledBack ? "Str.ProofStampNegligibleRolledBack" : "Str.ProofStampNegligible"), warn),
        VerdictCodes.VerdictHarmful or VerdictCodes.VerdictTradeoff or "rollback" =>
            (Str.T(rolledBack ? "Str.ProofStampHarmfulRolledBack" : "Str.ProofStampHarmful"), danger),
        _ => (Str.T(rolledBack ? "Str.ProofStampUncertainRolledBack" : "Str.ProofStampUncertain"), accent),
    };

    private static (string Text, Brush Brush) FormatSignedPct(double? pct, bool higherIsBetter, Brush ok, Brush danger, Brush muted)
    {
        if (pct is not { } v || !double.IsFinite(v)) return ("—", muted);
        var sign = v >= 0 ? "+" : "";
        var favorable = higherIsBetter ? v >= 1.5 : v <= -1.5;
        var harmful = higherIsBetter ? v <= -1.5 : v >= 1.5;
        return ($"{sign}{v:0.0}%", favorable ? ok : harmful ? danger : muted);
    }

    private static void AddHwCell(Grid grid, int col, string label, string value, FontFamily font, Brush muted, Brush primary)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, col < 3 ? 12 : 0, 0) };
        sp.Children.Add(new TextBlock { Text = label, FontFamily = font, FontSize = 12.5, Foreground = muted });
        sp.Children.Add(new TextBlock
        {
            Text = TriageCardBuilder.Clean(value), FontFamily = font, FontSize = 13.5, FontWeight = FontWeights.SemiBold,
            Foreground = primary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
        });
        Grid.SetColumn(sp, col);
        grid.Children.Add(sp);
    }

    private static void AddMetricCell(Grid grid, int col, string label, string value, (string Text, Brush Brush) delta,
        FontFamily bodyFont, FontFamily numFont, Brush muted, Brush primary)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, col < 2 ? 16 : 0, 0) };
        sp.Children.Add(new TextBlock { Text = label, FontFamily = bodyFont, FontSize = 13, Foreground = muted });
        sp.Children.Add(new TextBlock
        {
            Text = value, FontFamily = numFont, FontSize = 20, FontWeight = FontWeights.SemiBold,
            Foreground = primary, Margin = new Thickness(0, 5, 0, 0),
        });
        sp.Children.Add(new TextBlock
        {
            Text = delta.Text, FontFamily = numFont, FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = delta.Brush, Margin = new Thickness(0, 3, 0, 0),
        });
        Grid.SetColumn(sp, col);
        grid.Children.Add(sp);
    }

    private static void AddBarRow(StackPanel parent, string label, double before, double after, string unit,
        FontFamily bodyFont, FontFamily numFont, Brush muted, Brush primary, Brush track, Brush accent)
    {
        var max = Math.Max(1.0, Math.Max(before, after));
        var container = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        container.Children.Add(new TextBlock { Text = label, FontFamily = bodyFont, FontSize = 12.5, Foreground = muted, Margin = new Thickness(0, 0, 0, 4) });

        container.Children.Add(SingleBar(Str.T("Str.ProofBefore"), before, max, unit, bodyFont, numFont, muted, primary, track, muted));
        container.Children.Add(SingleBar(Str.T("Str.ProofAfter"), after, max, unit, bodyFont, numFont, muted, primary, track, accent));
        parent.Children.Add(container);
    }

    private static Grid SingleBar(string tag, double value, double max, string unit,
        FontFamily bodyFont, FontFamily numFont, Brush muted, Brush primary, Brush track, Brush fill)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });

        g.Children.Add(new TextBlock { Text = tag, FontFamily = bodyFont, FontSize = 12.5, Foreground = muted, VerticalAlignment = VerticalAlignment.Center });

        var ratio = Math.Clamp(value / max, 0, 1);
        var barHost = new Border { Background = track, CornerRadius = new CornerRadius(4), Height = 10, VerticalAlignment = VerticalAlignment.Center };
        var barFill = new Border
        {
            Background = fill, CornerRadius = new CornerRadius(4), Height = 10,
            HorizontalAlignment = HorizontalAlignment.Left, Width = Math.Max(4, Math.Round(800 * ratio)),
        };
        barHost.Child = barFill;
        Grid.SetColumn(barHost, 1);
        g.Children.Add(barHost);

        var num = new TextBlock
        {
            Text = string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {unit}"),
            FontFamily = numFont, FontSize = 13, Foreground = primary,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(num, 2);
        g.Children.Add(num);
        return g;
    }

    private static void AddTransparencyColumn(Grid grid, int col, string title, IReadOnlyList<string> lines,
        Brush surface, Brush border, Brush titleBrush, Brush primary, Brush muted, FontFamily font)
    {
        var card = new Border
        {
            Background = surface, BorderBrush = border, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12),
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title, FontFamily = font, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = titleBrush, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var line in lines)
        {
            sp.Children.Add(new TextBlock
            {
                Text = "• " + TriageCardBuilder.Clean(line), FontFamily = font, FontSize = 12.5,
                Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0),
            });
        }
        card.Child = sp;
        Grid.SetColumn(card, col);
        grid.Children.Add(card);
    }

    private static string SafeDisplayName(string gamePath)
    {
        try
        {
            var name = GameContextService.DisplayNameFor(gamePath);
            if (!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(['\\', '/', ':']) < 0)
                return TriageCardBuilder.Clean(name);
        }
        catch { /* 退回无路径文件名 */ }
        return TriageCardBuilder.Clean(Path.GetFileNameWithoutExtension(gamePath));
    }

    private static SolidColorBrush BrushOf(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private static FontFamily? TryFont(string key)
        => Application.Current?.TryFindResource(key) as FontFamily;
}
