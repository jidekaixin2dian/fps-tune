using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

// 「我的方案」原先只存优化项 id 列表，用户调好的声音、电源方案、分辨率、显卡配置
// 和滤镜都得自己记。这里给方案加可选段：能存的整段存下来（含原始数值），
// 应用时逐段写回并逐段报告，一段失败不影响其它段。
//
// 兼容：Extras 为 null 就是旧方案（纯优化项），旧 profiles.json 读出来不需要迁移。

public sealed record ProfileAudio(double[] Gains, double Preamp, bool Enabled, string? DeviceId, GameAudioTuning? Tuning = null);

/// <summary>分辨率段只存宽高与刷新率：色深与旋转由系统沿用当前值，存了也恢复不了，不如不存。</summary>
public sealed record ProfileDisplayState(string Identity, int Width, int Height, int Hz);

public sealed record ProfileNvidiaOverride(uint SettingId, uint Value);

public sealed record ProfileNvidiaState(string GameExe, string? VSync, string? PowerMode,
    uint? ForegroundLimit, uint? BackgroundLimit, IReadOnlyList<ProfileNvidiaOverride>? Advanced = null);

/// <summary>全屏模式优化：进游戏时套用的预设与通道，全部落在 SettingsService 上。</summary>
public sealed record ProfileFullscreen(bool Enabled, bool OnlyForGames, string Channel, string PresetName);

/// <summary>ICC 滤色：只记本工具生成的 profile 名（FpsTune-…）。系统自带 profile 不跨机恢复，套错比不套更糟。</summary>
public sealed record ProfileIcc(string ProfileName);

/// <summary>数字振动档位（驱动 DVC 百分比）。</summary>
public sealed record ProfileVibrance(int Percent);

public sealed record ProfileExtras(
    ProfileAudio? Audio = null,
    string? PowerPlan = null,
    ProfileDisplayState? Display = null,
    ProfileNvidiaState? Nvidia = null,
    string? FilterSchemeId = null,
    ProfileFullscreen? Fullscreen = null,
    ProfileIcc? Icc = null,
    ProfileVibrance? Vibrance = null)
{
    public bool IsEmpty => Audio is null && PowerPlan is null && Display is null && Nvidia is null
                           && FilterSchemeId is null && Fullscreen is null && Icc is null && Vibrance is null;

    /// <summary>界面上要展示的段标签（顺序固定，避免每次保存顺序不同）。</summary>
    public IReadOnlyList<string> SectionLabels()
    {
        var labels = new List<string>(8);
        if (Audio is not null) labels.Add(Str.T("Str.ProfileSectionAudio"));
        if (PowerPlan is not null) labels.Add(Str.T("Str.ProfileSectionPower"));
        if (Display is not null) labels.Add(Str.T("Str.ProfileSectionDisplay"));
        if (Nvidia is not null) labels.Add(Str.T("Str.ProfileSectionNvidia"));
        if (Fullscreen is not null) labels.Add(Str.T("Str.ProfileSectionFullscreen"));
        if (FilterSchemeId is not null) labels.Add(Str.T("Str.ProfileSectionFilter"));
        if (Icc is not null) labels.Add(Str.T("Str.ProfileSectionIcc"));
        if (Vibrance is not null) labels.Add(Str.T("Str.ProfileSectionVibrance"));
        return labels;
    }
}

/// <summary>把当前生效的系统设置抓成一段 <see cref="ProfileExtras"/>；任何一段读不到就留空，不整体失败。</summary>
public static class ProfileCapture
{
    public static ProfileExtras Capture(string? gamePath)
    {
        var display = CaptureDisplay();
        return new ProfileExtras(CaptureAudio(), CapturePowerPlan(), display, CaptureNvidia(gamePath),
            CaptureFilter(), CaptureFullscreen(), CaptureIcc(display?.Identity), CaptureVibrance(display?.Identity));
    }

    private static ProfileIcc? CaptureIcc(string? identity)
    {
        try
        {
            var state = IccFilterService.GetState(identity);
            // 系统自带 profile 存下来也没法在别的机器上恢复，只认本工具生成的那些。
            return IccProfileGenerator.PresetFromFileName(state.CurrentProfileName) is null
                ? null
                : new ProfileIcc(Path.GetFileName(state.CurrentProfileName!));
        }
        catch
        {
            return null;
        }
    }

