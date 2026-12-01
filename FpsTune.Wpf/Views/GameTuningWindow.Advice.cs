using System.IO;
using System.Windows;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class GameTuningWindow
{
    private CancellationTokenSource? _adviceCapture;
    private bool _adviceRead;
    private int _adviceGeneration;
    private DisplayQualityService.DrsAdvancedSnapshot? _adviceDriver;
    private TuningAdviceResult? _adviceResult;

    private void RefreshAdviceSettings()
    {
        if (_game == CompetitiveGame.DeltaForce && AdvicePanel is not null)
            RenderAdvice();
    }

    private async Task ReadAdviceAsync()
    {
        if (_game != CompetitiveGame.DeltaForce || _closed || _adviceCapture is not null)
            return;
        var generation = ++_adviceGeneration;
        var loadSample = !_adviceRead;
        var gameKey = SessionConditionRules.CaptureGame(_gamePath, null).GameKey!;
        var previous = await Task.Run(() =>
        {
            DisplayQualityService.DrsAdvancedSnapshot? driver = null;
            try { driver = DisplayQualityService.ReadAdvancedSettings(Path.GetFileName(_gamePath)); }
            catch (Exception ex) when (ex is NvdrsException or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // Non-NVIDIA and unavailable driver profiles have independent unknown values.
            }
            var saved = loadSample ? TuningAdvice.FindLatest(gameKey, CancellationToken.None) : null;
            return (driver, advice: saved is null ? null : TuningAdvice.FromCapture(saved, gameKey, CancellationToken.None));
        });
        if (_closed || _adviceGeneration != generation || _adviceCapture is not null)
            return;
        _adviceDriver = previous.driver;
        if (loadSample)
        {
            _adviceRead = true;
            _adviceResult = previous.advice;
        }
        RenderAdvice();
    }

    private void RenderAdvice()
    {
        var settings = TuningLimitSnapshot.Read(_config, _adviceDriver);
        AdviceGameSettings.Text = Str.T("Str.TuningAdviceGameSettings", settings.GameCap, settings.GameSync);
        AdviceDriverSettings.Text = Str.T("Str.TuningAdviceDriverSettings", settings.DriverCap, settings.DriverSync);
        var findings = new List<TuningAdviceFinding>();
        if (settings.PossibleConflict)
            findings.Add(TuningAdvice.CapConflict(settings));
        if (_adviceResult is { } result)
        {
            var run = result.Run;
            AdviceSampleSummary.Text = Str.T("Str.TuningAdviceSample", run.StartedAt.ToLocalTime(),
                run.AvgFps, run.P1Low, run.P99Ms, run.Stutters);
            AdviceSampleSummary.Visibility = Visibility.Visible;
            var split = result.RenderedFps is { } rendered && result.DisplayedFps is { } displayed
                ? Str.T("Str.TuningAdviceFrameSplit", rendered, displayed) : null;
            AdviceFrameSplit.Visibility = split is null ? Visibility.Collapsed : Visibility.Visible;
            AdviceFrameSplit.Text = split;
            AdviceEvidence.Text = result.EvidenceNote ?? (result.Findings.Count == 0
                ? Str.T("Str.TuningAdviceNoFindings") : Str.T("Str.TuningAdviceMeasured"));
            findings.AddRange(result.Findings);
        }
        else
        {
            AdviceSampleSummary.Visibility = AdviceFrameSplit.Visibility = Visibility.Collapsed;
            AdviceEvidence.Text = Str.T("Str.TuningAdviceNoSample");
        }
        AdviceFindings.ItemsSource = findings;
    }

    private async void AdviceCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_game != CompetitiveGame.DeltaForce || !CanAct() || _adviceCapture is not null)
            return;
        using var capture = new CancellationTokenSource();
        _adviceCapture = capture;
        _adviceRead = true;
        ++_adviceGeneration;
        SetAdviceCaptureState(true);
        StatusText.Text = Str.T("Str.TuningAdviceCaptureWait");
        try
        {
            var gameKey = SessionConditionRules.CaptureGame(_gamePath, null).GameKey!;
            var request = new CaptureRequest(Path.GetFileNameWithoutExtension(_gamePath), GamePath: _gamePath,
                DurationSec: 60, Label: Str.T("Str.TuningAdviceTitle"), IncludeResourceTimeline: true,
                TrackFrameTypes: true, RequireForeground: true);
            var run = await Task.Run(() => CaptureOrchestrator.CaptureAsync(request, capture.Token), capture.Token);
            if (run.Error is { } error)
            {
                StatusText.Text = PrivacyScrub.Sanitize(error);
                return;
            }

            _adviceResult = await Task.Run(() => TuningAdvice.FromCapture(run, gameKey, capture.Token), capture.Token);
            RenderAdvice();
            StatusText.Text = Str.T("Str.TuningAdviceCaptureDone");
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
        AdviceCaptureButton.IsEnabled = ConfigTab.IsEnabled = DriverTab.IsEnabled
            = Cs2Tab.IsEnabled = FrameFixTab.IsEnabled = AdviceDriverButton.IsEnabled = !sampling;
        AdviceStopButton.Visibility = sampling ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AdviceStop_Click(object sender, RoutedEventArgs e) => _adviceCapture?.Cancel();

    private void AdviceDriver_Click(object sender, RoutedEventArgs e)
    {
        if (_adviceCapture is null) DriverTab.IsChecked = true;
    }
}
