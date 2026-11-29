using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

// 「我的方案」的段注册表。
//
// 以前每加一段设置要手改两处：ProfileExtras.SectionLabels()（展示顺序）与 ProfileApply.Run（应用顺序），
// 两处各自维护顺序，漏改一处就是「保存了但界面上不显示」或「显示了但没写回」。
// 现在一段一个 IProfileSection：标签、应用顺序、写回逻辑都在同一处，注册表负责遍历。
//
// 仍然手写的是 ProfileExtras 的字段与 ProfileCapture：JSON 契约要强类型，
// 段的数据形状各不相同（数组、GUID、嵌套记录），用字典会把校验推到运行时。

public interface IProfileSection
{
    /// <summary>结果里的 step key，界面与测试都按它识别段落。</summary>
    string Key { get; }

    /// <summary>应用顺序，小的在前：显卡与电源影响帧率，分辨率会闪屏，声音与滤镜无感。</summary>
    int ApplyOrder { get; }

    /// <summary>这段有值时返回标签，没值返回 null。</summary>
    string? Label(ProfileExtras extras);

    /// <summary>把方案里这段写回系统；失败也返回，由调用方逐条展示。</summary>
    void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps);
}

internal sealed class NvidiaSection : IProfileSection
{
    public string Key => "nvidia";
    public int ApplyOrder => 10;

    public string? Label(ProfileExtras extras) => extras.Nvidia is null ? null : Str.T("Str.ProfileSectionNvidia");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var nvidia = extras.Nvidia;
        if (nvidia is null) return;
        // 驱动配置绑在可执行文件名上；游戏换了就明确说没改，不要套到别的游戏头上。
        var exe = string.IsNullOrWhiteSpace(gamePath) ? null : Path.GetFileName(gamePath);
        if (exe is null || !string.Equals(exe, nvidia.GameExe, StringComparison.OrdinalIgnoreCase))
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyNvidiaNoGame", nvidia.GameExe)));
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
                Count(DisplayQualityService.ApplyFrameLimits(exe,
                    new DisplayQualityService.FrameLimits(nvidia.ForegroundLimit, nvidia.BackgroundLimit)));

            foreach (var item in nvidia.Advanced ?? [])
                Count(DisplayQualityService.SetAdvancedSetting(exe, item.SettingId, item.Value));

            steps.Add(failed == 0
                ? new(Key, true, Str.T("Str.ProfileApplyNvidiaOk", applied))
                : new(Key, false, Str.T("Str.ProfileApplyNvidiaPartial", applied, failed)));
        }
        catch (Exception ex)
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyNvidiaFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

internal sealed class PowerSection : IProfileSection
{
    public string Key => "power";
    public int ApplyOrder => 20;

    public string? Label(ProfileExtras extras) =>
        string.IsNullOrWhiteSpace(extras.PowerPlan) ? null : Str.T("Str.ProfileSectionPower");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var guid = extras.PowerPlan;
        if (string.IsNullOrWhiteSpace(guid)) return;
        try
        {
            var result = NativeSystem.Run("powercfg.exe", "-setactive", guid);
            if (!result.Success)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error);
            steps.Add(new(Key, true, Str.T("Str.ProfileApplyPowerOk")));
        }
        catch (Exception ex)
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyPowerFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

internal sealed class DisplaySection : IProfileSection
{
    public string Key => "display";
    public int ApplyOrder => 30;

    public string? Label(ProfileExtras extras) => extras.Display is null ? null : Str.T("Str.ProfileSectionDisplay");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var display = extras.Display;
        if (display is null) return;
        try
        {
            var plan = ResolutionService.Plan(display.Identity, display.Width, display.Height, display.Hz, null);
            var token = ResolutionService.Begin(display.Identity, plan);
            // 立刻确认：Begin 已经把旧模式写进收据，失败会自己回滚；这里再核对一次，写下永久状态。
            ResolutionService.Confirm(display.Identity, token);
            steps.Add(new(Key, true, Str.T("Str.ProfileApplyDisplayOk", display.Width, display.Height, display.Hz)));
        }
        catch (Exception ex)
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyDisplayFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

internal sealed class AudioSection : IProfileSection
{
    public string Key => "audio";
    public int ApplyOrder => 40;

    public string? Label(ProfileExtras extras) => extras.Audio is null ? null : Str.T("Str.ProfileSectionAudio");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var audio = extras.Audio;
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
            steps.Add(new(Key, true, Str.T("Str.ProfileApplyAudioOk")));
        }
        catch (Exception ex)
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyAudioFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

internal sealed class FullscreenSection : IProfileSection
{
    public string Key => "fullscreen";
    public int ApplyOrder => 50;

