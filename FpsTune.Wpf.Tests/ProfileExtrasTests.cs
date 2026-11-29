using System.Text.Json;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 方案里的「系统设置段」（<see cref="ProfileExtras"/>）。
/// 只测纯数据与纯判定：抓取与写入要走真机，放到 UI 测试与手工验收，这里不碰系统。
/// </summary>
public class ProfileExtrasTests
{
    private static ProfileAudio Audio => new([0, 0, 0, 0, 0, 0, 0, 0, 0, 0], -3, true, "dev-1");
    private static ProfileDisplayState Display => new(@"\\?\DISPLAY#X#1", 2560, 1600, 240);
    private static ProfileNvidiaState Nvidia => new("game.exe", "Off", "PreferMaximumPerformance", 240, 60);
    private static ProfileFullscreen Fullscreen => new(true, true, "icc", "Vivid");
    private static ProfileIcc Icc => new("FpsTune-Vivid-v4.icc");
    private static ProfileVibrance Vibrance => new(65);

    private static ProfileExtras All => new(Audio, "guid-power", Display, Nvidia, "scheme-1", Fullscreen, Icc, Vibrance);

    [Fact]
    public void Empty_when_nothing_was_captured()
    {
        var empty = new ProfileExtras();
        Assert.True(empty.IsEmpty);
        Assert.Empty(empty.SectionLabels());
    }

    [Fact]
    public void Section_labels_follow_what_is_present()
    {
        var extras = All;
        Assert.False(extras.IsEmpty);
        Assert.Equal(8, extras.SectionLabels().Count);

        // 只存声音与分辨率：标签也只报这两段，不能报没存的段。
        var partial = new ProfileExtras(Audio, null, Display, null, null);
        Assert.Equal(2, partial.SectionLabels().Count);
    }

    [Fact]
    public void Profile_round_trips_through_json_with_extras()
    {
        var profile = new OptProfile("我的整机方案", ["game-mode", "hags"], All);
        var back = JsonSerializer.Deserialize<OptProfile>(JsonSerializer.Serialize(profile));

        Assert.NotNull(back);
        Assert.Equal("我的整机方案", back.Name);
        Assert.Equal(["game-mode", "hags"], back.Ids);
        Assert.NotNull(back.Extras);
        // Gains 是数组：record 默认按引用比，逐字段断言。
        Assert.Equal(Audio.Gains, back.Extras!.Audio!.Gains);
        Assert.Equal(Audio.Preamp, back.Extras.Audio.Preamp);
        Assert.Equal(Audio.DeviceId, back.Extras.Audio.DeviceId);
        Assert.Equal("guid-power", back.Extras.PowerPlan);
        Assert.Equal(Display.Hz, back.Extras.Display!.Hz);
        Assert.Equal(Nvidia.GameExe, back.Extras.Nvidia!.GameExe);
        Assert.Equal(Nvidia.ForegroundLimit, back.Extras.Nvidia.ForegroundLimit);
        Assert.Equal(Fullscreen.Channel, back.Extras.Fullscreen!.Channel);
        Assert.Equal(Icc.ProfileName, back.Extras.Icc!.ProfileName);
        Assert.Equal(Vibrance.Percent, back.Extras.Vibrance!.Percent);
        Assert.Equal(Fullscreen.PresetName, back.Extras.Fullscreen.PresetName);
    }

    [Fact]
    public void Old_profile_without_extras_still_loads()
    {
        var back = JsonSerializer.Deserialize<OptProfile>("{\"Name\":\"旧方案\",\"Ids\":[\"game-mode\"]}");
        Assert.NotNull(back);
        Assert.Null(back.Extras);
    }

    [Fact]
    public void Profile_with_only_system_sections_is_valid_but_fully_empty_is_not()
    {
        var onlySystem = new OptProfile("只有系统设置", [], new ProfileExtras(null, null, null, null, null, Fullscreen));
        ProfileStore.ValidateImport(onlySystem);

        Assert.Throws<InvalidOperationException>(() => ProfileStore.ValidateImport(new OptProfile("空的", [], new ProfileExtras())));
        Assert.Throws<InvalidOperationException>(() => ProfileStore.ValidateImport(new OptProfile("空的", [])));
    }

