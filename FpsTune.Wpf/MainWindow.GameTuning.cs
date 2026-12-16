using System.Windows;
using System.Windows.Threading;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;

namespace FpsTune.Wpf;

public partial class MainWindow
{
    private string? _tuningReturnRoute, _returnGame;
    private bool TuningBusy()
    {
        if (PageHost.Content is not GameTuningWorkspace { IsBusy: true } workspace) return false;
        workspace.ShowBusy();
        SyncNavigationState("tuning");
        return true;
    }

    internal void OpenGameTuning(string path) => OpenTuningSection(null, path);

    internal void OpenTuningSection(string? section, string? requested = null, bool resume = false)
    {
        if (TuningBusy()) return;
        _tuningReturnRoute = null;
        var page = (GameTuningWorkspace)GetPage("tuning");
        page.Open(section, requested, resume);
        SwitchPage("tuning", page);
        if (GameContextService.IsBusy || App.SessionService.IsRunning || App.SessionService.IsStopping)
            page.ShowBusy();
    }

    private void TuningReturn_Click(object sender, RoutedEventArgs e) => OpenTuningSection(null, _returnGame, true);

    internal void FromTuning(string path, string route, string? target = null, SessionConditions? conditions = null)
    {
        if (TuningBusy() || PageHost.Content is not GameTuningWorkspace ||
            !string.Equals(path, AppState.GamePath, StringComparison.OrdinalIgnoreCase)) return;
        var plan = ((GameTuningWorkspace)PageHost.Content).Current?.CheckedPlan;
        _returnGame = path;
        _tuningReturnRoute = route;
        NavigateTo(route);
        if (_currentRoute != route) return;
        var page = GetPage(route);
        if (page is SessionView session && conditions is not null)
        {
            session.LoadGameConditions(path, conditions);
            return;
        }
        Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(PageHost.Content, page) ||
                !string.Equals(path, AppState.GamePath, StringComparison.OrdinalIgnoreCase)) return;
            switch (page)
            {
                case FilterView filter:
                    filter.OpenTuningFilter(GameTuning.Identify(path) == CompetitiveGame.Valorant, target == "restore");
                    break;
                case MaintenanceView maintenance:
                    maintenance.OpenTuningAudio(target == "restore");
                    break;
                case OptimizeView optimize when target is not null:
                    optimize.SelectForReview([target]);
                    break;
                case BackupLogView backup when target is not null:
                    backup.RevealTuningRecord(target, path, plan);
                    break;
                case DisplayQualityView:
                    SelectTaggedTab(page, "dlss");
                    break;
                case ConsoleView console:
                    _ = console.ConfigurePreparationAsync();
                    break;
            }
        }, DispatcherPriority.Loaded);
    }
}
