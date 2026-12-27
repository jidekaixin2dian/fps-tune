using System.IO;
using System.Windows;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class GameTuningView
{
    internal Func<CaptureRequest, CancellationToken, Task<CaptureRun>> Capture { get; set; } = CaptureOrchestrator.CaptureAsync;
    private CancellationTokenSource? _adviceCapture;
    private CancellationTokenSource? _adviceReader;
    private bool _adviceRead;
    private int _adviceGeneration;
    private DisplayQualityService.DrsAdvancedSnapshot? _adviceDriver;
    private TuningAdviceResult? _adviceResult;
    private TuningAdviceResult? _previousAdvice;
    private BenchmarkDelta? _lastBenchmarkDelta;
    private string? _machineRiskText;
    private bool HasAdvice => _caps.SupportsAdvice;

    private void RefreshAdviceSettings()
    {
        if (HasAdvice && AdvicePanel is not null)
            RenderAdvice();
    }

    private async Task ReadAdviceAsync()
    {
        if (!HasAdvice || _closed || _adviceCapture is not null)
            return;
        _adviceReader?.Cancel();
        using var reader = new CancellationTokenSource();
        _adviceReader = reader;
        var generation = ++_adviceGeneration;
        var configKey = _config is null ? null : GameTuning.Key(_config.Path);
        var multiple = SourceBox.Items.Count > 1;
        var loadSample = !_adviceRead && (configKey is not null || SourceBox.Items.Count == 0);
        var gameKey = SessionConditionRules.CaptureGame(_gamePath, null).GameKey!;
        try
        {
            var previous = await Task.Run(() =>
            {
                DisplayQualityService.DrsAdvancedSnapshot? driver = null;
                try { driver = DisplayQualityService.ReadAdvancedSettings(Path.GetFileName(_gamePath)); }
                catch (Exception ex) when (ex is NvdrsException or IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    // Unavailable profiles leave the driver values unknown.
                }
                reader.Token.ThrowIfCancellationRequested();
                var advice = loadSample ? TuningAdvice.FindLatestResult(gameKey, reader.Token, configKey, !multiple) : null;
                var earlier = advice is { Run.Conditions.ConfigKey: not null }
                    ? TuningAdvice.FindLatestResult(gameKey, reader.Token, configKey, false, advice.Run)
                    : null;
                var risks = ReadMachineRisks(_gamePath);
                return (driver, advice, earlier, risks);
            }, reader.Token);
            if (_closed || _adviceGeneration != generation || _adviceCapture is not null ||
                !string.Equals(AppState.GamePath, _gamePath, StringComparison.OrdinalIgnoreCase)) return;
            _adviceDriver = previous.driver;
            _machineRiskText = previous.risks;
            if (loadSample)
            {
                _adviceRead = true;
                _previousAdvice = previous.earlier;
                _adviceResult = previous.advice;
            }
            RenderAdvice();
        }
        catch (OperationCanceledException) when (reader.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed && generation == _adviceGeneration) StatusText.Text = OperationDiagnostics.Scrub(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_adviceReader, reader))
            {
                _adviceReader = null;
                if (!_closed && generation == _adviceGeneration) AdviceCaptureButton.IsEnabled = !IsBusy;
            }
        }
    }

    private void RenderAdvice()
    {
        var settings = TuningLimitSnapshot.Read(_config, _adviceDriver);
        AdviceGameSettings.Text = Str.T("Str.TuningAdviceGameSettings", settings.GameCap, settings.GameSync);
        AdviceDriverSettings.Text = Str.T("Str.TuningAdviceDriverSettings", settings.DriverCap, settings.DriverSync);
        var val = _game == CompetitiveGame.Valorant;
        var deltaGame = _game == CompetitiveGame.DeltaForce;
        var cs2 = _game == CompetitiveGame.Cs2;
        OverviewResolution.Text = _config is { } current && current.Values.ContainsKey("width") && current.Values.ContainsKey("height")
            ? Str.T("Str.TuneResolution", current.DisplayValue("width"), current.DisplayValue("height"), current.DisplayValue("mode"))
            : Str.T(SourceBox.Items.Count > 1 && SourceBox.SelectedIndex < 0 ? "Str.TunePickSource" : "Str.TuneReadUnknown");
        OverviewScreen.Text = Str.T("Str.TunePrimaryHz", _checks?.RefreshHz is { } hz ? hz + " Hz" : Str.T("Str.TuningUnknown"));
        PriorityTitle.Text = Str.T(val ? "Str.TuneValFirst" : deltaGame ? "Str.TuneDeltaFirst" : cs2 ? "Str.TuneCs2First" : "Str.TuneUeFirst");
        PriorityHint.Text = Str.T(val ? "Str.TuneValFirstHint" : deltaGame ? "Str.TuneDeltaFirstHint" : cs2 ? "Str.TuneCs2FirstHint" : "Str.TuneUeFirstHint");
        PriorityEvidence.Text = val ? _checks?.Cpu?.FrequencySummary ?? Str.T("Str.TuningReading")
            : deltaGame ? Str.T("Str.TunePressureHint", _checks?.PressureHint ?? Str.T("Str.TuningReading"))
            : Str.T("Str.TuneGenericPriorityEvidence", GameTuning.Scene(_gamePath));
        var findings = new List<TuningAdviceFinding>();
        if (settings.PossibleConflict)
            findings.Add(TuningAdvice.CapConflict(settings));
        if (val && _config is { } cfg && !cfg.Values.ContainsKey("fps") && cfg.Values.ContainsKey("always"))
            findings.Add(new(TuningAdviceKind.Limit, Str.T("Str.TuneUnclearLimit"),
                Str.T("Str.TuneUnclearEvidence", cfg.DisplayValue("always")), Str.T("Str.TuneMatchHint")));
        if (settings.SyncConflict)
            findings.Add(new(TuningAdviceKind.Limit, Str.T("Str.TuneSyncConflict"), Str.T("Str.TuneSyncEvidence"), Str.T("Str.TuneSyncAdvice")));
        if (_adviceResult is { } result)
        {
            var run = result.Run;
            AdviceSampleSummary.Text = Str.T("Str.TuningAdviceSample", run.StartedAt.ToLocalTime(),
                run.AvgFps, run.P1Low, run.P99Ms, run.Stutters);
            AdviceSampleSummary.Visibility = result.RenderedFps is null && result.DisplayedFps > 0 || run.Frames < 100
                ? Visibility.Collapsed : Visibility.Visible;
            var split = result.RenderedFps is { } rendered && result.DisplayedFps is { } displayed
                ? Str.T("Str.TuningAdviceFrameSplit", rendered, displayed)
                : result.DisplayedFps is > 0 ? Str.T("Str.TuneDisplayOnly", result.DisplayedFps) : null;
            AdviceFrameSplit.Visibility = split is null ? Visibility.Collapsed : Visibility.Visible;
            AdviceFrameSplit.Text = split;
            AdviceEvidence.Text = result.EvidenceNote ?? (result.Findings.Count == 0
                ? Str.T("Str.TuningAdviceNoFindings") : Str.T("Str.TuningAdviceMeasured"));
            findings.AddRange(result.Findings);
            var delta = GameBenchmark.Compare(_previousAdvice, result, out var note);
            _lastBenchmarkDelta = delta;
            AdviceDifference.Text = delta is null ? note :
                Str.T("Str.TuneDelta", delta.Average, delta.Low, delta.P99, delta.Stutters);
            AdviceDifference.Visibility = AdviceSampleSummary.Visibility;
            ExportProofButton.Visibility = delta is not null && AdviceSampleSummary.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            _lastBenchmarkDelta = null;
            ExportProofButton.Visibility = Visibility.Collapsed;
            AdviceDifference.Visibility = AdviceSampleSummary.Visibility = AdviceFrameSplit.Visibility = Visibility.Collapsed;
            AdviceEvidence.Text = Str.T("Str.TuningAdviceNoSample");
        }
        OverviewSample.Text = AdviceSampleSummary.Visibility == Visibility.Visible
            ? AdviceSampleSummary.Text : AdviceFrameSplit.Visibility == Visibility.Visible
                ? AdviceFrameSplit.Text : AdviceEvidence.Text;
        AdviceFindings.ItemsSource = findings;
        if (MachineRiskSection is not null && MachineRiskSummary is not null)
        {
            var hasRisks = !string.IsNullOrWhiteSpace(_machineRiskText);
            MachineRiskSection.Visibility = hasRisks ? Visibility.Visible : Visibility.Collapsed;
            MachineRiskSummary.Text = _machineRiskText ?? "";
        }
    }

    private static string? ReadMachineRisks(string? gamePath)
    {
        try
        {
            var attention = Core.BottleneckDiagnostics.BuildChecks(gamePath)
                .Where(c => string.Equals(c.Status, "attention", StringComparison.OrdinalIgnoreCase))
                .Select(c => $"{c.Name}: {c.Message}")
                .Take(4)
                .ToArray();
            return attention.Length == 0 ? null : string.Join("\n", attention);
        }
        catch { return null; }
    }

    private async void ExportProof_Click(object sender, RoutedEventArgs e)
    {
        if (_previousAdvice is null || _adviceResult is null || _lastBenchmarkDelta is null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Str.T("Str.ProofExportDialogTitle"),
            Filter = Str.T("Str.ProofExportFilter"),
            FilterIndex = 1,
            FileName = Str.T("Str.ProofExportFileName", DateTime.Now),
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        var prev = _previousAdvice;
        var curr = _adviceResult;
        var delta = _lastBenchmarkDelta;
        if (prev is null || curr is null || delta is null) return;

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

        ExportProofButton.IsEnabled = false;
        try
        {
            var gamePath = _gamePath;
            var data = await Task.Run(() => ComparisonProofCard.FromBenchmarkPair(prev, curr, delta, gamePath)).ConfigureAwait(true);
            ComparisonProofCard.Export(data, dlg.FileName, includeJson: includeJson, darkTheme: ThemeManager.IsDarkResolved);
            StatusText.Text = Str.T(includeJson ? "Str.ProofExportDone" : "Str.ProofExportDonePngOnly", Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex)
        {
            StatusText.Text = PrivacyScrub.Sanitize(ex.Message);
        }
        finally
        {
            ExportProofButton.IsEnabled = true;
        }
    }

    private async void AdviceCapture_Click(object sender, RoutedEventArgs e)
    {
        if (!HasAdvice || !CanAct() || _adviceCapture is not null)
            return;
        if (SourceBox.Items.Count > 0 && _config is null)
        {
            if (SourceBox.SelectedIndex < 0) ConfigStatus.Text = Str.T("Str.TuningSelectAccount");
            StatusText.Text = "";
            ConfigTab.IsChecked = true;
            SourceBox.Focus();
            return;
        }
        using var capture = new CancellationTokenSource();
        _adviceReader?.Cancel();
        _adviceCapture = capture;
        _adviceRead = true;
        ++_adviceGeneration;
        SetAdviceCaptureState(true);
        StatusText.Text = Str.T("Str.TuningAdviceCaptureWait");
        try
        {
            var gameKey = SessionConditionRules.CaptureGame(_gamePath, null).GameKey!;
            var generation = FrameGenerationBox.SelectedIndex switch
            {
                1 => ComparisonFrameGeneration.Off, 2 => ComparisonFrameGeneration.On, _ => ComparisonFrameGeneration.Unknown
            };
            var request = GameBenchmark.Request(_gamePath, _game, _config, RouteConfirmed.IsChecked == true, generation);
            var run = await Task.Run(() => Capture(request, capture.Token), capture.Token);
            if (_closed || capture.IsCancellationRequested) return;
            if (run.Error is { } error && !run.IsDisplayOnly)
            {
                StatusText.Text = PrivacyScrub.Sanitize(error);
                return;
            }

            var measured = await Task.Run(() => TuningAdvice.FromCapture(run, gameKey, capture.Token), capture.Token);
            if (_closed || capture.IsCancellationRequested) return;
            if (_adviceResult is { EvidenceNote: null }) _previousAdvice = _adviceResult;
            _adviceResult = measured;
            RenderAdvice();
            StatusText.Text = run.IsDisplayOnly ? "" : Str.T("Str.TuningAdviceCaptureDone");
        }
        catch (OperationCanceledException) when (capture.IsCancellationRequested)
        {
            StatusText.Text = Str.T("Str.TuningAdviceCaptureStopped");
        }
        catch (Exception ex)
        {
            StatusText.Text = PrivacyScrub.Sanitize(ex.Message);
        }
        finally
        {
            _adviceCapture = null;
            SetAdviceCaptureState(false);
        }
    }

    private void SetAdviceCaptureState(bool sampling)
    {
        UpdateBusy();
        FrameGenerationBox.IsEnabled = RouteConfirmed.IsEnabled = AdviceCaptureButton.IsEnabled = !sampling;
        PrepareRecordButton.IsEnabled = !sampling && _config is not null;
        AdviceStopButton.Visibility = sampling ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AdviceStop_Click(object sender, RoutedEventArgs e) => _adviceCapture?.Cancel();

    private void AdviceDriver_Click(object sender, RoutedEventArgs e)
    {
        if (_adviceCapture is null) DriverTab.IsChecked = true;
    }
}
