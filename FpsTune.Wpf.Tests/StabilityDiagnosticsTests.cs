using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class StabilityDiagnosticsTests
{
    [Fact]
    public void Usage_and_timeline_are_bounded_and_day_range_is_rolling()
    {
        Assert.Equal(0, new StabilityDiagnostics.PagingFile("a", 0, 2, 0).Percent);
        Assert.Equal(25, new StabilityDiagnostics.PagingFile("a", 16, 4, 5).Percent);
        Assert.Equal(100, new StabilityDiagnostics.PagingFile("a", 16, 20, 21).Percent);
        var now = new DateTime(2026, 11, 1, 12, 0, 0);
        var events = Enumerable.Range(-1, 40).Select(i =>
            new StabilityDiagnostics.Incident(now.AddHours(-2 * i), "Display", 4101, "Str.HealthDisplay", null)).Reverse();
        Assert.Equal(13, StabilityDiagnostics.Recent(events, now, 1).Length);
        var recent = StabilityDiagnostics.Recent(events, now, 7);
        Assert.Equal(24, recent.Length);
        Assert.Equal(now, recent.First().Time);
        Assert.Equal(now.AddHours(-46), recent.Last().Time);
    }

    [Fact]
    public void Search_entries_only_navigate_and_do_not_apply()
    {
        var search = new WorkspaceCommands();
        Assert.Contains(search.Search(Str.T("Str.HealthTitle")), c => c.Id == "tools:health" && c.Target == "health");
        Assert.Contains(search.Search(Str.T("Str.ScreenTestName")), c => c.Route == "display" && c.Target == "resolution");
        Assert.Equal("opt", search.Search(MemoryCompression.Id)[0].Route);
        Assert.EndsWith("SystemPropertiesPerformance.exe", MaintenanceService.CreateLaunch("performance", Environment.SystemDirectory).FileName);
    }
}

