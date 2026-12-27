using System.Windows;
using System.Windows.Input;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class TriageCardWindow : Window
{
    private readonly Func<TriageCardInput> _capture;
    internal Action<string> CopyText { get; set; } = Clipboard.SetText;

    public TriageCardWindow() : this(TriageCardBuilder.CaptureCurrentState) { }

    internal TriageCardWindow(Func<TriageCardInput> capture)
    {
        _capture = capture;
        InitializeComponent();
        Loaded += (_, _) => _ = RefreshAsync();
    }

    private void Header_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    internal async Task RefreshAsync()
    {
        RefreshButton.IsEnabled = CopyButton.IsEnabled = false;
        StatusText.Text = Str.T("Str.TriageBuilding");
        try
        {
            var text = await Task.Run(() => TriageCardBuilder.Build(_capture()));
            CardPreviewBox.Text = text;
            var lines = text.Split('\n').Length;
            PreviewMetaText.Text = Str.T("Str.TriagePreviewMeta", lines, text.Length);
            StatusText.Text = Str.T("Str.TriageReadyHint");
            CopyButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            CardPreviewBox.Text = "";
            StatusText.Text = PrivacyScrub.Sanitize(ex.Message);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var text = CardPreviewBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            CopyText(text);
            StatusText.Text = Str.T("Str.TriageCopied");
        }
        catch (Exception ex)
        {
            StatusText.Text = PrivacyScrub.Sanitize(ex.Message);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
