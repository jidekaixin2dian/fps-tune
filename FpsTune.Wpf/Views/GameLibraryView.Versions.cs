using System.Windows;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class GameLibraryView
{
    private GainBaseline? _versionBaseline;
    private GainEnvironment? _versionSnapshot;
    private CancellationTokenSource? _retesting;
    internal bool Retesting => _retesting is not null;

    private void CancelRetest()
    {
        _retesting?.Cancel();
        _retesting = null;
        _versionBaseline = null;
        _versionSnapshot = null;
    }

    private void ShowVersions(GainBaseline baseline, GameRow row)
    {
        var current = GainEnvironment.Read(row.Profile.ExePath);
        var entry = baseline.Entry;
        RetestButton.Visibility = Visibility.Collapsed;
        if (current.ChangedFrom(baseline.Versions))
        {
            VersionChanges.Text = GainBaseline.DescribeChanges(baseline.Versions, current);
            if (entry is { SampleSeconds: 60, Setup: { IsComplete: true } setup })
            {
                VersionDetail.Text = Str.T("Str.GainRetestReady", setup.Scene, setup.Quality,
                    Str.T(setup.FrameGeneration == ComparisonFrameGeneration.On
                        ? "Str.ComparisonSetupFgOn" : "Str.ComparisonSetupFgOff"));
                _versionBaseline = baseline;
                _versionSnapshot = current;
                RetestButton.Content = Str.T("Str.GainRetest");
                RetestButton.IsEnabled = row.Accessible;
                RetestButton.Visibility = Visibility.Visible;
            }
            else VersionDetail.Text = Str.T("Str.GainRetestMissing");
        }
        else if (entry.LastRetest is { Previous: not null, Current: not null } last &&
                 last.RolledBack == entry.RolledBack && last.Current == baseline.Versions)
        {
            VersionChanges.Text = Str.T("Str.GainRetestPrevious",
                GainBaseline.DescribeChanges(last.Previous, last.Current));
            VersionDetail.Text = (last.Regressed ? Str.T("Str.GainRetestLower") + " · " : "")
                + Str.T("Str.GainRetestResult", last.AvgBefore, last.AvgAfter, last.P1Before, last.P1After);
        }
        else return;
        VersionPanel.Visibility = Visibility.Visible;
    }

    private async void Retest_Click(object sender, RoutedEventArgs e)
    {
        if (_retesting is { } active)
        {
            active.Cancel();
            return;
        }
        if (!CanEdit() || GameList.SelectedItem is not GameRow { Accessible: true } row ||
            _versionBaseline is not { } baseline || _versionSnapshot is not { } current) return;

        using var cancellation = new CancellationTokenSource();
        _retesting = cancellation;
        RetestButton.Content = Str.T("Str.Cancel");
        VersionDetail.Text = Str.T("Str.GainRetestRunning");
        string? error = null;
        try
        {
            error = await Task.Run(() => ComparisonPlanner.RetestVersionAsync(
                row.Profile.ExePath, baseline, current, cancellation.Token), cancellation.Token);
        }
        catch (OperationCanceledException) { error = Str.T("Str.ComparisonCancelled"); }
        catch (Exception ex) { error = PrivacyScrub.Sanitize(ex.Message); }
        finally
        {
            if (ReferenceEquals(_retesting, cancellation))
            {
                _retesting = null;
                RefreshGainArchive(row);
                StatusText.Text = error ?? "";
            }
        }
    }
}
