using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class StabilityPanel : UserControl
{
    internal Func<MemorySnapshot> ReadMemory { get; set; } = new MemoryCleanupService().Read;
    private StabilityDiagnostics.Snapshot? _snapshot;
    private bool _reading;

    public StabilityPanel()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, _) => { if (IsVisible) await RefreshAsync(); };
    }

    internal async Task RefreshAsync()
    {
        if (_reading) return;
        _reading = true;
        Review.IsEnabled = false;
        ShowHint(Status, Str.T("Str.HealthOpening"));
        try
        {
            var read = ReadMemory;
            Present(await Task.Run(() => StabilityDiagnostics.Read(read)));
        }
        catch (Exception)
        {
            Present(new(null, null, null, (false, Str.T("Str.MemoryCompressionUnavailable")), [], true));
        }
        finally { _reading = false; Review.IsEnabled = true; }
    }

    internal void Present(StabilityDiagnostics.Snapshot snapshot)
    {
        _snapshot = snapshot;
        var memory = snapshot.Memory;
        Available.Text = GiB(memory?.Available);
        Headroom.Text = GiB(memory is { CommitLimit: ulong max, Committed: ulong used } ? max - Math.Min(used, max) : null);
        Compression.Text = snapshot.Compression.Text;
        Review.Content = Str.T(snapshot.Compression.Off ? "Str.HealthRestore" : "Str.HealthReview");
        Policy.Text = Str.T(snapshot.Automatic switch { true => "Str.HealthAuto", false => "Str.HealthManual", null => "Str.HealthAutoUnknown" });
        Files.ItemsSource = snapshot.Files;
        ShowHint(FileHint, snapshot.Files switch
        {
            null => Str.T("Str.HealthNoRead"),
            { Count: 0 } => Str.T("Str.HealthNoPage"),
            _ => null
        });
        ShowHint(Status, memory is null ? Str.T("Str.HealthEventsPartial") : null);
        ShowEvents();
    }

    private static string GiB(ulong? bytes) => bytes is ulong size ? $"{size / 1073741824d:N1} GiB" : "—";

    private void Range_Checked(object sender, RoutedEventArgs e) => ShowEvents();

    private void ShowEvents()
    {
        if (_snapshot is null) return;
        var incidents = StabilityDiagnostics.Recent(_snapshot.Events, DateTime.Now, Day.IsChecked == true ? 1 : 7);
        Events.ItemsSource = incidents;
        ShowHint(EventHint, _snapshot.Incomplete ? Str.T("Str.HealthEventsFailed")
            : incidents.Length == 0 ? Str.T("Str.HealthEventsEmpty") : null);
    }

    private async void Review_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow main) return;
        if (_snapshot?.Compression.Off == true) main.NavigateTo("backup");
        else
        {
            Review.IsEnabled = false;
            try
            {
                if (!AppState.Items.Any(i => i.Id == MemoryCompression.Id)) await main.RefreshDetectionAsync();
                else if (_snapshot is { } snapshot)
                    AppState.Items = AppState.Items.Select(i => i.Id == MemoryCompression.Id
                        ? i with { Optimized = snapshot.Compression.Off, Current = snapshot.Compression.Text } : i).ToList();
                if (!IsVisible) return;
                if (AppState.Items.Any(i => i.Id == MemoryCompression.Id)) main.ReviewOptimizationItems([MemoryCompression.Id]);
                else ShowHint(Status, Str.T("Str.HealthNoDetect"));
            }
            catch (Exception ex) { ShowHint(Status, PrivacyScrub.Sanitize(ex.Message)); }
            finally { Review.IsEnabled = true; }
        }
    }

    private void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        try { MaintenanceService.Open(id); }
        catch (Exception ex) { ShowHint(Status, PrivacyScrub.Sanitize(ex.Message)); }
    }

    private static void ShowHint(TextBlock hint, string? text)
    {
        hint.Text = text ?? "";
        hint.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
