using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

/// <summary>
/// 前后对照卡（0.5.0 M2）：显示三段式进度、增益结论与判定徽标，回滚按钮走
/// ComparisonPlanner 的备份快照还原链。应用动作由宿主页面（优化页）提供——弹既有审阅窗确认后才写系统。
/// </summary>
public partial class ComparisonCard : UserControl
{
    private ComparisonResult? _result;
    private bool _running;
    private CancellationTokenSource? _cancellation;
    private TaskCompletionSource<ComparisonSetup?>? _pendingSetup;
    private ComparisonSetup? _lastSetup;
    private string? _gamePath;

    public ComparisonCard()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            GainArchiveService.ArchiveChanged += OnArchiveChanged;
            SyncRollbackFromArchive();
        };
        Unloaded += (_, _) =>
        {
            GainArchiveService.ArchiveChanged -= OnArchiveChanged;
            _cancellation?.Cancel();
        };
    }

    private void OnArchiveChanged()
        => Dispatcher.InvokeAsync(() => { if (IsLoaded) SyncRollbackFromArchive(); });

    private void SyncRollbackFromArchive()
    {
        var result = _result;
        if (_running || result is null || result.RolledBack || string.IsNullOrWhiteSpace(result.BackupFile) || result.AppliedIds.Count == 0)
            return;
        string? normalized;
        try { normalized = Path.GetFullPath(result.BackupFile); }
        catch { return; }
        var ids = result.AppliedIds.ToHashSet(StringComparer.Ordinal);
        var entries = GainArchiveService.LoadReadOnly().Entries;
        var matched = entries.Any(e => e is { RolledBack: true, Items.Count: > 0 }
            && ids.SetEquals(e.Items)
            && !string.IsNullOrWhiteSpace(e.BackupFile)
            && string.Equals(SafeFullPath(e.BackupFile), normalized, StringComparison.OrdinalIgnoreCase));
        if (!matched) return;
        _result = result with { RolledBack = true, RollbackError = null };
        RollbackButton.Content = Str.T("Str.ComparisonRolledBack");
        RollbackButton.IsEnabled = false;
        if (result.Verdict is not null)
            SetVerdictBadge(GainDecision.Rollback, "Str.ComparisonActionRolledBack");

        static string? SafeFullPath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return null; }
        }
    }

    /// <summary>对照流程是否在跑（宿主页面据此拒绝重复启动）。</summary>
    internal bool IsRunning => _running;

    /// <summary>应用回调：宿主弹审阅窗确认后调 NativeOptimizationEngine，返回逐项回执与备份快照。</summary>
    internal delegate Task<ComparisonApplyOutcome> ApplyDelegate(
        IReadOnlyList<string> items, string? gamePath, CancellationToken ct);

    /// <summary>开始一次对照。运行中重复调用被拒绝；完成后结果留在卡上直到下一次开始。</summary>
    internal async void Start(ComparisonRequest request,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<ComparisonApplyOutcome>>? apply,
        Action? onFinished = null, Func<Task<bool>>? restartReview = null,
        RebootComparison? resume = null)
    {
        if (_running) return;
        _running = true;
        _result = null;
        _gamePath = request.GamePath;
        _lastSetup = resume?.Before?.Conditions?.Setup;
        var restart = restartReview != null || resume != null;
        ShowHeading(restart);
        RestartPanel.Visibility = Visibility.Collapsed;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        CancelComparisonButton.Visibility = Visibility.Visible;
        CancelComparisonButton.IsEnabled = true;
        RollbackButton.Visibility = Visibility.Collapsed;
        RollbackButton.Content = null;
        ExportProofButton.Visibility = Visibility.Collapsed;
        ExportProofButton.IsEnabled = false;
        ResultPanel.Visibility = Visibility.Collapsed;
        ResetStages();
        try
        {
            var progress = new StageProgress(this, Dispatcher);
            var result = restart
                ? await Task.Run(() => ComparisonPlanner.RunAsync(request, cancellation.Token,
                    progress, null, ConfirmSetupAsync, restartReview, resume?.OperationId)).ConfigureAwait(true)
                : await ComparisonPlanner.RunAsync(request, cancellation.Token, progress, apply,
                    string.IsNullOrWhiteSpace(request.GamePath) ? null : ConfirmSetupAsync).ConfigureAwait(true);
            if (result.WaitingForRestart) LoadPending();
            else if (!result.Ok && restart && RebootComparison.Pending)
            {
                LoadPending();
                StatusText.Text = PrivacyScrub.Sanitize(result.Error ?? "");
            }
            else if (result.Ok && result.Verdict is not null) ShowVerdict(result);
            else ShowFailure(result);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Str.T("Str.ComparisonCancelled");
        }
        catch (Exception ex)
        {
            if (restart && RebootComparison.Pending) LoadPending();
            StatusText.Text = Str.T("Str.ComparisonFailed", PrivacyScrub.Sanitize(ex.Message));
        }
        finally
        {
            _running = false;
            _pendingSetup = null;
            _cancellation = null;
            CancelComparisonButton.Visibility = Visibility.Collapsed;
            SetupPanel.Visibility = Visibility.Collapsed;
            onFinished?.Invoke();
        }
    }

    private async Task<ComparisonSetup?> ConfirmSetupAsync(ComparisonStage stage, CancellationToken ct)
    {
        var prompt = new TaskCompletionSource<ComparisonSetup?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            _pendingSetup = prompt;
            PresentSetup(stage, _lastSetup);
        });
        return await prompt.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    internal void PresentSetup(ComparisonStage stage, ComparisonSetup? previous)
    {
        RestartPanel.Visibility = Visibility.Collapsed;
        CancelComparisonButton.Visibility = Visibility.Visible;
        SetupPromptText.Text = Str.T(stage == ComparisonStage.Before
            ? "Str.ComparisonSetupBefore" : "Str.ComparisonSetupAfter");
        SetupScene.Text = previous?.Scene ?? (GameTuning.Identify(_gamePath) == CompetitiveGame.DeltaForce
            ? Str.T("Str.ComparisonDefaultScene") : "");
        SetupQuality.Text = previous?.Quality ?? "";
        SetupFrameGeneration.SelectedIndex = (int)(previous?.FrameGeneration ?? ComparisonFrameGeneration.Unknown);
        SetupValidation.Text = "";
        SetupPanel.Visibility = Visibility.Visible;
        SetupScene.Focus();
    }

    private void ConfirmSetup_Click(object sender, RoutedEventArgs e)
    {
        var scene = SetupScene.Text.Trim();
        var quality = SetupQuality.Text.Trim();
        if (scene.Length == 0 || quality.Length == 0 || (scene + quality).Any(char.IsControl))
        {
            SetupValidation.Text = Str.T("Str.ComparisonSetupMissing");
            return;
        }
        if (SetupFrameGeneration.SelectedIndex < 1)
        {
            SetupValidation.Text = Str.T("Str.ComparisonSetupSelectFrameGeneration");
            return;
        }
        _lastSetup = new(scene, quality, (ComparisonFrameGeneration)SetupFrameGeneration.SelectedIndex);
        SetupPanel.Visibility = Visibility.Collapsed;
        StatusText.Text = Str.T("Str.ComparisonReturnToGame");
        _pendingSetup?.TrySetResult(_lastSetup);
    }

    private void CancelComparison_Click(object sender, RoutedEventArgs e)
    {
        CancelComparisonButton.IsEnabled = false;
        _cancellation?.Cancel();
    }

    /// <summary>结论卡上的一键回滚：按本流程自己的备份快照还原。</summary>
    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        var result = _result;
        if (result is null || result.RolledBack || _running) return;
        _running = true;
        RollbackButton.IsEnabled = false;
        ExportProofButton.IsEnabled = false;
        StatusText.Text = Str.T("Str.ComparisonRollingBack");
        try
        {
            var rollback = await Task.Run(() => ComparisonPlanner.Rollback(result.BackupFile, result.AppliedIds))
                .ConfigureAwait(true);
            if (rollback.Ok)
            {
                _result = result with { RolledBack = true, RollbackError = null };
                RollbackButton.Content = Str.T("Str.ComparisonRolledBack");
                StatusText.Text = result.AcrossReboot ? Str.T("Str.RebootRestored")
                    : Str.T("Str.ComparisonRollbackDone", rollback.RestoredCount);
                SetVerdictBadge(GainDecision.Rollback, "Str.ComparisonActionRolledBack");
            }
            else
            {
                _result = result with { RollbackError = rollback.Error };
                RollbackButton.IsEnabled = true;
                StatusText.Text = Str.T("Str.ComparisonRollbackFailed", PrivacyScrub.Sanitize(rollback.Error ?? ""));
            }
        }
        catch (Exception ex)
        {
            _result = result with { RollbackError = ex.Message };
            RollbackButton.IsEnabled = true;
            StatusText.Text = Str.T("Str.ComparisonRollbackFailed", PrivacyScrub.Sanitize(ex.Message));
        }
        finally
        {
            _running = false;
            ExportProofButton.IsEnabled = _result?.Verdict is not null;
        }
    }

    private async void ExportProof_Click(object sender, RoutedEventArgs e)
    {
        SyncRollbackFromArchive();
        if (_running || _result?.Verdict is null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Str.T("Str.ProofExportDialogTitle"),
            Filter = Str.T("Str.ProofExportFilter"),
            FilterIndex = 1,
            FileName = Str.T("Str.ProofExportFileName", DateTime.Now),
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        SyncRollbackFromArchive();
        var result = _result;
        if (_running || result?.Verdict is null) return;

        var includeJson = dlg.FilterIndex == 1;
        if (includeJson)
        {
            var jsonPath = ComparisonProofCard.JsonPathFor(dlg.FileName);
            if (File.Exists(jsonPath) && !DialogService.Confirm(
                Str.T("Str.ProofExportOverwriteJsonTitle"),
                Str.T("Str.ProofExportOverwriteJsonBody", Path.GetFileName(jsonPath))))
            {
                includeJson = false;
            }
        }

        _running = true;
        var rollbackWasEnabled = RollbackButton.IsEnabled;
        RollbackButton.IsEnabled = false;
        ExportProofButton.IsEnabled = false;
        try
        {
            var gamePath = _gamePath ?? AppState.GamePath;
            var setup = _lastSetup;
            var data = await Task.Run(() => ComparisonProofCard.FromComparison(result, gamePath, setup)).ConfigureAwait(true);
            ComparisonProofCard.Export(data, dlg.FileName, includeJson: includeJson, darkTheme: ThemeManager.IsDarkResolved);
            StatusText.Text = Str.T(includeJson ? "Str.ProofExportDone" : "Str.ProofExportDonePngOnly", Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex)
        {
            StatusText.Text = PrivacyScrub.Sanitize(ex.Message);
        }
        finally
        {
            _running = false;
            RollbackButton.IsEnabled = rollbackWasEnabled && _result is { RolledBack: false };
            ExportProofButton.IsEnabled = _result?.Verdict is not null;
        }
    }

    // ---- 渲染 ----

    /// <summary>渲染一次完成的对照结论（宿主与测试共用）。</summary>
    internal void ShowVerdict(ComparisonResult result)
    {
        RestartPanel.Visibility = Visibility.Collapsed;
        SetupPanel.Visibility = CancelComparisonButton.Visibility = Visibility.Collapsed;
        ShowHeading(result.AcrossReboot);
        if (result.AcrossReboot)
            ComparisonDescription.Text = Str.T("Str.RebootBoundary");
        _result = result;
        HighlightStage(ComparisonStage.Verdict);
        RenderVerdict(result);
    }

    /// <summary>渲染对照失败态（宿主与测试共用）。</summary>
    internal void ShowFailure(ComparisonResult result) => RenderFailure(result);

    /// <summary>高亮某个阶段（宿主与测试共用）。</summary>
    internal void ShowStage(ComparisonStage stage) => HighlightStage(stage);

    /// <summary>同步 IProgress：在调用线程直接高亮阶段（BeginInvoke 回 UI）。</summary>
    private sealed class StageProgress(ComparisonCard card, Dispatcher dispatcher) : IProgress<ComparisonStage>
    {
        public void Report(ComparisonStage stage) =>
            dispatcher.BeginInvoke(() => card.HighlightStage(stage));
    }

    private void HighlightStage(ComparisonStage stage)
    {
        ResetStages();
        var accent = (Brush)FindResource("AccentBrush");
        var dot = StageDot(stage);
        var text = stage switch
        {
            ComparisonStage.Before => StageBeforeText,
            ComparisonStage.Apply => StageApplyText,
            ComparisonStage.Cooldown => StageCooldownText,
            ComparisonStage.After => StageAfterText,
            _ => StageVerdictText,
        };
        dot.Background = accent;
        text.Foreground = accent;
        StatusText.Text = Str.T(StageTextKey(stage) + "Status");
    }

    private Border StageDot(ComparisonStage stage) => stage switch
    {
        ComparisonStage.Before => StageBeforeDot,
        ComparisonStage.Apply => StageApplyDot,
        ComparisonStage.Cooldown => StageCooldownDot,
        ComparisonStage.After => StageAfterDot,
        _ => StageVerdictDot,
    };

    private static string StageTextKey(ComparisonStage stage) => stage switch
    {
        ComparisonStage.Before => "Str.ComparisonStageBefore",
        ComparisonStage.Apply => "Str.ComparisonStageApply",
        ComparisonStage.Cooldown => "Str.ComparisonStageCooldown",
        ComparisonStage.After => "Str.ComparisonStageAfter",
        _ => "Str.ComparisonStageVerdict",
    };

    private void ResetStages()
    {
        var border = (Brush)FindResource("BorderBrush");
        var text = (Brush)FindResource("TextSecondaryBrush");
        foreach (var (dot, label) in new (Border, TextBlock)[]
        {
            (StageBeforeDot, StageBeforeText), (StageApplyDot, StageApplyText),
            (StageCooldownDot, StageCooldownText), (StageAfterDot, StageAfterText),
            (StageVerdictDot, StageVerdictText),
        })
        {
            dot.Background = border;
            label.Foreground = text;
        }
    }

    private void RenderFailure(ComparisonResult result)
    {
        ResetStages();
        if (result.FailedStage is { } stage)
            StageDot(stage).Background = (Brush)FindResource("DangerBrush");
        ResultPanel.Visibility = Visibility.Collapsed;
        ExportProofButton.Visibility = Visibility.Collapsed;
        StatusText.Text = Str.T("Str.ComparisonFailed", PrivacyScrub.Sanitize(result.Error ?? ""));
        AppendRawCapture(result.Before, "Str.ComparisonStageBefore");
        AppendRawCapture(result.After, "Str.ComparisonStageAfter");
        _result = result;
        var canRestore = !result.RolledBack && result.AppliedIds.Count > 0 && File.Exists(result.BackupFile);
        RollbackButton.Visibility = canRestore ? Visibility.Visible : Visibility.Collapsed;
        RollbackButton.Content = Str.T("Str.ComparisonRollbackNow");
        RollbackButton.IsEnabled = canRestore;
    }

    private void RenderVerdict(ComparisonResult result)
    {
        var verdict = result.Verdict!;
        ResultPanel.Visibility = Visibility.Visible;
        SetVerdictBadge(verdict.Decision, verdict.ReasonKey);

        var gain = GainVerdict.FormatGain(verdict.Analysis);
        GainText.Text = verdict.Analysis.AvgDiffLowerPct is { } lo && verdict.Analysis.AvgDiffUpperPct is { } hi
            ? Str.T("Str.GainCi", gain, lo, hi)
            : gain;
        AvgText.Text = verdict.Analysis.AvgBase is { } b && verdict.Analysis.AvgTest is { } a
            ? string.Create(CultureInfo.InvariantCulture, $"{b:0.#} → {a:0.#}")
            : "—";
        P1LowText.Text = FormatPercentDiff(verdict.Analysis.P1DiffPct);
        P99Text.Text = FormatPercentDiff(verdict.Analysis.P99DiffPct);
        SampleNoteText.Text = Str.T(result.AcrossReboot ? "Str.RebootSample" : "Str.ComparisonSampleNote",
            verdict.SegmentsBefore, verdict.SegmentsAfter,
            verdict.Analysis.RoundsBase + verdict.Analysis.RoundsTest);
        RenderFrameEvidence(result, verdict);
        AdviceText.Visibility = result.AcrossReboot ? Visibility.Collapsed : Visibility.Visible;
        AdviceText.Text = result.AcrossReboot ? "" : Str.T(verdict.Decision switch
        {
            GainDecision.Keep => "Str.ComparisonAdviceKeep",
            GainDecision.Rollback => "Str.ComparisonAdviceRollback",
            _ => "Str.ComparisonAdviceInsufficient",
        });

        RollbackButton.Visibility = verdict.Decision == GainDecision.Keep && !result.AcrossReboot || result.RolledBack
            ? Visibility.Collapsed : Visibility.Visible;
        RollbackButton.Content = Str.T("Str.ComparisonRollbackNow");
        RollbackButton.IsEnabled = true;
        ExportProofButton.Visibility = Visibility.Visible;
        ExportProofButton.IsEnabled = true;
        StatusText.Text = result.Error is { } report
            ? PrivacyScrub.Sanitize(report) : Str.T("Str.ComparisonDone");
    }

    private void RenderFrameEvidence(ComparisonResult result, GainVerdictResult verdict)
    {
        LongFramesText.Visibility = FrameTypesText.Visibility = ConditionsNoteText.Visibility = Visibility.Collapsed;
        if (verdict.FrameEvidence is { } frames)
        {
            AvgText.Text = Pair(frames.Before.AvgFps, frames.After.AvgFps);
            P1LowText.Text = Pair(frames.Before.P1Low, frames.After.P1Low);
            P99Text.Text = Pair(frames.Before.P99Ms, frames.After.P99Ms);
            LongFramesText.Text = Str.T("Str.ComparisonLongFrames",
                Pair(frames.LongFramesPerMinuteBefore, frames.LongFramesPerMinuteAfter));
            LongFramesText.Visibility = Visibility.Visible;
            if (frames.TimeEstimated)
                SampleNoteText.Text += " " + Str.T("Str.ComparisonEstimatedClock");
            if (frames.RenderedFpsBefore is { } rb && frames.RenderedFpsAfter is { } ra
                && frames.DisplayedFpsBefore is { } db && frames.DisplayedFpsAfter is { } da)
            {
                FrameTypesText.Text = Str.T("Str.ComparisonFrameTypeValues", Pair(rb, ra), Pair(db, da));
                FrameTypesText.Visibility = Visibility.Visible;
            }
        }
        if (result.Before?.ForegroundInterrupted is not null || result.After?.ForegroundInterrupted is not null)
            SampleNoteText.Text += " " + Str.T("Str.ComparisonForegroundSampling", CaptureOrchestrator.ForegroundPollIntervalMs);
        if (result.Before?.Conditions is { } conditions)
        {
            ConditionsNoteText.Text = Str.T("Str.ComparisonSetupSummary", conditions.Setup.Scene,
                conditions.Setup.Quality, Str.T(conditions.Setup.FrameGeneration switch
                {
                    ComparisonFrameGeneration.Off => "Str.ComparisonSetupFgOff",
                    ComparisonFrameGeneration.On => "Str.ComparisonSetupFgOn",
                    _ => "Str.ConditionsUnknown",
                }));
            ConditionsNoteText.Visibility = Visibility.Visible;
        }
    }

    private void AppendRawCapture(CaptureRun? run, string labelKey)
    {
        if (run is { Error: null, Frames: > 0 })
            StatusText.Text += "\n" + Str.T("Str.ComparisonRawCapture", Str.T(labelKey), run.AvgFps, run.P1Low, run.P99Ms);
    }

    private static string Pair(double before, double after) =>
        string.Create(CultureInfo.CurrentCulture, $"{before:0.#} → {after:0.#}");

    private void SetVerdictBadge(GainDecision decision, string reasonKey)
    {
        VerdictText.Text = _result is { AcrossReboot: true, RolledBack: false, Verdict: { } verdict }
            ? Str.T(RebootComparison.Label(verdict.Decision == GainDecision.Keep ? "keep" : verdict.Analysis.Verdict))
            : Str.T(reasonKey);
        // 配色只用既有主题键：保留=强调色，回滚=危险色，证据不足=次级文字。
        var (fill, stroke) = decision switch
        {
            GainDecision.Keep => ("AccentSoftBrush", "AccentBrush"),
            GainDecision.Rollback => ("SurfaceBrush", "DangerBrush"),
            _ => ("SurfaceBrush", "TextSecondaryBrush"),
        };
        VerdictBadge.Background = (Brush)FindResource(fill);
        VerdictIcon.Stroke = (Brush)FindResource(stroke);
        VerdictText.Foreground = (Brush)FindResource(stroke);
        VerdictIcon.Data = Geometry.Parse(decision switch
        {
            GainDecision.Keep => "M1.5,7.5 L6,12 L12.5,4",
            GainDecision.Rollback => "M7,2.5 L2.5,7 L7,11.5 M2.5,7 L13,7",
            _ => "M7,2.5 A1.5,1.5 0 1 1 7,5.5 M7,7.5 L7,11.5",
        });
    }

    private static string FormatPercentDiff(double? diff) => diff is null
        ? "—"
        : (diff.Value >= 0 ? "+" : "") + diff.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%";
}
