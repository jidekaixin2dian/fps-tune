using System.IO;
using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class ScreenColorPanel
{
    /// <summary>重建「应用到」下拉：桌面、全部游戏（全自动模板）、以及每条规则进去时的目标程序。</summary>
    internal void RefreshApplyTargets()
    {
        if (ApplyTargetCombo is null) return;
        _targetSyncing = true;
        try
        {
            var items = new List<ApplyTargetChoice>
            {
                new(ApplyTargetKind.Desktop, null, Str.T("Str.ColorApplyTargetDesktop")),
                new(ApplyTargetKind.AutoTemplate, null, Str.T("Str.ColorApplyTargetAuto")),
            };
            items.AddRange(IccAppRuleStore.Rules.Select(rule =>
                new ApplyTargetChoice(ApplyTargetKind.Rule, rule.Key, Str.T("Str.ColorApplyTargetRule", ExeOf(rule)))));
            ApplyTargetCombo.ItemsSource = items;
            var current = items.FirstOrDefault(item => TargetKey(item).Equals(_applyTarget, StringComparison.Ordinal)) ?? items[0];
            ApplyTargetCombo.SelectedItem = current;
            _applyTarget = TargetKey(current);
        }
        finally { _targetSyncing = false; }
        Availability();
    }

    /// <summary>独立程序滤镜页的「编辑调色」：把应用目标切到这条规则，并把它的滤镜与参数填进面板。</summary>
    internal void SetApplyTarget(string ruleKey)
    {
        _applyTarget = "rule:" + ruleKey;
        RefreshApplyTargets();
        if (IccAppRuleStore.Rules.FirstOrDefault(r => r.Key == ruleKey) is { } rule) ShowRuleDraft(rule);
    }

    private static string TargetKey(ApplyTargetChoice choice) => choice.Kind switch
    {
        ApplyTargetKind.AutoTemplate => "auto",
        ApplyTargetKind.Rule => "rule:" + choice.RuleKey,
        _ => "desktop",
    };

    private static string ExeOf(FilterAppRule rule)
        => rule.ExePath.Length > 0 ? Path.GetFileName(rule.ExePath) : rule.ProcessName;

    private void ApplyTarget_DropDownOpened(object sender, EventArgs e) => RefreshApplyTargets();

    private void ApplyTarget_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_targetSyncing || ApplyTargetCombo.SelectedItem is not ApplyTargetChoice choice) return;
        _applyTarget = TargetKey(choice);
        _suggestedByGame = false;
        _lastOutcome = _draftScheme = null;
        if (choice is { Kind: ApplyTargetKind.Rule, RuleKey: { } key }
            && IccAppRuleStore.Rules.FirstOrDefault(r => r.Key == key) is { } rule)
        {
            ShowRuleDraft(rule);
            ColorStatus.Text = Str.T("Str.ColorApplyTargetRuleHint", ExeOf(rule));
        }
        else if (choice.Kind == ApplyTargetKind.AutoTemplate)
            ColorStatus.Text = Str.T("Str.ColorApplyTargetAutoHint");
        else if (_dirty) MarkDraft();
        else ColorStatus.Text = "";
        Availability();
    }

    /// <summary>把某条规则的内容填进面板（切换应用目标 / 编辑调色）：全是草稿，仍要点「应用整套」。</summary>
    private void ShowRuleDraft(FilterAppRule rule)
    {
        IccSelectionCleared?.Invoke();
        IccFilterPreset? preset = null;
        _syncing = true;
        try
        {
            _iccFile = _iccFilePreset = null;
            _presetVibrance = null;
            if (rule.PresetFileName.Length == 0)
            {
                ColorModeCombo.SelectedIndex = 0; IccPresetCombo.SelectedIndex = 0;
            }
            else if (TryParseGenerated(rule.PresetFileName, out var parsed))
            {
                preset = parsed; ColorModeCombo.SelectedIndex = 1; IccPresetCombo.SelectedIndex = IndexOfPreset(parsed);
            }
            else
            {
                // 规则里的滤镜可能是内置资产（如 1.1·柔和.icc）或用户目录里的 .icc：两种都要能在面板里显示出来。
                _iccFile = UserPresetPath(rule.PresetFileName) ?? MaterializePreset(rule.PresetFileName);
                _iccFilePreset = rule.PresetFileName;
                ColorModeCombo.SelectedIndex = 1; IccPresetCombo.SelectedIndex = 0;
            }
        }
        finally { _syncing = false; }
        ShowSettings(rule.IncludeScreen && rule.Screen is { IsValid: true } screen ? screen.ToSettings()
            : preset is { } selected ? ScreenColorSettings.ForPreset(selected) : new ScreenColorSettings());
        SetVibrance(rule.Vibrance, _vibranceRestorable, draft: true);
        VibranceSuggested?.Invoke(rule.Vibrance);
        Availability(); UpdatePreview();
    }

    private static bool TryParseGenerated(string presetFileName, out IccFilterPreset preset)
    {
        preset = default;
        return presetFileName.StartsWith(GameFilterLibrary.GeneratedPrefix, StringComparison.Ordinal)
               && Enum.TryParse(presetFileName[GameFilterLibrary.GeneratedPrefix.Length..], ignoreCase: false, out preset);
    }

    private static string? UserPresetPath(string fileName)
    {
        if (fileName.Length == 0) return null;
        var path = Path.Combine(GameFilterLibrary.UserDir, Path.GetFileName(fileName));
        return File.Exists(path) ? path : null;
    }

    /// <summary>内置资产 / 用户目录里的预设物化成临时 .icc，面板的预览与应用都按文件走。</summary>
    private static string? MaterializePreset(string fileName)
    {
        if (fileName.Length == 0) return null;
        try { return ScreenColorPreview.CacheIccProfile(GameFilterLibrary.ReadPreset(fileName)); }
        catch { return null; }
    }

    /// <summary>
    /// 当前滤镜写成规则能存的名字：生成式用 generated:枚举；内置预设/用户 .icc 直接记原名；
    /// 只有真正的外部文件才拷进滤镜目录后记文件名。临时物化的路径绝不能写进规则（重启就没了）。
    /// </summary>
    private string SelectedPresetName()
    {
        if (!IccMode) return "";
        if (Preset is { } preset) return GameFilterLibrary.GeneratedPrefix + preset.ToString();
        if (_iccFile is not { } file) return "";
        return _iccFilePreset ?? GameFilterLibrary.SaveUserPreset(Path.GetFileName(file), File.ReadAllBytes(file));
    }

    private int? DraftVibrance() => _vibranceDirty ? _vibrance : IccMode ? _presetVibrance : null;

    private bool DraftIncludeScreen(ScreenColorSettings settings)
    {
        if (IccMode && Preset is not null) return true;
        if (!settings.DarkBalanceEnabled) settings = settings with { DarkBalance = ScreenColorService.DefaultDarkBalance };
        return settings != new ScreenColorSettings();
    }

    private void ApplyToTarget(ApplyTargetChoice choice)
    {
        try
        {
            var presetName = SelectedPresetName();
            var settings = Values();
            var vibrance = DraftVibrance();
            var includeScreen = DraftIncludeScreen(settings);
            var snapshot = includeScreen ? AppRuleScreen.FromSettings(settings) : null;
            if (presetName.Length == 0 && vibrance is null && !includeScreen)
            { ColorStatus.Text = Str.T("Str.FilterNeedPresetFirst"); return; }

            if (choice.Kind == ApplyTargetKind.AutoTemplate) { SaveAutoTemplate(presetName, vibrance, includeScreen, snapshot); return; }
            var rules = IccAppRuleStore.Rules;
            var rule = rules.FirstOrDefault(r => r.Key == choice.RuleKey);
            if (rule is null) { RefreshApplyTargets(); return; }
            IccAppRuleStore.Save(rules.Select(r => r.Key == rule.Key
                ? r with { Auto = false, PresetFileName = presetName, Vibrance = vibrance, IncludeScreen = includeScreen, Screen = snapshot }
                : r).ToList());
            var enabledWatcher = EnableFilterWatcher();
            if (presetName.Length > 0) FilterPreferenceStore.NoteUsed(presetName);
            ColorStatus.Text = _lastOutcome = Str.T(WatcherSaveStatus(enabledWatcher) ?? "Str.FilterRuleApplied", rule.ProcessName);
            RefreshApplyTargets();
        }
        catch (Exception ex) { ColorStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
    }

    /// <summary>把当前这套写成全自动模板，并让已收编的规则立刻跟着变。</summary>
    private void SaveAutoTemplate(string presetName, int? vibrance, bool includeScreen, AppRuleScreen? snapshot)
    {
        var template = FilterSchemeStore.SaveAutoTemplate(presetName, vibrance, includeScreen, snapshot);
        var updated = PerAppGameCollector.ApplyTemplate(template);
        var enabledWatcher = EnableFilterWatcher();
        var status = Str.T("Str.FilterAutoTemplateSaved", updated);
        if (WatcherSaveStatus(enabledWatcher) is { } watcherStatus)
            status += "\n" + Str.T(watcherStatus, Str.T("Str.ColorApplyTargetAuto"));
        ColorStatus.Text = _lastOutcome = status;
        RefreshApplyTargets();
    }

    private static bool EnableFilterWatcher()
    {
        var settings = SettingsService.Current;
        var enabledWatcher = !settings.FilterWatcherEnabled;
        if (enabledWatcher)
        {
            settings.FilterWatcherEnabled = true;
            try { SettingsService.Save(settings); }
            catch { settings.FilterWatcherEnabled = false; throw; }
        }
        var watcher = App.FilterWatcher;
        if (watcher is { Paused: true }) watcher.Resume();
        else watcher?.ApplySettings();
        return enabledWatcher;
    }

    private static string? WatcherSaveStatus(bool enabledWatcher)
        => SettingsService.Current.FullscreenPresetEnabled ? "Str.FilterRuleAppliedFullscreenBlocked"
            : enabledWatcher ? "Str.FilterRuleAppliedWatcherOn" : null;

    /// <summary>重建「方案」下拉：存下来的滤镜方案（预设 + 振动 + 画面参数）。</summary>
    internal void RefreshSchemes()
    {
        if (SchemeCombo is null) return;
        var schemes = FilterSchemeStore.Schemes;
        var currentId = (SchemeCombo.SelectedItem as SchemeChoice)?.Id;
        SchemeCombo.ItemsSource = schemes.Select(s => new SchemeChoice(s.Id, s.Name)).ToList();
        SchemeCombo.SelectedItem = SchemeCombo.Items.OfType<SchemeChoice>().FirstOrDefault(c => c.Id == currentId)
            ?? (SchemeCombo.Items.Count > 0 ? SchemeCombo.Items[0] : null);
        var has = schemes.Count > 0;
        SchemeCombo.IsEnabled = !_busy && has;
        LoadSchemeButton.IsEnabled = !_busy && has;
        DeleteSchemeButton.IsEnabled = !_busy && has && SchemeCombo.SelectedItem is not null;
        if (ExportSchemesButton is not null) ExportSchemesButton.IsEnabled = !_busy;
        if (ImportSchemesButton is not null) ImportSchemesButton.IsEnabled = !_busy;
    }

    private string SchemeDraftName()
    {
        if (Preset is { } preset) return ScreenColorSettings.TitleFor(preset);
        if (_iccFilePreset is { Length: > 0 } known) return Path.GetFileNameWithoutExtension(known);
        if (_iccFile is { Length: > 0 } file) return Path.GetFileNameWithoutExtension(file);
        return Str.T("Str.FilterSchemeCustomName");
    }

    private void SaveScheme_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var presetName = SelectedPresetName();
            var settings = Values();
            var vibrance = DraftVibrance();
            var includeScreen = DraftIncludeScreen(settings);
            if (presetName.Length == 0 && vibrance is null && !includeScreen)
            { ColorStatus.Text = Str.T("Str.FilterNeedPresetFirst"); return; }
            var scheme = FilterSchemeStore.Save(SchemeDraftName(), presetName, vibrance,
                includeScreen, includeScreen ? AppRuleScreen.FromSettings(settings) : null);
            RefreshSchemes();
            SchemeCombo.SelectedItem = SchemeCombo.Items.OfType<SchemeChoice>().FirstOrDefault(c => c.Id == scheme.Id);
            ColorStatus.Text = Str.T("Str.FilterSchemeSaved", scheme.Name);
        }
        catch (Exception ex) { ColorStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
    }

    private void ExportSchemes_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JSON|*.json", DefaultExt = ".json", FileName = "FpsTune-filter-schemes.json" };
            if (dialog.ShowDialog() != true) return;
            FilterSchemeStore.Export(dialog.FileName);
            ColorStatus.Text = Str.T("Str.FilterSchemeTransferDone", FilterSchemeStore.Schemes.Count);
        }
        catch (Exception ex) { ColorStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
    }

    private void ImportSchemes_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON|*.json", CheckFileExists = true };
            if (dialog.ShowDialog() != true) return;
            var schemes = FilterSchemeStore.Import(dialog.FileName);
            RefreshSchemes();
            ColorStatus.Text = Str.T("Str.FilterSchemeTransferDone", schemes.Count);
        }
        catch (Exception ex) { ColorStatus.Text = Str.T("Str.FilterRuleTransferFailed", PrivacyScrub.Sanitize(ex.Message)); }
    }

    private void LoadScheme_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || SchemeCombo.SelectedItem is not SchemeChoice choice) return;
        if (FilterSchemeStore.Find(choice.Id) is not { } scheme) { RefreshSchemes(); return; }
        IccFilterPreset? preset = null;
        _syncing = true;
        try
        {
            _iccFile = _iccFilePreset = null;
            _presetVibrance = null;
            if (scheme.PresetFileName.Length == 0)
            {
                _iccFile = null; ColorModeCombo.SelectedIndex = 0; IccPresetCombo.SelectedIndex = 0;
            }
            else if (TryParseGenerated(scheme.PresetFileName, out var parsed))
            {
                _iccFile = null; preset = parsed; ColorModeCombo.SelectedIndex = 1; IccPresetCombo.SelectedIndex = IndexOfPreset(parsed);
            }
            else
            {
                _iccFile = UserPresetPath(scheme.PresetFileName) ?? MaterializePreset(scheme.PresetFileName);
                _iccFilePreset = scheme.PresetFileName;
                ColorModeCombo.SelectedIndex = 1; IccPresetCombo.SelectedIndex = 0;
            }
        }
        finally { _syncing = false; }
        ShowSettings(scheme.Screen is { IsValid: true } screen ? screen.ToSettings()
            : preset is { } selected ? ScreenColorSettings.ForPreset(selected) : new());
        ColorPreview.SetVibrance(scheme.Vibrance ?? 50);
        _vibranceDirty = scheme.Vibrance is not null;
        _vibrance = scheme.Vibrance;
        VibranceSuggested?.Invoke(scheme.Vibrance);
        _dirty = true; MarkDraft(); Availability(); UpdatePreview();
        ColorStatus.Text = Str.T("Str.FilterSchemeLoaded", scheme.Name);
        _draftScheme = scheme.Id;
    }

    private void DeleteScheme_Click(object sender, RoutedEventArgs e)
    {
        if (SchemeCombo.SelectedItem is not SchemeChoice choice) return;
        if (!DialogService.Confirm(Str.T("Str.FilterSchemeDeleteTitle"), Str.T("Str.FilterSchemeDeleteConfirm", choice.Label), danger: true)) return;
        FilterSchemeStore.Remove(choice.Id);
        RefreshSchemes();
        ColorStatus.Text = Str.T("Str.FilterSchemeDeleted", choice.Label);
    }
}
