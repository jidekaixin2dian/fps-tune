using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class DeltaFixView : UserControl
{
    private string? _gameExe;
    private DeltaFrameScan? _scan;
    private bool _busy;
    private int _generation;
    internal bool IsChanging { get; private set; }
    internal event Action? BusyChanged;

    public DeltaFixView()
    {
        InitializeComponent();
        UpdateButtons();
        Unloaded += (_, _) => { if (!IsChanging) { ++_generation; _busy = false; _scan = null; } };
    }

    internal void Reload(string? gameExe)
    {
        if (IsChanging) return;
        _gameExe = gameExe;
        _scan = null;
        GameBackupText.Text = ResultText.Text = SharedStatusText.Text = "";
        _ = RunAsync();
    }

    private async Task RunAsync(SharedCachePlan? plan = null, bool restore = false)
    {
        if (IsChanging) return;
        var generation = ++_generation;
        var game = _gameExe;
        _busy = true;
        IsChanging = plan is not null;
        BusyChanged?.Invoke();
        UpdateButtons();
        ScanText.Text = Str.T("Str.DeltaFixScanning");
        try
        {
            var (step, scan) = await Task.Run(() =>
            {
                var result = plan is null ? null : DeltaFrameFixService.ChangeSharedCache(game, plan, restore);
                return (result, DeltaFrameFixService.Scan(game));
            });
            if (generation != _generation) return;
            if (step is not null)
                ResultText.Text = Str.T("Str.DeltaFixStepResult", step.Name,
                    Str.T(step.Succeeded ? "Str.PrepareStepDone" : "Str.PrepareStepAttention"), step.Detail);
            _scan = scan;
            ScanText.Text = scan.Error ?? scan.GameDir + "\n" +
                Str.T("Str.TuneCacheData", FormatMiB(scan.PsoCacheBytes), FormatMiB(scan.SavedBytes));
            if (scan.GameRunning) ScanText.Text += "\n" + Str.T("Str.DeltaFixCloseGame");
            var old = new[] { scan.PsoBackup, scan.PreviousPsoBackup, scan.SavedBackup, scan.PreviousSavedBackup }
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            GameBackupText.Text = !scan.GameFound ? "" : old.Length == 0 ? Str.T("Str.TuneCacheNoOld")
                : Str.T("Str.TuneGameReadOnly") + "\n" + string.Join("\n", old);
            SharedStatusText.Text = scan.DxError is { } error ? Str.T("Str.DeltaFixDxUnavailable", error)
                : (scan.CachePlan?.Live is null ? Str.T("Str.TuneCacheDxMissing") : Str.T("Str.TuneCacheDxState", FormatMiB(scan.DxCacheBytes)))
                    + "\n" + (scan.DxBackup is null ? Str.T("Str.TuneCacheNoBackup") : Str.T("Str.DeltaFixBackupAt", scan.DxBackup));
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            _scan = null;
            ScanText.Text = OperationDiagnostics.Scrub(ex.Message);
        }
        finally
        {
            if (generation == _generation)
            {
                _busy = IsChanging = false;
                BusyChanged?.Invoke();
                UpdateButtons();
            }
        }
    }

    private bool MatchesCurrentGame => !string.IsNullOrEmpty(_gameExe) &&
        string.Equals(_gameExe, AppState.GamePath, StringComparison.OrdinalIgnoreCase);

    private void UpdateButtons()
    {
        var ready = MatchesCurrentGame && !_busy && _scan is { GameFound: true, GameRunning: false };
        RescanButton.IsEnabled = !_busy;
        SharedFixButton.IsEnabled = ready && _scan?.CachePlan?.Live is not null;
        SharedRestoreButton.IsEnabled = ready && _scan?.CachePlan?.Restore is not null;
    }

    private static string FormatMiB(long bytes) => $"{bytes / (1024d * 1024):F1} MiB";
    private async void Rescan_Click(object sender, RoutedEventArgs e) { if (!_busy) await RunAsync(); }
    private async void SharedFix_Click(object sender, RoutedEventArgs e) => await ConfirmAsync(false);
    private async void SharedRestore_Click(object sender, RoutedEventArgs e) => await ConfirmAsync(true);

    private async Task ConfirmAsync(bool restore)
    {
        bool CanChange() => MatchesCurrentGame && !_busy && !GameContextService.IsBusy &&
            !App.SessionService.IsRunning && !App.SessionService.IsStopping;
        if (!CanChange()) { ResultText.Text = Str.T("Str.TuningBusy"); return; }
        if (_scan is not { GameFound: true, GameRunning: false, CachePlan: { } plan } scan ||
            (restore ? plan.Restore is null : plan.Live is null)) return;
        var text = Str.T(restore ? "Str.TuneCacheConfirmUndo" : "Str.TuneCacheConfirm") + "\n\n" +
            (restore ? Str.T(plan.Restore!.HasCurrent ? "Str.DeltaFixRestoreWillKeep" : "Str.DeltaFixRestoreWillMove",
                plan.Restore.Backup, plan.Directory) : plan.Directory);
        if (DialogService.Confirm(Str.T("Str.DeltaFixTitle"), text, danger: true,
            confirmText: Str.T(restore ? "Str.TuneCacheUndo" : "Str.TuneCacheBackup")) && ReferenceEquals(scan, _scan) && CanChange())
            await RunAsync(plan, restore);
    }
}