    [Fact]
    public void Unknown_item_ids_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ProfileStore.ValidateImport(new OptProfile("坏方案", ["no-such-item"], null)));
    }

    [Fact]
    public void Apply_with_no_extras_reports_nothing()
    {
        Assert.Empty(ProfileApply.Run(null, null));
        Assert.Empty(ProfileApply.Run(new ProfileExtras(), null));
    }

    [Fact]
    public void Nvidia_section_is_skipped_when_the_selected_game_differs()
    {
        var steps = ProfileApply.Run(new ProfileExtras(null, null, null, Nvidia), "other.exe");
        var step = Assert.Single(steps);
        Assert.Equal("nvidia", step.Key);
        Assert.False(step.Ok);
    }

    [Fact]
    public void Fullscreen_section_does_not_report_when_absent()
    {
        // 没存全屏段就不该多出一条结果（真写入要改本机 settings.json，只做这侧的断言）。
        var steps = ProfileApply.Run(new ProfileExtras(), null);
        Assert.DoesNotContain(steps, s => s.Key == "fullscreen");
    }

    [Fact]
    public void Icc_section_refuses_a_profile_it_did_not_install()
    {
        var called = false;
        ProfileApply.IccApplierOverride = (_, _) => { called = true; return "x.icc"; };
        try
        {
            // 系统自带的 profile：名字不是本工具生成的，套上去会在别的机器上套错。
            var steps = ProfileApply.Run(new ProfileExtras(Icc: new ProfileIcc("sRGB IEC61966-2.1.icc")), null);
            var step = Assert.Single(steps);
            Assert.Equal("icc", step.Key);
            Assert.False(step.Ok);
            // 单测里没有 Application.Current，Str.T 拿不到资源会回 !Key!，所以只断言「有说明」不看措辞。
            Assert.False(string.IsNullOrWhiteSpace(step.Message));
            Assert.False(called);
        }
        finally
        {
            ProfileApply.IccApplierOverride = null;
        }
    }

    [Fact]
    public void Icc_section_reports_the_profile_that_actually_took_effect()
    {
        IccFilterPreset? applied = null;
        ProfileApply.IccApplierOverride = (preset, _) => { applied = preset; return IccProfileGenerator.FileNameFor(preset); };
        try
        {
            var steps = ProfileApply.Run(new ProfileExtras(Icc: Icc), null);
            var step = Assert.Single(steps);
            Assert.Equal("icc", step.Key);
            Assert.True(step.Ok);
            // 存的是名字，套的是预设：识别对了才可能成功。
            Assert.Equal(IccFilterPreset.Vivid, applied);
        }
        finally
        {
            ProfileApply.IccApplierOverride = null;
        }
    }

    [Fact]
    public void Vibrance_section_reports_a_driver_refusal_as_a_failure()
    {
        ProfileApply.VibranceApplierOverride = (_, _) => false;
        try
        {
            var steps = ProfileApply.Run(new ProfileExtras(Vibrance: Vibrance), null);
            var step = Assert.Single(steps);
            Assert.Equal("vibrance", step.Key);
            Assert.False(step.Ok);
        }
        finally
        {
            ProfileApply.VibranceApplierOverride = null;
        }
    }

    [Fact]
    public void Vibrance_section_reports_the_applied_percent()
    {
        var seen = -1;
        ProfileApply.VibranceApplierOverride = (percent, _) => { seen = percent; return true; };
        try
        {
            var steps = ProfileApply.Run(new ProfileExtras(Vibrance: Vibrance), null);
            var step = Assert.Single(steps);
            Assert.True(step.Ok);
            Assert.Equal(65, seen);
            Assert.False(string.IsNullOrWhiteSpace(step.Message));
        }
        finally
        {
            ProfileApply.VibranceApplierOverride = null;
        }
    }
}

