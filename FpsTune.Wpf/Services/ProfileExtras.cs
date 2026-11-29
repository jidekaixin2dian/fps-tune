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

    /// <summary>界面上要展示的段标签（顺序由 <see cref="ProfileSections"/> 的展示顺序决定）。</summary>
    public IReadOnlyList<string> SectionLabels() => ProfileSections.Labels(this);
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
/// <summary>按段写回方案里的系统设置。段的顺序与写回逻辑都在 <see cref="ProfileSections"/>，这里只做遍历。</summary>
public static class ProfileApply
{
    /// <summary>测试注入：真写会改显示器，纯逻辑用例不该碰硬件。</summary>
    internal static Func<IccFilterPreset, string?, string>? IccApplierOverride
    {
        get => IccSection.ApplierOverride;
        set => IccSection.ApplierOverride = value;
    }

    /// <summary>测试注入：同上。</summary>
    internal static Func<int, string?, bool>? VibranceApplierOverride
    {
        get => VibranceSection.ApplierOverride;
        set => VibranceSection.ApplierOverride = value;
    }

    public static IReadOnlyList<ProfileApplyStep> Run(ProfileExtras? extras, string? gamePath)
    {
        var steps = new List<ProfileApplyStep>(ProfileSections.InApplyOrder.Count);
        if (extras is null) return steps;
        foreach (var section in ProfileSections.InApplyOrder) section.Apply(extras, gamePath, steps);
        return steps;
    }
}