    public string? Label(ProfileExtras extras) => extras.Fullscreen is null ? null : Str.T("Str.ProfileSectionFullscreen");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var fullscreen = extras.Fullscreen;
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
                ? new(Key, true, Str.T("Str.ProfileApplyFullscreenOk"))
                : new(Key, true, Str.T("Str.ProfileApplyFullscreenOff")));
        }
        catch (Exception ex)
        {
            settings.FullscreenPresetEnabled = oldEnabled;
            settings.FullscreenPresetOnlyForGames = oldOnlyGames;
            settings.FullscreenPresetChannel = oldChannel;
            settings.FullscreenPresetName = oldName;
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyFullscreenFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

internal sealed class FilterSection : IProfileSection
{
    public string Key => "filter";
    public int ApplyOrder => 60;

    public string? Label(ProfileExtras extras) =>
        string.IsNullOrWhiteSpace(extras.FilterSchemeId) ? null : Str.T("Str.ProfileSectionFilter");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var schemeId = extras.FilterSchemeId;
        if (string.IsNullOrWhiteSpace(schemeId)) return;
        try
        {
            var scheme = FilterSchemeStore.Find(schemeId)
                         ?? throw new InvalidOperationException(Str.T("Str.ProfileApplyFilterMissing"));
            var message = FilterSchemeApplier.ApplyToDesktop(scheme);
            steps.Add(new(Key, true, Str.T("Str.ProfileApplyFilterOk", scheme.Name, message)));
        }
        catch (Exception ex)
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyFilterFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

internal sealed class IccSection : IProfileSection
{
    public string Key => "icc";
    public int ApplyOrder => 70;

    /// <summary>测试注入：真写会改显示器配色，纯逻辑用例不该碰硬件。</summary>
    internal static Func<IccFilterPreset, string?, string>? ApplierOverride { get; set; }

    public string? Label(ProfileExtras extras) => extras.Icc is null ? null : Str.T("Str.ProfileSectionIcc");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var icc = extras.Icc;
        if (icc is null) return;
        var identity = extras.Display?.Identity;
        try
        {
            if (IccProfileGenerator.PresetFromFileName(icc.ProfileName) is not { } preset)
            {
                // 名字不是本工具生成的（例如用户手配的系统 profile），套上去只会套错。
                steps.Add(new(Key, false, Str.T("Str.ProfileApplyIccSkipForeign", icc.ProfileName)));
                return;
            }

            var applied = ApplierOverride?.Invoke(preset, identity) ?? IccFilterService.Apply(preset, identity);
            steps.Add(new(Key, true, Str.T("Str.ProfileApplyIccOk", applied)));
        }
        catch (Exception ex)
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyIccFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

internal sealed class VibranceSection : IProfileSection
{
    public string Key => "vibrance";
    public int ApplyOrder => 80;

    /// <summary>测试注入：同上。</summary>
    internal static Func<int, string?, bool>? ApplierOverride { get; set; }

    public string? Label(ProfileExtras extras) => extras.Vibrance is null ? null : Str.T("Str.ProfileSectionVibrance");

    public void Apply(ProfileExtras extras, string? gamePath, List<ProfileApplyStep> steps)
    {
        var vibrance = extras.Vibrance;
        if (vibrance is null) return;
        var identity = extras.Display?.Identity;
        try
        {
            var ok = ApplierOverride?.Invoke(vibrance.Percent, identity)
                     ?? DigitalVibranceService.SetPercent(vibrance.Percent, identity);
            if (!ok)
            {
                // 驱动不支持时 SetPercent 返回 false，不抛：如实说没写成，而不是判成异常。
                steps.Add(new(Key, false,
                    Str.T("Str.ProfileApplyVibranceFailed", Str.T("Str.ProfileApplyVibranceUnsupported"))));
                return;
            }

            steps.Add(new(Key, true, Str.T("Str.ProfileApplyVibranceOk", vibrance.Percent)));
        }
        catch (Exception ex)
        {
            steps.Add(new(Key, false, Str.T("Str.ProfileApplyVibranceFailed", PrivacyScrub.Sanitize(ex.Message))));
        }
    }
}

/// <summary>段注册表：展示顺序按阅读习惯（声音在最前），应用顺序按 <see cref="IProfileSection.ApplyOrder"/>。</summary>
public static class ProfileSections
{
    internal static readonly AudioSection Audio = new();
    internal static readonly PowerSection Power = new();
    internal static readonly DisplaySection Display = new();
    internal static readonly NvidiaSection Nvidia = new();
    internal static readonly FullscreenSection Fullscreen = new();
    internal static readonly FilterSection Filter = new();
    internal static readonly IccSection Icc = new();
    internal static readonly VibranceSection Vibrance = new();

    private static readonly IProfileSection[] DisplayOrder =
        [Audio, Power, Display, Nvidia, Fullscreen, Filter, Icc, Vibrance];

    /// <summary>应用顺序（按 <see cref="IProfileSection.ApplyOrder"/> 排好）。</summary>
    public static IReadOnlyList<IProfileSection> InApplyOrder { get; } =
        DisplayOrder.OrderBy(s => s.ApplyOrder).ToArray();

    /// <summary>有值的段标签，按展示顺序；全都没值时是空列表。</summary>
    public static IReadOnlyList<string> Labels(ProfileExtras extras)
    {
        var labels = new List<string>(DisplayOrder.Length);
        foreach (var section in DisplayOrder)
            if (section.Label(extras) is { } label)
                labels.Add(label);
        return labels;
    }
}
