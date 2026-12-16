using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;

namespace FpsTune.Wpf;

public partial class MainWindow
{
    private CommandPaletteView? _commandPalette;
    private IInputElement? _commandPreviousFocus;
    private bool _commandPreviousPageEnabled;
    internal static readonly RoutedCommand QuickAccessCommand = new();
    private void InitializeCommandPalette()
    {
        CommandBindings.Add(new CommandBinding(QuickAccessCommand, (_, _) => OpenCommandPalette()));
        InputBindings.Add(new KeyBinding(QuickAccessCommand, new KeyGesture(Key.K, ModifierKeys.Control)));
        LangService.Changed += RefreshWorkspaceLanguage;
        Closed += (_, _) => LangService.Changed -= RefreshWorkspaceLanguage;
    }
    private void RefreshWorkspaceLanguage()
    {
        AdminStatusText.Text = AdminHelper.IsAdministrator() ? Str.T("Str.AdminMode") : Str.T("Str.NormalUser");
        RefreshSubNavigationLabels();
        if (PageTipKeyFor(_currentRoute) is { } key) PageTipText.Text = Str.T(key);
        if (CommandOverlay.Visibility == Visibility.Visible) _commandPalette?.RefreshLanguage();
    }
    private void CommandSearch_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();
    internal void OpenCommandPalette()
    {
        if (TourOverlay.IsActive || CommandOverlay.Visibility == Visibility.Visible) return;
        if (_commandPalette is null)
        {
            _commandPalette = new CommandPaletteView();
            _commandPalette.CommandChosen += ExecuteWorkspaceCommand;
            _commandPalette.Dismissed += () => CloseCommandPalette(true);
            CommandHost.Content = _commandPalette;
        }
        _commandPreviousFocus = Keyboard.FocusedElement;
        _commandPreviousPageEnabled = PageHost.IsEnabled;
        PageHost.IsEnabled = false;
        CommandOverlay.Visibility = Visibility.Visible;
        _commandPalette.Open();
    }
    private void CloseCommandPalette(bool restoreFocus)
    {
        if (CommandOverlay.Visibility != Visibility.Visible) return;
        CommandOverlay.Visibility = Visibility.Collapsed;
        PageHost.IsEnabled = _commandPreviousPageEnabled;
        if (restoreFocus)
        {
            if (_commandPreviousFocus is UIElement { IsVisible: true, IsEnabled: true } element) element.Focus();
            else CommandSearchButton.Focus();
        }
        _commandPreviousFocus = null;
        ResumeStartupVersionIntro();
    }
    private void CommandBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, CommandOverlay)) CloseCommandPalette(true);
    }
    internal void ExecuteWorkspaceCommand(WorkspaceCommand chosen)
    {
        // Dispatch only an ID from our current catalog; never interpret supplied command text.
        var command = WorkspaceCommands.Build().FirstOrDefault(c => c.Id == chosen.Id);
        if (command is null) return;
        CloseCommandPalette(false);
        if (command.Route == "tuning")
        {
            OpenTuningSection(command.Target);
            return;
        }
        NavigateTo(command.Route);
        if (_currentRoute != command.Route) return;
        var page = GetPage(command.Route);
        if (command.Target is null) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(PageHost.Content, page)) return;
            if (page is OptimizeView optimize) optimize.RevealItem(command.Target);
            else if (page is SettingsView settings) settings.SelectSection(command.Target);
            else if (page is DisplayQualityView) SelectTaggedTab(page, command.Target);
            else if (page is MaintenanceView maintenance)
            {
                if (command.Target is "network" or "ports") maintenance.OpenNetworkTool(command.Target);
                else if (command.Target is "health" or "memory") maintenance.OpenMemoryTool(command.Target);
            }
            else if (page is FilterView colorTarget && command.Target == "color") colorTarget.RevealColor();
        });
    }
    private static bool SelectTaggedTab(DependencyObject parent, string target)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is RadioButton { Tag: string tag } radio && tag == target) { radio.IsChecked = true; return true; }
            if (SelectTaggedTab(child, target)) return true;
        }
        return false;
    }
}
