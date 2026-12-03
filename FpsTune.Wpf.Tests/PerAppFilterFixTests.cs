using System.Windows;
using System.Windows.Controls;
using System.Text.Json;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class PerAppFilterFixTests
{
    private const string DeltaExe = "DeltaForceClient-Win64-Shipping.exe";
    private const string DeltaPath = @"D:\Games\DeltaForce\" + DeltaExe;
    private static FilterAppRule DeltaRule => new(DeltaExe, "generated:Cool", ExePath: DeltaPath,
        MatchKind: FilterAppMatchKind.Path);

    [Fact]
    public void Unreadable_executable_path_falls_back_to_the_normalized_process_name()
    {
        var app = new ForegroundAppInfo("  DELTAFORCECLIENT-WIN64-SHIPPING  ", WindowTitle: "Delta Force");
        var rule = DeltaRule with { TitleContains = "Delta" };
        Assert.Equal(rule, FilterAppRuleMatcher.Match([rule], app));
        Assert.Null(FilterAppRuleMatcher.Match([rule with { Enabled = false }], app));
        Assert.Null(FilterAppRuleMatcher.Match([rule with { TitleContains = "Launcher" }], app));
        Assert.Null(FilterAppRuleMatcher.Match([rule], app with { ProcessName = "launcher.exe" }));
    }

    [Fact]
    public void A_known_path_keeps_same_named_programs_distinct_and_takes_priority_over_a_name_rule()
    {
        var first = DeltaRule;
        var second = first with { ExePath = @"E:\Other\" + DeltaExe, PresetFileName = "generated:Warm" };
        var named = first with { ExePath = "", MatchKind = FilterAppMatchKind.ProcessName };
        var app = new ForegroundAppInfo(DeltaExe);
        Assert.Equal(first, FilterAppRuleMatcher.Match([named, second, first], app with { ExePath = DeltaPath.ToUpperInvariant() }));
        Assert.Equal(second, FilterAppRuleMatcher.Match([first, second], app with { ExePath = second.ExePath }));
        Assert.Null(FilterAppRuleMatcher.Match([first, second], app with { ExePath = @"C:\Launcher\" + DeltaExe }));
        Assert.Null(FilterAppRuleMatcher.Match([first, second], app));
        Assert.Equal(named, FilterAppRuleMatcher.Match([first, named], app));
    }

    [Fact]
    public void Limited_information_handle_reads_the_current_process_image_path()
    {
        var path = Win32PerAppForegroundProbe.ReadImagePath(Environment.ProcessId);
        Assert.NotNull(path);
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal(Environment.ProcessPath, path, ignoreCase: true);
    }

    [Fact]
    public void Watcher_reapplies_an_edited_rule_after_restoring_the_previous_effect()
    {
        var oldRoot = UserDataPaths.RootOverride;
        var root = Path.Combine(Path.GetTempPath(), "fpstune-perapp-edit-" + Guid.NewGuid().ToString("N"));
        var settings = SettingsService.Current;
        var oldEnabled = settings.FilterWatcherEnabled;
        var oldFullscreen = settings.FullscreenPresetEnabled;
        var oldNotify = settings.FilterApplyNotify;
        var oldBackoff = ForegroundFilterWatcher.RetryBackoff;
        var trace = new List<string>();
        var failRestore = false;

        try
        {
            UserDataPaths.RootOverride = root;
            IccAppRuleStore.Invalidate();
            IccAppRuleStore.Save([DeltaRule]);
            settings.FilterWatcherEnabled = true;
            settings.FullscreenPresetEnabled = false;
            settings.FilterApplyNotify = false;
            ForegroundFilterWatcher.RetryBackoff = TimeSpan.Zero;
            ForegroundFilterWatcher.ForegroundProcessOverride = () => new(DeltaExe);
            ForegroundFilterWatcher.DisplayOverride = () => "D1";
            ForegroundFilterWatcher.ApplyOverride = preset => { trace.Add(preset!); return true; };
            ForegroundFilterWatcher.RestoreOverride = () =>
            {
                if (failRestore) throw new InvalidOperationException("temporary restore failure");
                trace.Add("restore");
                return true;
            };

            using var watcher = new ForegroundFilterWatcher();
            watcher.Poll(); watcher.Poll();
            Assert.Equal(new[] { "generated:Cool" }, trace);

            IccAppRuleStore.Save([DeltaRule with { PresetFileName = "generated:Warm", Vibrance = 72 }]);
            failRestore = true;
            watcher.ApplySettings(); watcher.Poll();
            Assert.Equal(new[] { "generated:Cool" }, trace);
            Assert.Equal("generated:Cool", watcher.Status.ActivePreset);

            failRestore = false;
            watcher.Poll(); watcher.Poll(); watcher.Poll();
            Assert.Equal(new[] { "generated:Cool", "restore", "generated:Warm" }, trace);
            Assert.Equal(72, watcher.Status.Vibrance);

            ForegroundFilterWatcher.ForegroundProcessOverride = () => new("explorer.exe");
            watcher.ApplySettings(); watcher.Poll();
            Assert.Null(watcher.Status.ActivePreset);
            Assert.Equal("restore", trace.Last());
        }
        finally
        {
            ForegroundFilterWatcher.ForegroundProcessOverride = null;
            ForegroundFilterWatcher.DisplayOverride = null;
            ForegroundFilterWatcher.ApplyOverride = null;
            ForegroundFilterWatcher.RestoreOverride = null;
            ForegroundFilterWatcher.RetryBackoff = oldBackoff;
            settings.FilterWatcherEnabled = oldEnabled;
            settings.FullscreenPresetEnabled = oldFullscreen;
            settings.FilterApplyNotify = oldNotify;
            UserDataPaths.RootOverride = oldRoot;
            IccAppRuleStore.Invalidate();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void File_only_rule_applies_its_calibration_curve_and_vibrance_only_rule_keeps_other_channels()
    {
        using var display = new MultiDisplayColorTests();
        var oldRoot = UserDataPaths.RootOverride;
        try
        {
            UserDataPaths.RootOverride = display.Root;
            var preset = CalibratedFile();
            var baseline = MultiDisplayColorTests.LinearRamp();
            PerAppFilterExecution.Apply("A", DeltaRule with { PresetFileName = preset.FileName });
            Assert.Equal(ScreenColorService.BuildRamp(new(), baseline, preset.Curves), display.Ramps["A"]);
            Assert.False(baseline.SequenceEqual(display.Ramps["A"]));
            Assert.Equal(30, display.Levels["A"]);
            Assert.NotEqual("a.icm", display.Profiles["A"].Last());
            PerAppFilterExecution.Restore("A");

            ScreenColorService.Apply(new(Brightness: 4), "A");
            var desktopRamp = display.Ramps["A"].ToArray();
            PerAppFilterExecution.Apply("A", DeltaRule with { PresetFileName = "", Vibrance = 72 });
            Assert.Equal(72, display.Levels["A"]);
            Assert.Equal(desktopRamp, display.Ramps["A"]);
            Assert.Equal(new[] { "a.icm" }, display.Profiles["A"]);
            PerAppFilterExecution.Restore("A");
            Assert.Equal(30, display.Levels["A"]);
            Assert.Equal(desktopRamp, display.Ramps["A"]);
            Assert.True(ScreenColorService.GetState("A").Restorable);
        }
        finally { UserDataPaths.RootOverride = oldRoot; }
    }

    [Fact]
    public void File_calibration_keeps_the_icc_association_on_a_screen_that_cannot_write_gamma()
    {
        using var display = new MultiDisplayColorTests();
        var oldRoot = UserDataPaths.RootOverride;
        try
        {
            UserDataPaths.RootOverride = display.Root;
            display.Displays[0] = display.Displays[0] with { AdvancedColorEnabled = true, ColorMode = DisplayColorMode.Hdr };
            var preset = CalibratedFile();
            var outcome = PerAppFilterExecution.Apply("A", DeltaRule with { PresetFileName = preset.FileName });

            Assert.Contains(Str.T("Str.ColorHdr"), outcome);
            Assert.NotEqual("a.icm", display.Profiles["A"].Last());
            Assert.Equal(MultiDisplayColorTests.LinearRamp(), display.Ramps["A"]);
            PerAppFilterExecution.Restore("A");
            Assert.Equal(new[] { "a.icm" }, display.Profiles["A"]);
        }
        finally { UserDataPaths.RootOverride = oldRoot; }
    }

    [Fact]
    public void Partial_write_restores_the_desktop_profile_and_preserves_manual_backup()
    {
        using var display = new MultiDisplayColorTests();
        var oldRoot = UserDataPaths.RootOverride;
        try
        {
            UserDataPaths.RootOverride = display.Root;
            IccFilterService.Apply(IccFilterPreset.Vivid, "A");
            DigitalVibranceService.SetPercent(66, "A");
            var desktopProfiles = display.Profiles["A"].ToArray();
            display.IgnoreGammaWrite = true;

            Assert.Throws<InvalidOperationException>(() => PerAppFilterExecution.Apply("A",
                DeltaRule with { IncludeScreen = true }));

            Assert.Equal(desktopProfiles, display.Profiles["A"]);
            Assert.Equal(66, display.Levels["A"]);
            Assert.True(IccFilterService.GetState("A").Restorable);
            Assert.False(PerAppFilterExecution.RestoreOnStartup());
        }
        finally { UserDataPaths.RootOverride = oldRoot; }
    }

    [Fact]
    public void Startup_still_restores_a_pending_filter_from_the_old_backup_layout()
    {
        using var display = new MultiDisplayColorTests();
        var oldRoot = UserDataPaths.RootOverride;
        try
        {
            UserDataPaths.RootOverride = display.Root;
            IccFilterService.Apply(IccFilterPreset.Vivid, "A");
            var receipts = Path.Combine(display.Root, "game-filters");
            Directory.CreateDirectory(receipts);
            var path = Path.Combine(receipts, "perapp-pending.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                SchemaVersion = 1, Identity = "A", ProcessName = DeltaExe, Preset = "generated:Vivid", CreatedAt = DateTime.Now
            }));

            Assert.True(PerAppFilterExecution.RestoreOnStartup());
            Assert.Equal(new[] { "a.icm" }, display.Profiles["A"]);
            Assert.False(File.Exists(path));
        }
        finally { UserDataPaths.RootOverride = oldRoot; }
    }

    [Fact]
    public void Logon_recovery_preserves_an_active_program_filter_for_its_watcher_to_restore()
    {
        using var display = new MultiDisplayColorTests();
        var oldRoot = UserDataPaths.RootOverride;
        try
        {
            UserDataPaths.RootOverride = display.Root;
            var rule = DeltaRule with { PresetFileName = "", Vibrance = 72 };
            PerAppFilterExecution.Apply("A", rule);
            Assert.Equal(72, display.Levels["A"]);

            using var output = new StringWriter();
            Assert.Equal(0, CliHost.Run(["-FilterRestore", "-Json"], output));
            Assert.Equal(72, display.Levels["A"]);

            Assert.NotEmpty(PerAppFilterExecution.Restore("A"));
            Assert.Equal(30, display.Levels["A"]);
            Assert.False(PerAppFilterExecution.RestoreOnStartup());
        }
        finally { UserDataPaths.RootOverride = oldRoot; }
    }

    [Theory]
    [InlineData("{ invalid JSON")]
    [InlineData("{\"SchemaVersion\":3,\"Identity\":\"A\"}")]
    [InlineData("{\"SchemaVersion\":2}")]
    public void An_invalid_recovery_receipt_prevents_any_new_automatic_write(string receipt)
    {
        using var display = new MultiDisplayColorTests();
        var oldRoot = UserDataPaths.RootOverride;
        try
        {
            UserDataPaths.RootOverride = display.Root;
            var directories = Directory.CreateDirectory(Path.Combine(display.Root, "game-filters"));
            var path = Path.Combine(directories.FullName, "perapp-pending.json");
            File.WriteAllText(path, receipt);

            Assert.Throws<InvalidDataException>(() => PerAppFilterExecution.RestoreOnStartup());
            Assert.Throws<InvalidDataException>(() => PerAppFilterExecution.Apply("A", DeltaRule));
            Assert.Equal(receipt, File.ReadAllText(path));
            Assert.Empty(display.Writes);
        }
        finally { UserDataPaths.RootOverride = oldRoot; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_and_exit_restore_an_automatic_write_already_in_flight(bool exit)
    {
        using var display = new MultiDisplayColorTests();
        using var releaseWrite = new ManualResetEventSlim();
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRoot = UserDataPaths.RootOverride;
        var settings = SettingsService.Current;
        var oldEnabled = settings.FilterWatcherEnabled;
        var oldFullscreen = settings.FullscreenPresetEnabled;
        var oldNotify = settings.FilterApplyNotify;
        try
        {
            UserDataPaths.RootOverride = display.Root;
            IccAppRuleStore.Invalidate();
            IccAppRuleStore.Save([DeltaRule with { PresetFileName = "", Vibrance = 72 }]);
            settings.FilterWatcherEnabled = true;
            settings.FullscreenPresetEnabled = false;
            settings.FilterApplyNotify = false;
            ForegroundFilterWatcher.ForegroundProcessOverride = () => new(DeltaExe);
            ForegroundFilterWatcher.DisplayOverride = () => "A";
            display.BeforeVibWrite = () =>
            {
                writeStarted.TrySetResult();
                if (!releaseWrite.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };

            using var watcher = new ForegroundFilterWatcher();
            watcher.Poll();
            var poll = Task.Run(watcher.Poll);
            var stop = Task.CompletedTask;
            try
            {
                await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                stop = Task.Run(() =>
                {
                    stopStarted.SetResult();
                    if (exit) watcher.Dispose();
                    else watcher.Pause();
                });
                await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(150)));
            }
            finally
            {
                releaseWrite.Set();
                await Task.WhenAll(poll, stop).WaitAsync(TimeSpan.FromSeconds(15));
            }

            Assert.Equal(30, display.Levels["A"]);
            Assert.Null(watcher.AppliedRuleKey);
            Assert.False(PerAppFilterExecution.RestoreOnStartup());
        }
        finally
        {
            ForegroundFilterWatcher.ForegroundProcessOverride = null;
            ForegroundFilterWatcher.DisplayOverride = null;
            settings.FilterWatcherEnabled = oldEnabled;
            settings.FullscreenPresetEnabled = oldFullscreen;
            settings.FilterApplyNotify = oldNotify;
            UserDataPaths.RootOverride = oldRoot;
            IccAppRuleStore.Invalidate();
        }
    }

    private static (string FileName, IccCurves? Curves) CalibratedFile()
        => GameFilterLibrary.Presets.Where(p => p.Builtin && p.FileName.EndsWith(".icc", StringComparison.OrdinalIgnoreCase))
            .Select(p => (p.FileName, Curves: IccCurveReader.TryRead(GameFilterLibrary.ReadPreset(p.FileName))))
            .First(p => p.Curves is { EncodedRamp: true, IsIdentity: false });

    [Fact]
    [Trait("Speed", "Slow")]
    public void Edit_program_saves_an_automatic_rule_as_manual_and_shows_watcher_and_fullscreen_status()
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            DlssFeedbackTests.RunIsolated(testType: typeof(PerAppFilterFixTests));
            return;
        }

        ReadabilityAndFramesUiTests.RunUi((app, root) =>
        {
            SettingsService.Load();
            SettingsService.Current.TourSeenVersion = "0.9.0";
            SettingsService.Current.DismissedPageTips = ["filters"];
            IccAppRuleStore.Invalidate();
            FilterSchemeStore.Invalidate();
            var template = FilterSchemeStore.SaveAutoTemplate("generated:Warm", 60, true, null);
            var other = new FilterAppRule("other.exe", template.PresetFileName, template.Vibrance, template.IncludeScreen, Auto: true);
            var scanned = DeltaRule with { PresetFileName = "", Auto = true };
            IccAppRuleStore.Save([scanned, other]);
            var view = new FilterView();
            var window = new Window { Width = 1360, Height = 860, Content = view };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.Show();
            try
            {
                var editor = (ScreenColorPanel)view.FindName("ColorPanel");
                var programList = (PerAppFilterPanel)view.FindName("PerAppCenter");
                var perApp = (RadioButton)view.FindName("ModePerApp");
                void Edit(FilterAppRule target)
                {
                    perApp.IsChecked = true;
                    window.UpdateLayout();
                    var edit = ReadabilityAndFramesUiTests.Descendants(programList).OfType<Button>().Single(button =>
                        button.Tag is FilterAppRule rule && rule.Key == target.Key && Equals(button.Content, Str.T("Str.FilterAppsEdit")));
                    edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }

                Edit(scanned);
                DlssFeedbackTests.PumpUntil(() => editor.IsEnabled);
                Assert.Equal("rule:" + scanned.Key, editor.ApplyTargetKey);
                var apply = (Button)editor.FindName("ColorApplyButton");
                var status = (TextBlock)editor.FindName("ColorStatus");
                Assert.False(apply.IsEnabled);
                Assert.True(((UIElement)editor.FindName("FilterChips")).IsEnabled);

                var filterList = (FilterCenterPanel)view.FindName("FilterCenter");
                var filter = ReadabilityAndFramesUiTests.Descendants(filterList).OfType<RadioButton>()
                    .First(radio => radio.Tag is FilterChoice { Generated: null });
                var preset = (FilterChoice)filter.Tag;
                var originalTemp = Environment.GetEnvironmentVariable("TEMP");
                var originalTmp = Environment.GetEnvironmentVariable("TMP");
                try
                {
                    Environment.SetEnvironmentVariable("TEMP", root);
                    Environment.SetEnvironmentVariable("TMP", root);
                    filter.IsChecked = true;
                    DlssFeedbackTests.PumpUntil(() => apply.IsEnabled);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("TEMP", originalTemp);
                    Environment.SetEnvironmentVariable("TMP", originalTmp);
                }
                Assert.True(apply.IsEnabled);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var saved = IccAppRuleStore.Rules.Single(r => r.Key == scanned.Key);
                Assert.False(saved.Auto);
                Assert.Equal(preset.FileName, saved.PresetFileName);
                Assert.False(saved.IncludeScreen);
                Assert.Null(saved.Vibrance);
                Assert.Equal(template, FilterSchemeStore.AutoTemplate);
                Assert.Equal(other, IccAppRuleStore.Rules.Single(r => r.Key == other.Key));
                Assert.Equal(Str.T("Str.FilterRuleAppliedWatcherOn", saved.ProcessName), status.Text);
                SettingsService.Load();
                Assert.True(SettingsService.Current.FilterWatcherEnabled);
                Assert.Equal("0.9.0", SettingsService.Current.TourSeenVersion);
                Assert.Equal(new[] { "filters" }, SettingsService.Current.DismissedPageTips);

                SettingsService.Current.FullscreenPresetEnabled = true;
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Str.T("Str.FilterRuleAppliedFullscreenBlocked", saved.ProcessName), status.Text);
                ReadabilityAndFramesUiTests.Render(editor, "per-app-filter-rule-saved");

                perApp.IsChecked = true;
                Assert.True(((CheckBox)programList.FindName("WatcherCheck")).IsChecked);

                using var display = new MultiDisplayColorTests();
                var vibOnly = new FilterAppRule("vibrance-only.exe", "");
                IccAppRuleStore.Save([.. IccAppRuleStore.Rules, vibOnly]);
                ((RadioButton)view.FindName("ModeScreen")).IsChecked = true;
                ((Button)view.FindName("DisplayRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var slider = (Slider)view.FindName("VibSlider");
                DlssFeedbackTests.PumpUntil(() => editor.IsEnabled && slider.IsVisible);
                Edit(vibOnly);
                Assert.False(apply.IsEnabled);
                slider.Value = 72;
                Assert.True(apply.IsEnabled);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                IccAppRuleStore.Invalidate();
                var savedVibrance = IccAppRuleStore.Rules.Single(r => r.Key == vibOnly.Key);
                Assert.Equal(72, savedVibrance.Vibrance);
                Assert.Empty(savedVibrance.PresetFileName);
                Assert.False(savedVibrance.IncludeScreen);
            }
            finally { window.Close(); }
        });
    }
}
