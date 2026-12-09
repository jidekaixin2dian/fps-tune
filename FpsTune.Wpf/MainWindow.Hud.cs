using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf;

public partial class MainWindow
{
    private PerformanceHudService _hudController = App.Hud;
    internal PerformanceHudService HudController
    {
        get => _hudController;
        set
        {
            if (ReferenceEquals(_hudController, value)) return;
            _hudController.VisibilityChanged -= OnHudVisibilityChanged;
            _hudController = value;
            _hudController.VisibilityChanged += OnHudVisibilityChanged;
            UpdateHudEntryHighlight();
        }
    }
    private bool _loadingHudAppearance;
    private void HookHudController()
    {
        _hudController.VisibilityChanged += OnHudVisibilityChanged;
        UpdateHudEntryHighlight();
    }
    private void UnhookHudController() => _hudController.VisibilityChanged -= OnHudVisibilityChanged;
    private void OnHudVisibilityChanged()
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(UpdateHudEntryHighlight); return; }
        UpdateHudEntryHighlight();
    }
    private void HudEntry_Click(object sender, RoutedEventArgs e)
    {
        if (HudOptionsPanel.Visibility == Visibility.Visible) { HudOptionsPanel.Visibility = Visibility.Collapsed; return; }
        _loadingHudAppearance = true;
        var appearance = HudController.Appearance;
        HudStripOption.IsChecked = appearance.Layout == "strip"; HudCardOption.IsChecked = appearance.Layout == "card";
        HudCompactOption.IsChecked = appearance.Layout == "compact";
        HudTransparencySlider.Value = appearance.Transparency;
        HudLeftOption.IsChecked = appearance.Position == "top-left"; HudCenterOption.IsChecked = appearance.Position == "top-center";
        HudRightOption.IsChecked = appearance.Position == "top-right";
        _loadingHudAppearance = false;
        HudOptionsStatus.Text = ""; UpdateHudPreview(); HudController.Restore();
        if (HudAdminBanner is not null)
            HudAdminBanner.Visibility = AdminHelper.IsAdministrator() ? Visibility.Collapsed : Visibility.Visible;
        HudOptionsPanel.Visibility = Visibility.Visible;
        UpdateHudEntryHighlight();
    }
    private void HudOptionsDismiss_Click(object sender, RoutedEventArgs e) => HudOptionsPanel.Visibility = Visibility.Collapsed;
    private void HudRestore_Click(object sender, RoutedEventArgs e) { HudController.Restore(); UpdateHudEntryHighlight(); }
    private void HudClose_Click(object sender, RoutedEventArgs e) { HudController.Close(); UpdateHudEntryHighlight(); }
    private void HudElevate_Click(object sender, RoutedEventArgs e) => AdminHelper.RestartAsAdministrator();
    internal void UpdateHudEntryHighlight()
    {
        if (HudEntryButton is null) return;
        if (HudController.IsVisible)
        {
            HudEntryButton.SetResourceReference(Control.BackgroundProperty, "ConsoleSelectedBrush");
            HudEntryButton.SetResourceReference(Control.ForegroundProperty, "ConsoleAccentBrush");
        }
        else
        {
            HudEntryButton.ClearValue(Control.BackgroundProperty);
            HudEntryButton.ClearValue(Control.ForegroundProperty);
        }
    }
    private void HudAppearance_Changed(object sender, RoutedEventArgs e) => UpdateHudPreview();
    private void HudTransparency_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateHudPreview();
    private void HudTransparencyPreset_Click(object sender, RoutedEventArgs e)
        => HudTransparencySlider.Value = double.Parse((string)((Button)sender).Tag, CultureInfo.InvariantCulture);
    private void UpdateHudPreview()
    {
        if (_loadingHudAppearance || HudTransparencyLabel is null || HudCenterOption is null || HudOptionsStatus is null) return;
        HudTransparencyLabel.Text = Str.T("Str.HudTransparency", HudTransparencySlider.Value.ToString("F0"));
        System.Windows.Automation.AutomationProperties.SetName(HudTransparencySlider, HudTransparencyLabel.Text);
        HudController.PreviewAppearance(new(HudCompactOption.IsChecked == true ? "compact" : HudCardOption.IsChecked == true ? "card" : "strip", HudTransparencySlider.Value,
            HudLeftOption.IsChecked == true ? "top-left" : HudRightOption.IsChecked == true ? "top-right" : "top-center"));
        HudOptionsStatus.Text = "";
    }
    private void HudGamePreset_Click(object sender, RoutedEventArgs e)
    {
        HudCompactOption.IsChecked = true; HudTransparencySlider.Value = 100; HudRightOption.IsChecked = true;
        HudController.Show();
        HudOptionsStatus.Text = HudController.Window?.SetClickThrough(true) == true ? Str.T("Str.HudGameActive") : Str.T("Str.HudGameUnavailable");
    }
    private void HudAppearanceSave_Click(object sender, RoutedEventArgs e)
    {
        var result = SettingBinder.PersistValue(s => s.HudAppearance, (s, v) => s.HudAppearance = v, HudController.Appearance);
        HudOptionsStatus.Text = result.Message(Str.T("Str.HudAppearanceSaved"));
    }
}
