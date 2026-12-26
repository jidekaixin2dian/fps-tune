using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class GameTuningWorkspace : UserControl
{
    private string? _section;
    private bool _selecting;
    internal Func<string, IReadOnlyList<string>>? ConfigurationFiles { get; set; }
    internal GameTuningView? Current => PanelHost.Content as GameTuningView;
    internal bool IsBusy => Current?.IsBusy == true;

    public GameTuningWorkspace() => InitializeComponent();

    internal static bool Supports(string? path, string? section)
    {
        if (!File.Exists(path) || GameTuning.Identify(path) is not { } game) return false;
        var caps = GameTuning.CapabilitiesFor(path, game);
        return section switch
        {
            "cache" => caps.SupportsCacheRepair,
            "delta" => game == CompetitiveGame.DeltaForce,
            "valorant" or "cpu" or "dpc" => caps.SupportsCpuChecks,
            "bench" => caps.SupportsBenchmark,
            _ => true
        };
    }

    internal void Open(string? section, string? requested = null, bool resume = false)
    {
        if (IsBusy) { ShowBusy(); return; }
        _section = section == "pick" ? null : section;
        var path = AppState.GamePath;
        if (section == "pick" || !Supports(path, section) ||
            requested is not null && !string.Equals(path, requested, StringComparison.OrdinalIgnoreCase))
        {
            Choose();
            return;
        }
        Picker.Visibility = Visibility.Collapsed;
        PanelHost.Visibility = Visibility.Visible;
        if (!string.Equals(Current?.GamePath, path, StringComparison.OrdinalIgnoreCase))
        {
            Current?.Deactivate();
            var view = new GameTuningView(path!, ConfigurationFiles?.Invoke(path!));
            view.ChangeTarget += () => { _section = null; Choose(); };
            PanelHost.Content = view;
        }
        if (!resume) Current!.OpenSection(section);
    }

    internal void Synchronize()
    {
        if (!_selecting && !IsBusy) Open(null);
    }

    internal void ShowBusy()
    {
        if (Current is { } view) view.ShowBusy();
        else PickFeedback.Text = Str.T("Str.TuneBusyNotice");
    }

    private void Choose()
    {
        if (IsBusy) { ShowBusy(); return; }
        Current?.Deactivate();
        PanelHost.Content = null;
        PanelHost.Visibility = Visibility.Collapsed;
        Picker.Visibility = Visibility.Visible;
        PickerHint.Text = Str.T(_section switch
        {
            "cache" or "delta" => "Str.TunePickDelta",
            "cpu" or "dpc" or "valorant" => "Str.TunePickVal", _ => "Str.TunePickHint"
        });
        try
        {
            var games = GameContextService.BuildSwitcherItems().Where(x => Supports(x.ExePath, _section)).ToArray();
            GameChoices.ItemsSource = games;
            PickFeedback.Text = games.Length == 0 ? Str.T("Str.TuneEmpty") : "";
        }
        catch (Exception ex) { GameChoices.ItemsSource = null; PickFeedback.Text = OperationDiagnostics.Scrub(ex.Message); }
        Dispatcher.InvokeAsync(() =>
        {
            if (!Picker.IsVisible) return;
            if (!GameChoices.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))) LibraryButton.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        if (_selecting || sender is not Button { Tag: string path }) return;
        _selecting = true;
        try
        {
            if (!Supports(path, _section)) { Choose(); return; }
            if (GameContextService.IsBusy || App.SessionService.IsRunning || App.SessionService.IsStopping ||
                !string.Equals(path, AppState.GamePath, StringComparison.OrdinalIgnoreCase) && !GameContextService.SwitchTo(path))
            {
                ShowBusy();
                return;
            }
            Open(_section, path);
        }
        catch (Exception ex) { PickFeedback.Text = OperationDiagnostics.Scrub(ex.Message); }
        finally { _selecting = false; }
    }

    private void Library_Click(object sender, RoutedEventArgs e) => (Window.GetWindow(this) as MainWindow)?.NavigateTo("games");
}
