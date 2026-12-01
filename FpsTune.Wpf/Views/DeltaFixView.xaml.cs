using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class DeltaFixView : UserControl
{
    private string? _gameExe;
    private DeltaFrameScan? _scan;
    private bool _busy;
    private bool _scanQueued;

    public DeltaFixView()
    {
        InitializeComponent();
        UpdateButtons();
    }

    internal void Reload(string? gameExe)
    {
        var changed = !string.Equals(_gameExe, gameExe, StringComparison.OrdinalIgnoreCase);
        _gameExe = gameExe;
        if (changed)
        {
            _scan = null;
            ResultText.Text = "";
            ScanText.Text = Str.T("Str.DeltaFixScanning");
            PsoStatusText.Text = LegacyStatusText.Text = "";
            SetStep(StepPill1, StepState1, false);
            SetStep(StepPill2, StepState2, false);
            SetStep(StepPill3, StepState3, false);
        }
        if (_busy) _scanQueued |= changed;
        else _ = RunAsync();
    }

    private async Task RunAsync(Func<string?, IReadOnlyList<DeltaFixStep>>? change = null)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            do
            {
                _scanQueued = false;
                var gameExe = _gameExe;
                if (change is null) ScanText.Text = Str.T("Str.DeltaFixScanning");
                try
                {
                    var (steps, scan) = await Task.Run(() =>
                    {
                        var results = change?.Invoke(gameExe);
                        return (results, DeltaFrameFixService.Scan(gameExe));
                    });
                    if (!_scanQueued)
                    {
                        if (steps is not null) ResultText.Text = Format(steps);
                        ShowScan(scan);
                    }
                }
                catch (Exception ex)
                {
                    if (!_scanQueued)
                    {
                        ShowScan(new(false, null, 0, 0, 0, null, null, PrivacyScrub.Sanitize(ex.Message)));
                    }
                }
                change = null;
            } while (_scanQueued);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void ShowScan(DeltaFrameScan scan)
    {
        _scan = scan;
        ScanText.Text = scan.Error ?? Str.T("Str.DeltaFixScan",
            scan.GameDir ?? "—",
            FormatMiB(scan.PsoCacheBytes), FormatMiB(scan.SavedBytes), FormatMiB(scan.DxCacheBytes));
        if (scan.GameRunning) ScanText.Text += "\n" + Str.T("Str.DeltaFixCloseGame");
        if (scan.DxError is { } error) ScanText.Text += "\n" + Str.T("Str.DeltaFixDxUnavailable", error);
        SetStep(StepPill1, StepState1, scan.GameFound);
        SetStep(StepPill2, StepState2, scan.PsoBackup is not null);
        SetStep(StepPill3, StepState3, scan.SavedBackup is not null || scan.DxBackup is not null);
        PsoStatusText.Text = string.Join("\n", BackupLines(scan.PsoBackup, scan.PreviousPsoBackup));
        LegacyStatusText.Text = string.Join("\n", BackupLines(scan.SavedBackup, scan.PreviousSavedBackup)
            .Concat(BackupLines(scan.DxBackup, null)));
    }

    private static IEnumerable<string> BackupLines(string? selected, string? previous)
    {
        if (selected is not null && selected != previous)
            yield return Str.T("Str.DeltaFixBackupAt", selected);
        if (previous is not null)
            yield return Str.T("Str.DeltaFixPreviousBackupAt", previous);
    }

    private void UpdateButtons()
    {
        var ready = !_busy && _scan is { GameFound: true, GameRunning: false };
        RescanButton.IsEnabled = !_busy;
        PsoFixButton.IsEnabled = ready;
        LegacyFixButton.IsEnabled = ready && _scan!.DxError is null;
        PsoRestoreButton.IsEnabled = ready && _scan!.PsoBackup is not null;
        LegacyRestoreButton.IsEnabled = ready && (_scan!.SavedBackup is not null || _scan.DxBackup is not null);
    }

    private static void SetStep(Border pill, TextBlock state, bool done)
    {
        pill.SetResourceReference(Control.BorderBrushProperty, done ? "AccentBrush" : "BorderBrush");
        state.Text = Str.T(done ? "Str.DeltaFixStateDone" : "Str.DeltaFixStatePending");
        state.SetResourceReference(TextBlock.ForegroundProperty, done ? "AccentBrush" : "TextMutedBrush");
    }

    private static string FormatMiB(long bytes) => $"{bytes / (1024d * 1024):F1} MiB";

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private async void PsoFix_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("Str.DeltaFixPsoConfirm", "Str.DeltaFixPsoAction",
            gameExe => [DeltaFrameFixService.FixPsoCache(gameExe)]);

    private async void LegacyFix_Click(object sender, RoutedEventArgs e)
        => await ConfirmAndRunAsync("Str.DeltaFixLegacyConfirm", "Str.DeltaFixLegacyAction", DeltaFrameFixService.FixLegacy);

    private async void PsoRestore_Click(object sender, RoutedEventArgs e) => await ConfirmRestoreAsync(psoOnly: true);

    private async void LegacyRestore_Click(object sender, RoutedEventArgs e) => await ConfirmRestoreAsync(psoOnly: false);

    private async Task ConfirmRestoreAsync(bool psoOnly)
    {
        if (_busy || _scan is not { GameFound: true, GameRunning: false } scan) return;
        DeltaRestoreTarget?[] choices = psoOnly ? [scan.PsoRestore] : [scan.SavedRestore, scan.DxRestore];
        var targets = choices.OfType<DeltaRestoreTarget>().ToArray();
        if (targets.Length == 0) return;

        var intro = Str.T(psoOnly ? "Str.DeltaFixRestoreConfirm" : "Str.DeltaFixLegacyRestoreConfirm", scan.GameDir);
        var details = targets.Select(target => Str.T(
            target.HasCurrent ? "Str.DeltaFixRestoreWillKeep" : "Str.DeltaFixRestoreWillMove", target.Backup, target.Directory));
        var button = Str.T(targets.Any(target => target.HasCurrent) ? "Str.DeltaFixKeepAndRestore" : "Str.DeltaFixRestoreStep");
        if (!DialogService.Confirm(Str.T("Str.DeltaFixTitle"), intro + "\n\n" + string.Join("\n\n", details), confirmText: button)
            || !ReferenceEquals(scan, _scan)) return;

        if (psoOnly)
            await RunAsync(gameExe => [DeltaFrameFixService.RestorePsoCache(gameExe, scan.PsoRestore!)]);
        else
            await RunAsync(gameExe => DeltaFrameFixService.RestoreLegacy(gameExe, scan.SavedRestore, scan.DxRestore));
    }

    private async Task ConfirmAndRunAsync(string promptKey, string buttonKey, Func<string?, IReadOnlyList<DeltaFixStep>> change)
    {
        if (_busy || _scan is not { GameFound: true, GameRunning: false } scan) return;
        if (DialogService.Confirm(Str.T("Str.DeltaFixTitle"), Str.T(promptKey, scan.GameDir), confirmText: Str.T(buttonKey))
            && ReferenceEquals(scan, _scan))
            await RunAsync(change);
    }

    private static string Format(IEnumerable<DeltaFixStep> steps)
        => string.Join("\n", steps.Select(s => Str.T("Str.DeltaFixStepResult",
            s.Name, Str.T(s.Succeeded ? "Str.PrepareStepDone" : "Str.PrepareStepAttention"), s.Detail)));
}