    private static ProfileVibrance? CaptureVibrance(string? identity)
    {
        try
        {
            var state = DigitalVibranceService.GetState(identity);
            return state.Supported ? new ProfileVibrance(state.Current) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? CaptureFilter()
    {
        try
        {
            var id = SettingsService.Current.FilterSchemeId;
            // 方案被删掉就当作没套过，别存一个指不到东西的 id。
            return string.IsNullOrWhiteSpace(id) || FilterSchemeStore.Find(id) is null ? null : id;
        }
        catch
        {
            return null;
        }
    }

    private static ProfileFullscreen? CaptureFullscreen()
    {
        try
        {
            var settings = SettingsService.Current;
            // 既没开、也没选过预设的方案，存下来只是噪音。
            if (!settings.FullscreenPresetEnabled && string.IsNullOrWhiteSpace(settings.FullscreenPresetName)) return null;
            return new ProfileFullscreen(settings.FullscreenPresetEnabled, settings.FullscreenPresetOnlyForGames,
                FullscreenPresetWatcher.NormalizeChannel(settings.FullscreenPresetChannel),
                settings.FullscreenPresetName ?? "");
        }
        catch
        {
            return null;
        }
    }

    private static ProfileAudio? CaptureAudio()
    {
        try
        {
            var settings = AudioEqualizerService.SavedSettings() ?? SettingsService.Current.EqualizerDraft;
            if (settings is null) return null;
            var gains = settings.Gains.Select(g => Math.Round(g, 2)).ToArray();
            return new ProfileAudio(gains, settings.Preamp, settings.Enabled, settings.DeviceId,
                SettingsService.Current.GameAudioTuningDraft?.Normalized());
        }
        catch
        {
            return null;
        }
    }

    private static string? CapturePowerPlan()
    {
        try { return NativeSystem.GetActivePowerSchemeGuid(); }
        catch { return null; }
    }

    private static ProfileDisplayState? CaptureDisplay()
    {
        try
        {
            var display = DisplayTopology.GetDisplays().FirstOrDefault(d => d.Independent && d.IsPrimary)
                          ?? DisplayTopology.GetDisplays().FirstOrDefault(d => d.Independent);
            if (display is null) return null;
            var identity = DisplayTopology.Identity(display);
            var current = ResolutionService.Read(identity).Current;
            return new ProfileDisplayState(identity, current.Width, current.Height, current.Hz);
        }
        catch
        {
            return null;
        }
    }

    private static ProfileNvidiaState? CaptureNvidia(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath)) return null;
        var exe = Path.GetFileName(gamePath);
        try
        {
            var settings = DisplayQualityService.GetDrsGameSettings(exe);
            if (!settings.Restorable) return null;
            var advanced = new List<ProfileNvidiaOverride>();
            try
            {
                foreach (var item in DisplayQualityService.ReadAdvancedSettings(exe).Items)
                    if (item.State == NvdrsSettingState.Overridden) advanced.Add(new(item.SettingId, item.Value));
            }
            catch
            {
                // 高级参数读不到不影响基础三项。
            }
            return new ProfileNvidiaState(exe, settings.VSync?.ToString(), settings.PowerMode?.ToString(),
                settings.FrameRateLimit, settings.BackgroundFrameRateLimit, advanced);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record ProfileApplyStep(string Key, bool Ok, string Message);

/// <summary>按段写回方案里的系统设置。调用方负责把结果逐条展示给用户。</summary>
public static class ProfileApply
{
    /// <summary>测试注入：真写会改显示器，纯逻辑用例不该碰硬件。</summary>
    internal static Func<IccFilterPreset, string?, string>? IccApplierOverride { get; set; }

    /// <summary>测试注入：同上。</summary>
    internal static Func<int, string?, bool>? VibranceApplierOverride { get; set; }

    public static IReadOnlyList<ProfileApplyStep> Run(ProfileExtras? extras, string? gamePath)
    {
        var steps = new List<ProfileApplyStep>(5);
        if (extras is null) return steps;
        // 顺序有讲究：先显卡与电源（影响帧率），再分辨率（会闪屏），最后声音、全屏预设、滤镜与显示色彩（无感或只在进游戏时生效）。
        ApplyNvidia(extras.Nvidia, gamePath, steps);
        ApplyPower(extras.PowerPlan, steps);
        ApplyDisplay(extras.Display, steps);
        ApplyAudio(extras.Audio, steps);
        ApplyFullscreen(extras.Fullscreen, steps);
        ApplyFilter(extras.FilterSchemeId, steps);
        ApplyIcc(extras.Icc, extras.Display?.Identity, steps);
        ApplyVibrance(extras.Vibrance, extras.Display?.Identity, steps);
        return steps;
    }

    private static void ApplyIcc(ProfileIcc? icc, string? identity, List<ProfileApplyStep> steps)
    {
        if (icc is null) return;
        try
        {
            if (IccProfileGenerator.PresetFromFileName(icc.ProfileName) is not { } preset)
            {
                // 名字不是本工具生成的（例如用户手配的系统 profile），套上去只会套错。
                steps.Add(new("icc", false, Str.T("Str.ProfileApplyIccSkipForeign", icc.ProfileName)));
                return;
            }

            var applied = IccApplierOverride?.Invoke(preset, identity) ?? IccFilterService.Apply(preset, identity);
            steps.Add(new("icc", true, Str.T("Str.ProfileApplyIccOk", applied)));
        }
        catch (Exception ex)
        {
            steps.Add(new("icc", false, Str.T("Str.ProfileApplyIccFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }

    private static void ApplyVibrance(ProfileVibrance? vibrance, string? identity, List<ProfileApplyStep> steps)
    {
        if (vibrance is null) return;
        try
        {
            var ok = VibranceApplierOverride?.Invoke(vibrance.Percent, identity)
                     ?? DigitalVibranceService.SetPercent(vibrance.Percent, identity);
            if (!ok)
            {
                // 驱动不支持时 SetPercent 返回 false，不抛：如实说没写成，而不是判成异常。
                steps.Add(new("vibrance", false,
                    Str.T("Str.ProfileApplyVibranceFailed", Str.T("Str.ProfileApplyVibranceUnsupported"))));
                return;
            }

            steps.Add(new("vibrance", true, Str.T("Str.ProfileApplyVibranceOk", vibrance.Percent)));
        }
        catch (Exception ex)
        {
            steps.Add(new("vibrance", false, Str.T("Str.ProfileApplyVibranceFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }

    private static void ApplyFullscreen(ProfileFullscreen? fullscreen, List<ProfileApplyStep> steps)
    {
        if (fullscreen is null) return;
        var settings = SettingsService.Current;
        // 写盘失败要把四个字段退回去：留在内存里的方案值会被下一次随便什么保存顺带落盘。
        var (oldEnabled, oldOnlyGames, oldChannel, oldName) = (settings.FullscreenPresetEnabled,
            settings.FullscreenPresetOnlyForGames, settings.FullscreenPresetChannel, settings.FullscreenPresetName);
        try
        {
            settings.FullscreenPresetEnabled = fullscreen.Enabled;
            settings.FullscreenPresetOnlyForGames = fullscreen.OnlyForGames;
            settings.FullscreenPresetChannel = FullscreenPresetWatcher.NormalizeChannel(fullscreen.Channel);
            settings.FullscreenPresetName = fullscreen.PresetName ?? "";
            SettingsService.Save(settings);
            App.FullscreenPreset?.ApplySettings();
            steps.Add(fullscreen.Enabled
                ? new("fullscreen", true, Str.T("Str.ProfileApplyFullscreenOk"))
                : new("fullscreen", true, Str.T("Str.ProfileApplyFullscreenOff")));
        }
        catch (Exception ex)
        {
            settings.FullscreenPresetEnabled = oldEnabled;
            settings.FullscreenPresetOnlyForGames = oldOnlyGames;
            settings.FullscreenPresetChannel = oldChannel;
            settings.FullscreenPresetName = oldName;
            steps.Add(new("fullscreen", false, Str.T("Str.ProfileApplyFullscreenFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }

    private static void ApplyAudio(ProfileAudio? audio, List<ProfileApplyStep> steps)
    {
        if (audio is null) return;
        try
        {
            if (audio.Gains.Length != EqualizerSettings.Frequencies.Length)
                throw new InvalidDataException(Str.T("Str.EqInvalid"));
            var settings = new EqualizerSettings(audio.DeviceId ?? "", audio.Gains, audio.Preamp, audio.Enabled);
            settings.Validate();
            AudioEqualizerService.Apply(settings);
            SettingsService.Current.EqualizerDraft = settings;
            if (audio.Tuning is not null) SettingsService.Current.GameAudioTuningDraft = audio.Tuning;
            SettingsService.Save(SettingsService.Current);
            steps.Add(new("audio", true, Str.T("Str.ProfileApplyAudioOk")));
        }
        catch (Exception ex)
        {
            steps.Add(new("audio", false, Str.T("Str.ProfileApplyAudioFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }

    private static void ApplyPower(string? guid, List<ProfileApplyStep> steps)
    {
        if (string.IsNullOrWhiteSpace(guid)) return;
        try
        {
            var result = NativeSystem.Run("powercfg.exe", "-setactive", guid);
            if (!result.Success)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error);
            steps.Add(new("power", true, Str.T("Str.ProfileApplyPowerOk")));
        }
        catch (Exception ex)
        {
            steps.Add(new("power", false, Str.T("Str.ProfileApplyPowerFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }

    private static void ApplyDisplay(ProfileDisplayState? display, List<ProfileApplyStep> steps)
    {
        if (display is null) return;
        try
        {
            var plan = ResolutionService.Plan(display.Identity, display.Width, display.Height, display.Hz, null);
            var token = ResolutionService.Begin(display.Identity, plan);
            // 立刻确认：Begin 已经把旧模式写进收据，失败会自己回滚；这里再核对一次，写下永久状态。
            ResolutionService.Confirm(display.Identity, token);
            steps.Add(new("display", true, Str.T("Str.ProfileApplyDisplayOk", display.Width, display.Height, display.Hz)));
        }
        catch (Exception ex)
        {
            steps.Add(new("display", false, Str.T("Str.ProfileApplyDisplayFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }

    private static void ApplyNvidia(ProfileNvidiaState? nvidia, string? gamePath, List<ProfileApplyStep> steps)
    {
        if (nvidia is null) return;
        // 驱动配置绑在可执行文件名上；游戏换了就明确说没改，不要套到别的游戏头上。
        var exe = string.IsNullOrWhiteSpace(gamePath) ? null : Path.GetFileName(gamePath);
        if (exe is null || !string.Equals(exe, nvidia.GameExe, StringComparison.OrdinalIgnoreCase))
        {
            steps.Add(new("nvidia", false, Str.T("Str.ProfileApplyNvidiaNoGame", nvidia.GameExe)));
            return;
        }
        try
        {
            var applied = 0;
            var failed = 0;
            void Count(DisplayQualityService.DrsApplyReceipt receipt)
            {
                applied += receipt.Items.Count(i => i.Outcome == DisplayQualityService.DrsSettingOutcome.Applied);
                failed += receipt.Items.Count(i => i.Outcome != DisplayQualityService.DrsSettingOutcome.Applied);
            }
            // 方案文件里的枚举字面量可能来自更早的版本或手改，解析不了要算失败，
            // 否则「一项都没做」会显示成「已恢复 0 项」。
            if (nvidia.VSync is { } vsync)
            {
                if (Enum.TryParse<VSyncMode>(vsync, out var mode)) Count(DisplayQualityService.ApplyVSyncMode(exe, mode));
                else failed++;
            }
            if (nvidia.PowerMode is { } power)
            {
                if (Enum.TryParse<PowerMode>(power, out var powerMode)) Count(DisplayQualityService.ApplyPowerMode(exe, powerMode));
                else failed++;
            }
            if (nvidia.ForegroundLimit is not null || nvidia.BackgroundLimit is not null)
                Count(DisplayQualityService.ApplyFrameLimits(exe, new DisplayQualityService.FrameLimits(nvidia.ForegroundLimit, nvidia.BackgroundLimit)));
            foreach (var item in nvidia.Advanced ?? [])
                Count(DisplayQualityService.SetAdvancedSetting(exe, item.SettingId, item.Value));
            steps.Add(failed == 0
                ? new("nvidia", true, Str.T("Str.ProfileApplyNvidiaOk", applied))
                : new("nvidia", false, Str.T("Str.ProfileApplyNvidiaPartial", applied, failed)));
        }
        catch (Exception ex)
        {
            steps.Add(new("nvidia", false, Str.T("Str.ProfileApplyNvidiaFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }

    private static void ApplyFilter(string? schemeId, List<ProfileApplyStep> steps)
    {
        if (string.IsNullOrWhiteSpace(schemeId)) return;
        try
        {
            var scheme = FilterSchemeStore.Find(schemeId)
                         ?? throw new InvalidOperationException(Str.T("Str.ProfileApplyFilterMissing"));
            var message = FilterSchemeApplier.ApplyToDesktop(scheme);
            steps.Add(new("filter", true, Str.T("Str.ProfileApplyFilterOk", scheme.Name, message)));
        }
        catch (Exception ex)
        {
            steps.Add(new("filter", false, Str.T("Str.ProfileApplyFilterFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}


