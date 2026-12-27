using System.Windows;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class ConsoleView
{
    private string _readiness = "";
    private bool _openGuardSettings;

    private void UpdateGuard()
    {
        var guard = App.Guard;
        var state = guard?.Status ?? new();
        var path = AppState.GamePath;
        var observed = guard?.LastFrame?.ForDisplay(path);
        var settings = SettingsService.Current;
        var enabled = GameSessionAutomationService.Enabled(settings) || settings.GameTimerBoostEnabled
            || settings.FilterWatcherEnabled || settings.FullscreenPresetEnabled || settings.AutoProfileEnabled || settings.AutoRecordEnabled;
        var selected = GameSessionAutomationService.Enabled(settings) || settings.GameTimerBoostEnabled
            || settings.FilterWatcherEnabled || settings.FullscreenPresetEnabled
            || settings.AutoProfileEnabled && settings.AutoProfileBindings.Any(b =>
                b is { Enabled: true } && string.Equals(b.ExePath, path, StringComparison.OrdinalIgnoreCase))
            || settings.AutoRecordEnabled && settings.AutoRecordGames.Contains(path, StringComparer.OrdinalIgnoreCase);
        var here = observed is { Reliable: true, Run: not null };
        var recording = path is not null && string.Equals(path, state.RecordingPath, StringComparison.OrdinalIgnoreCase);
        var details = new List<string> { _readiness };
        if (state.ScreenActive) details.Add(Str.T("Str.GuardScreen"));
        if (state.Refresh) details.Add(Str.T("Str.GuardRefresh"));
        if (state.Background > 0) details.Add(Str.T("Str.GuardBackground", state.Background));
        if (state.Eco > 0) details.Add(Str.T("Str.GuardEco", state.Eco));
        if (state.Limited) details.Add(Str.T("Str.GuardUnsupported"));

        var summary = state.Pending ? Str.T("Str.GuardPending")
            : state.Paused ? Str.T("Str.GuardPaused")
            : !enabled ? Str.T("Str.GuardOff")
            : !selected ? Str.T("Str.GuardOther")
            : recording ? Str.T("Str.GuardRecording")
            : observed is { Reliable: false } ? Str.T("Str.GuardUnknown")
            : here && state.Background > 0 ? Str.T("Str.GuardBackground", state.Background)
            : here ? Str.T("Str.GuardRunning")
            : (settings.AutoAffinityIsolateEnabled || settings.AutoEcoQosEnabled) && settings.MemoryBackgroundApps.Count == 0
                ? Str.T("Str.GuardNoApps") : Str.T("Str.GuardStandby");
        GameReadyText.Text = _preparing ? Str.T("Str.PrepareRunning")
            : _locating || _refreshing ? Str.T("Str.LocatingAndDetecting")
            : Str.T("Str.GuardTitle", summary);
        GameReadyText.ToolTip = string.Join(Environment.NewLine, details);
        _openGuardSettings = guard is null || !enabled && !state.Paused && !state.Pending;
        GuardAction.Content = Str.T(_openGuardSettings ? "Str.NavSettings" : !state.Paused ? "Str.GuardPause"
            : state.Pending ? "Str.GuardRetry" : "Str.GuardResume");
        GuardAction.ToolTip = _openGuardSettings ? Str.T("Str.SettingsGame") : Str.T("Str.GuardDetails");
        GuardAction.IsEnabled = !_preparing;

        var active = !state.Paused && !state.Pending && (here || recording);
        GameStatusLed.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "ConsoleAccentBrush" : "ConsolePanelBrush");
        GameStatusLed.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, active ? "ConsoleAccentBrush" : "ConsoleMutedBrush");
    }

    private void GuardAction_Click(object sender, RoutedEventArgs e)
    {
        if (_openGuardSettings)
        {
            if (Window.GetWindow(this) is not MainWindow main) return;
            main.NavigateTo("settings");
            if (main.PageHost.Content is SettingsView settings)
            {
                settings.SelectSection("game");
                _ = settings.Dispatcher.InvokeAsync(() => settings.AutoPreparationCheck.BringIntoView());
            }
            return;
        }
        if (App.Guard is not { } guard) return;
        GuardAction.IsEnabled = false;
        if (guard.Status is { Paused: true, Pending: true }) guard.RequestUpdate();
        else guard.TogglePause();
    }
}
