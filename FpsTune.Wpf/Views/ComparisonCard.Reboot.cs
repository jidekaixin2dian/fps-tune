using System.Windows;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class ComparisonCard
{
    private RebootComparison? _pending;

    private void ShowHeading(bool restart)
    {
        ComparisonHeading.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, restart
            ? "Str.RebootComparisonTitle" : "Str.ComparisonTitle");
        ComparisonDescription.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, restart
            ? "Str.RebootIntroduction" : "Str.ComparisonIntro");
        StageCooldownText.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, restart
            ? "Str.RebootManual" : "Str.ComparisonStageCooldown");
    }

    internal void LoadPending()
    {
        try
        {
            ShowPending(RebootComparison.Load(), RebootComparison.Boot());
        }
        catch
        {
            _pending = null;
            ShowHeading(true);
            ResetStages();
            RestartPanel.Visibility = RollbackButton.Visibility = ExportProofButton.Visibility =
                ResultPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = Str.T("Str.RebootMarkerInvalid");
        }
    }

    internal void ShowPending(RebootComparison job, Guid current)
    {
        _pending = job;
        _result = null;
        ShowHeading(true);
        RestartPanel.Visibility = Visibility.Visible;
        ResultPanel.Visibility = ExportProofButton.Visibility = RollbackButton.Visibility = Visibility.Collapsed;
        var block = job.ResumeBlock(current);
        HighlightStage(block is null ? ComparisonStage.After : ComparisonStage.Cooldown);
        RestartItem.Text = (string.IsNullOrWhiteSpace(job.GameName) ? "" : PrivacyScrub.Sanitize(job.GameName) + " · ")
            + OptimizationCatalog.Metadata.Single(i => i.Id == job.ItemId).DisplayName;
        var setup = job.Before?.Conditions?.Setup;
        RestartDetails.Text = setup?.IsComplete == true
            ? Str.T("Str.ComparisonSetupSummary", setup.Scene, setup.Quality,
                Str.T(setup.FrameGeneration == ComparisonFrameGeneration.On ? "Str.ComparisonSetupFgOn" : "Str.ComparisonSetupFgOff"))
            : Str.T("Str.ComparisonConditionsIncomplete");
        RestartNotice.Text = Str.T(block ?? "Str.RebootReady");
        StatusText.Text = Str.T("Str.RebootAnchor", job.BackupName);
        ResumePendingButton.Visibility = block is null ? Visibility.Visible : Visibility.Collapsed;
        ResumePendingButton.IsEnabled = RestorePendingButton.IsEnabled = true;
    }

    private static bool HasAdmin()
    {
        if (AdminHelper.IsAdministrator()) return true;
        if (DialogService.Confirm(Str.T("Str.NeedsAdmin"), Str.T("Str.RebootElevate"),
                confirmText: Str.T("Str.RestartAsAdminShort")))
            AdminHelper.RestartAsAdministrator();
        return false;
    }

    private void ResumePending_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _pending is not { } job || !HasAdmin()) return;
        Start(new([job.ItemId], AppState.GamePath), null, resume: job);
    }

    private async void RestorePending_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _pending is not { } job || !HasAdmin()) return;
        _running = true;
        ResumePendingButton.IsEnabled = RestorePendingButton.IsEnabled = false;
        StatusText.Text = Str.T("Str.ComparisonRollingBack");
        try
        {
            var restored = await Task.Run(() => ComparisonPlanner.RollbackPending(job.OperationId));
            if (restored.Ok)
            {
                _pending = null;
                ResetStages();
                RestartPanel.Visibility = Visibility.Collapsed;
                StatusText.Text = Str.T("Str.RebootRestored");
            }
            else
            {
                LoadPending();
                StatusText.Text = Str.T("Str.ComparisonRollbackFailed", PrivacyScrub.Sanitize(restored.Error ?? ""));
            }
        }
        catch (Exception ex)
        {
            LoadPending();
            StatusText.Text = Str.T("Str.ComparisonRollbackFailed", PrivacyScrub.Sanitize(ex.Message));
        }
        finally { _running = false; }
    }
}
