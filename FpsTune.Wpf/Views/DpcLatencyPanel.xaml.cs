using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class DpcLatencyPanel : UserControl
{
    private CancellationTokenSource? _sampling;
    internal bool IsBusy => _sampling is not null;
    internal Func<bool>? CanStart { get; set; }
    internal Func<int, CancellationToken, Task<DpcLatencyReport>> MeasureLatency { get; set; } =
        (seconds, token) => AdminHelper.IsAdministrator()
            ? DpcLatencyService.MeasureAsync(seconds, token)
            : DpcLatencyService.MeasureElevatedAsync(seconds, token);
    internal event Action? BusyChanged;

    public DpcLatencyPanel()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateAdminState();
        Unloaded += (_, _) => _sampling?.Cancel();
    }

    private void UpdateAdminState()
    {
        var admin = AdminHelper.IsAdministrator();
        DpcAdminText.Text = Str.T(admin ? "Str.DpcAdminReady" : "Str.DpcAdminRequired");
        DpcRunButton.Content = Str.T(admin ? "Str.DpcStart" : "Str.DpcStartElevated");
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || CanStart?.Invoke() == false) return;
        if (!int.TryParse((DpcDurationCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var seconds))
            seconds = DpcLatencyService.DefaultSeconds;
        using var sampling = new CancellationTokenSource();
        _sampling = sampling;
        BusyChanged?.Invoke();
        DpcRunButton.Visibility = Visibility.Collapsed;
        DpcDurationCombo.IsEnabled = false;
        DpcStopButton.IsEnabled = true;
        DpcStopButton.Visibility = Visibility.Visible;
        DpcProgress.Visibility = Visibility.Visible;
        DpcResultPanel.Visibility = Visibility.Collapsed;
        DpcStatusText.Text = Str.T(AdminHelper.IsAdministrator() ? "Str.DpcSampling" : "Str.DpcRequestingAdmin", seconds);
        try
        {
            var report = await MeasureLatency(seconds, sampling.Token);
            sampling.Token.ThrowIfCancellationRequested();
            DisplayReport(report);
        }
        catch (OperationCanceledException) when (sampling.IsCancellationRequested)
        {
            DpcStatusText.Text = Str.T("Str.TuningAdviceCaptureStopped");
        }
        catch (Exception ex) { DpcStatusText.Text = PrivacyScrub.Sanitize(ex.Message); }
        finally
        {
            _sampling = null;
            BusyChanged?.Invoke();
            DpcRunButton.Visibility = Visibility.Visible;
            DpcDurationCombo.IsEnabled = true;
            DpcStopButton.Visibility = Visibility.Collapsed;
            DpcProgress.Visibility = Visibility.Collapsed;
            UpdateAdminState();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        DpcStopButton.IsEnabled = false;
        _sampling?.Cancel();
    }

    internal void DisplayReport(DpcLatencyReport report)
    {
        if (!report.Ok || report.Error is { Length: > 0 })
        {
            DpcStatusText.Text = report.Error ?? Str.T("Str.DpcReadFailed");
            DpcResultPanel.Visibility = Visibility.Collapsed;
            return;
        }
        DpcResultPanel.Visibility = Visibility.Visible;
        DpcStatusText.Text = Str.T("Str.DpcComplete", report.DurationSeconds);
        DpcVerdictText.Text = report.Verdict;
        var accent = report.Severity switch
        {
            "high" => (Brush)FindResource("DangerBrush"),
            "watch" => (Brush)FindResource("WarningBrush"),
            _ => (Brush)FindResource("OkBrush"),
        };
        DpcVerdictText.Foreground = accent;
        DpcVerdictBadge.Background = new SolidColorBrush(Color.FromArgb(36, ((SolidColorBrush)accent).Color.R,
            ((SolidColorBrush)accent).Color.G, ((SolidColorBrush)accent).Color.B));
        DpcMeasuredText.Text = Str.T("Str.DpcMeasuredAt", report.MeasuredAt.ToLocalTime().ToString("HH:mm:ss"),
            report.ProcessorCount, report.DurationSeconds);
        DpcCpuText.Text = report.DpcCpuPercent.ToString("0.00") + "%";
        DpcMaxText.Text = report.DpcMaxMs.ToString("0.00") + " ms";
        IsrCpuText.Text = report.IsrCpuPercent.ToString("0.00") + "%";
        DpcSamplesText.Text = (report.DpcCount + report.IsrCount).ToString("N0");
        DpcDriversList.ItemsSource = report.Drivers;
    }
}