[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class StabilityUiTests
{
    private static bool Child => Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") == "1";

    [Fact]
    public void Diagnostics_distinguishes_unknown_and_empty_and_only_stages_compression()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(StabilityUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var window = new MainWindow { Width = 1180, Height = 720 };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.NavigateTo("tools");
            window.Show();
            try
            {
                var host = (ContentControl)window.FindName("PageHost");
                var tools = Assert.IsType<MaintenanceView>(host.Content);
                var health = (StabilityPanel)tools.FindName("HealthPanel");
                var button = (Button)health.FindName("Review");
                window.ExecuteWorkspaceCommand(WorkspaceCommands.Build().Single(c => c.Id == "tools:health"));
                DlssFeedbackTests.PumpUntil(() => health.IsVisible && button.IsEnabled && ((TextBlock)health.FindName("Compression")).Text != "—");
                var hint = (TextBlock)health.FindName("FileHint");
                var error = (TextBlock)health.FindName("EventHint");
                var empty = new StabilityDiagnostics.Snapshot(null, null, null, (false, Str.T("Str.CompressionAdmin")), [], true);
                health.Present(empty);
                Assert.Equal(Str.T("Str.HealthNoRead"), hint.Text);
                Assert.Equal(Str.T("Str.HealthEventsFailed"), error.Text);
                health.Present(empty with { Files = [], Incomplete = false });
                Assert.Equal(Str.T("Str.HealthNoPage"), hint.Text);
                Assert.Equal(Str.T("Str.HealthEventsEmpty"), error.Text);
                health.Present(new(new(16UL << 30, 6UL << 30, null, null, 12UL << 30, 32UL << 30), true,
                    [new(@"C:\pagefile.sys", 16384, 336, 382)], (false, Str.T("Str.CompressionOn")),
                    [new(DateTime.Now.AddDays(-2), "Application Error", 1000, "Str.HealthCrash", "Game.exe"),
                     new(DateTime.Now.AddMinutes(-13), "Display", 4101, "Str.HealthDisplay", null)], false));
                foreach (var mode in new[] { "light", "dark" })
                {
                    ThemeManager.SetMode(mode);
                    ReadabilityAndFramesUiTests.Render((FrameworkElement)window.Content, "stability-" + mode);
                }
                ((RadioButton)health.FindName("Day")).IsChecked = true;
                Assert.Single(((ItemsControl)health.FindName("Events")).Items.Cast<object>());
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var optimize = Assert.IsType<OptimizeView>(host.Content);
                Assert.Equal([MemoryCompression.Id], optimize.CaptureReviewPlan().Ids);
                Assert.Equal(Str.T("Str.CompressionOn"), AppState.Items.Single(i => i.Id == MemoryCompression.Id).Current);
                ReadabilityAndFramesUiTests.Render((FrameworkElement)window.Content, "compression-dark");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Library_distinguishes_unreadable_files_and_no_matches_and_can_retry()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(StabilityUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            var game = StateStore.AddGame(Path.Combine(root, "FixtureGame.exe"));
            var file = StateStore.GamesFilePath;
            var saved = File.ReadAllText(file);
            File.WriteAllText(file, "[{}]");
            var window = new MainWindow { Width = 1180, Height = 720 };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.NavigateTo("games"); window.Show();
            try
            {
                var library = Assert.IsType<GameLibraryView>(((ContentControl)window.FindName("PageHost")).Content);
                var retry = (Button)library.FindName("RefreshButton");
                var search = (TextBox)library.FindName("SearchBox");
                var error = (Border)library.FindName("LoadFailure");
                DlssFeedbackTests.PumpUntil(() => error.IsVisible && retry.IsEnabled);
                Assert.False(((Border)library.FindName("EmptyStatePanel")).IsVisible);
                File.WriteAllText(file, saved);
                retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => !error.IsVisible && search.IsEnabled);
                var name = (TextBox)library.FindName("NameBox");
                Assert.Equal(game.Name, name.Text);
                name.Text = "in progress";
                search.Text = "Fixture";
                Assert.Equal("in progress", name.Text);
                search.Text = "no such profile";
                Assert.True(((Border)library.FindName("NoMatchPanel")).IsVisible);
                search.Clear();
                Assert.Equal(game.Name, name.Text);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Audit_confirmation_only_restores_the_selected_item_from_the_displayed_file()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(StabilityUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var enabled = true;
            var value = 1;
            var dialogCount = 0;
            var confirm = false;
            var window = new MainWindow { Width = 1180, Height = 720 };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            AdminHelper.IsAdministratorOverride = () => true;
            MemoryCompression.ReadOverride = () => enabled;
            MemoryCompression.WriteOverride = state => enabled = state;
            RegistryHelper.SnapshotOverride = (_, _, _) => new(true, value, Microsoft.Win32.RegistryValueKind.DWord);
            RegistryHelper.SetOverride = (_, _, _, _, _) => throw new Exception("Unexpected registry write");
            RegistryHelper.DeleteOverride = (_, _, _) => throw new Exception("Unexpected registry delete");
            try
            {
                var file = BackupService.Capture([], null);
                BackupService.AppendCapture(file, "transparency-off", null);
                value = 0;
                BackupService.CompleteCapture(file, new("transparency-off", "", true, true, false, ""));
                BackupService.AppendCapture(file, MemoryCompression.Id, null);
                enabled = false;
                BackupService.CompleteCapture(file, new(MemoryCompression.Id, "", true, true, false, ""));
                DialogService.PrepareWindowForTest = w =>
                {
                    DlssFeedbackTests.PrepareBackgroundWindow(w);
                    w.Loaded += (_, _) => { dialogCount++; w.DialogResult = confirm; };
                };
                window.NavigateTo("backup"); window.Show();
                var page = Assert.IsType<BackupLogView>(((ContentControl)window.FindName("PageHost")).Content);
                var list = (ItemsControl)page.FindName("AuditList");
                DlssFeedbackTests.PumpUntil(() => list.Items.Count == 2);
                window.UpdateLayout();
                var button = ReadabilityAndFramesUiTests.Descendants(list).OfType<Button>()
                    .Single(b => System.Windows.Automation.AutomationProperties.GetHelpText(b) ==
                        OptimizationCatalog.Items.Single(i => i.Id == MemoryCompression.Id).DisplayName);
                ReadabilityAndFramesUiTests.Render((FrameworkElement)window.Content, "audit-restore-one");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(enabled);
                Assert.Equal(1, dialogCount);
                confirm = true;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => page.IsEnabled && list.Items.Count == 1);
                Assert.True(enabled);
                Assert.Equal(2, dialogCount);
                var records = BackupService.ReadRecords(file);
                Assert.True(records.Single(r => r.Id == MemoryCompression.Id).Restored);
                Assert.False(records.Single(r => r.Id == "transparency-off").Restored);
                Assert.Equal(Str.T("Str.CompressionOn"), AppState.Items.Single(i => i.Id == MemoryCompression.Id).Current);
            }
            finally
            {
                window.Close();
                AdminHelper.IsAdministratorOverride = null;
                MemoryCompression.ReadOverride = null;
                MemoryCompression.WriteOverride = null;
                RegistryHelper.SnapshotOverride = null;
                RegistryHelper.SetOverride = null;
                RegistryHelper.DeleteOverride = null;
            }
        });
    }

    [Fact]
    public void Missing_custom_filter_preserves_other_results_and_backup_hint()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(StabilityUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            StateStore.AddGame(Path.Combine(root, "FixtureGame.exe"));
            var window = new MainWindow { Width = 1180, Height = 720 };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.NavigateTo("quick"); window.Show();
            try
            {
                var quick = Assert.IsType<QuickOptimizeView>(((ContentControl)window.FindName("PageHost")).Content);
                var run = (Button)quick.FindName("RunButton");
                DlssFeedbackTests.PumpUntil(() => run.IsEnabled);
                var filters = (ComboBox)quick.FindName("FilterBox");
                filters.SelectedIndex = filters.Items.Add(new GameFilterPreset("removed.icc", "missing", "", "", false));
                quick.ApplyItemsOverride = (_, _) => Task.FromResult(new NativeOptimizationEngine.ApplyReceipt("fixture", "backup.json",
                    [new("game-mode", "Game Mode", true, true, false, "OK")]));
                run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DlssFeedbackTests.PumpUntil(() => run.IsEnabled);
                Assert.True(((Border)quick.FindName("ResultCard")).IsVisible);
                Assert.Equal(2, ((ListBox)quick.FindName("ResultList")).Items.Count);
                Assert.Equal(Str.T("Str.QuickOptSummaryFmt", 1, 1, 0), ((TextBlock)quick.FindName("SummaryText")).Text);
                Assert.Equal(Str.T("Str.QuickOptBackupHint"), ((TextBlock)quick.FindName("RunStatus")).Text);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Quick_view_refreshes_the_library_and_screen_patterns_wrap_without_mode_changes()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(StabilityUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            var window = new MainWindow { Width = 1180, Height = 720 };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.NavigateTo("quick"); window.Show();
            try
            {
                var host = (ContentControl)window.FindName("PageHost");
                var quick = Assert.IsType<QuickOptimizeView>(host.Content);
                var run = (Button)quick.FindName("RunButton");
                DlssFeedbackTests.PumpUntil(() => ((Button)quick.FindName("AddGameShortcutButton")).IsVisible);
                Assert.False(run.IsEnabled);
                window.NavigateTo("settings");
                var game = StateStore.AddGame(Path.Combine(root, "FixtureGame.exe"));
                window.NavigateTo("quick");
                DlssFeedbackTests.PumpUntil(() => run.IsEnabled);
                Assert.Equal(game.Id, Assert.IsType<StateStore.GameProfile>(((ComboBox)quick.FindName("GameBox")).SelectedItem).Id);
                var plans = (ComboBox)quick.FindName("PlanBox");
                var notice = (TextBlock)quick.FindName("FullNotice");
                Assert.False(notice.IsVisible);
                plans.SelectedIndex = plans.Items.Count - 1;
                Assert.True(notice.IsVisible);
                Assert.NotNull(((ComboBox)quick.FindName("FilterBox")).SelectedItem);
                Assert.NotNull(((ComboBox)quick.FindName("ResolutionBox")).SelectedItem);
                var review = OptimizationApplyPlan.FromIds([MemoryCompression.Id], game.ExePath);
                Assert.True(Assert.Single(review.Items) is { RequiresAdmin: true, RequiresReboot: true });
                ReadabilityAndFramesUiTests.Render((FrameworkElement)window.Content, "quick-full");
                var mirrored = new IccDisplayInfo("GDI", 0, 0, 1, "clone", true, Independent: false);
                DisplayTopology.Override = () => [mirrored];
                Assert.Same(mirrored, DisplayTopology.RequireOutput("clone"));
                Assert.Throws<InvalidOperationException>(() => DisplayTopology.Require("clone"));
                Assert.Throws<InvalidOperationException>(() => DisplayTopology.RequireOutput("removed"));
                var test = new ScreenTestWindow();
                try
                {
                    Assert.Same(Brushes.Black, test.Background);
                    test.Step(-1);
                    Assert.Equal(6, test.Index);
                    Assert.Equal(TileMode.Tile, Assert.IsType<DrawingBrush>(test.Background).TileMode);
                    test.Step(-1);
                    Assert.Equal(TileMode.None, Assert.IsType<DrawingBrush>(test.Background).TileMode);
                    test.Step(1); test.Step(1);
                    Assert.Equal(0, test.Index);
                }
                finally { test.Close(); }
            }
            finally { window.Close(); }
        });
    }
}
