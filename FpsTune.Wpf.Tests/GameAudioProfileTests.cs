using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 三个调音旋钮到十段曲线的换算。这里全部是纯计算，不碰注册表、不碰声卡，
/// 所以能在任何机器上跑；真正写入 Equalizer APO 的验证在 <c>AudioEqualizer*</c> 那组测试里。
/// </summary>
public class GameAudioProfileTests
{
    private static readonly string DeviceId = Guid.NewGuid().ToString("D");

    [Fact]
    public void Neutral_tuning_returns_the_recommended_curve()
    {
        var result = GameAudioProfile.Compute(GameAudioTuning.Off);

        Assert.Equal(GameAudioProfile.Recommended, result.Gains);
        // 推荐曲线峰值 +3 dB，前级必须抵到 -3 才不会削波。
        Assert.Equal(-3, result.Preamp);
        Assert.Equal(0, result.WindCut);
        Assert.Equal(0, result.FootstepBoost);
        Assert.Equal(0, result.TamerHeadroom);
    }

    [Fact]
    public void Wind_noise_only_cuts_low_bands_and_leaves_the_rest_alone()
    {
        var off = GameAudioProfile.Compute(GameAudioTuning.Off);
        var windy = GameAudioProfile.Compute(new GameAudioTuning(WindNoise: 100));

        // 63 Hz 最多 -6 dB，125 Hz -4.5，31.5 Hz -4，250 Hz -2。
        Assert.Equal(off.Gains[1] - 6, windy.Gains[1]);
        Assert.Equal(off.Gains[2] - 4.5, windy.Gains[2]);
        Assert.Equal(off.Gains[0] - 4, windy.Gains[0]);
        Assert.Equal(off.Gains[3] - 2, windy.Gains[3]);
        // 中频以上一个格子都不许动：风噪处理不该把脚步一起压掉。
        for (var i = 4; i < off.Gains.Length; i++)
            Assert.Equal(off.Gains[i], windy.Gains[i]);
        Assert.Equal(6, windy.WindCut);
    }

    [Fact]
    public void Footstep_only_raises_presence_bands()
    {
        var off = GameAudioProfile.Compute(GameAudioTuning.Off);
        var steps = GameAudioProfile.Compute(new GameAudioTuning(Footstep: 100));

        Assert.Equal(off.Gains[5] + 2, steps.Gains[5]);
        Assert.Equal(off.Gains[6] + 3.5, steps.Gains[6]);
        Assert.Equal(off.Gains[7] + 3, steps.Gains[7]);
        Assert.Equal(off.Gains[8] + 1, steps.Gains[8]);
        // 低频一格不动：脚步增强不是「加低频」。
        Assert.Equal(off.Gains[1], steps.Gains[1]);
        Assert.Equal(3, steps.FootstepBoost);
        // 2 kHz 抬到 +6.5 dB 是整条曲线的峰值，前级必须抵到 -6.5 才不会削波。
        Assert.Equal(-6.5, steps.Preamp);
    }

    [Fact]
    public void Tamer_lowers_impact_bands_and_adds_preamp_headroom()
    {
        var off = GameAudioProfile.Compute(GameAudioTuning.Off);
        var tamed = GameAudioProfile.Compute(new GameAudioTuning(ExplosionTamer: 100));

        Assert.Equal(off.Gains[3] - 1.5, tamed.Gains[3]);
        Assert.Equal(off.Gains[4] - 2.5, tamed.Gains[4]);
        Assert.Equal(off.Gains[5] - 3, tamed.Gains[5]);
        Assert.Equal(off.Gains[6] - 2, tamed.Gains[6]);
        // 峰值仍是 +3（4 kHz 没被动），但前级还要再让 3 dB 出来吃瞬态。
        Assert.Equal(3, tamed.TamerHeadroom);
        Assert.True(tamed.Preamp <= off.Preamp - 2.9, $"前级应至少多让 3 dB，实际 {off.Preamp} → {tamed.Preamp}");
    }

    [Fact]
    public void All_three_at_max_still_produces_a_writable_curve()
    {
        var result = GameAudioProfile.Compute(new GameAudioTuning(100, 100, 100));

        // 三个旋钮互相抵消后，1 kHz 是 +1、2 kHz 是 +4.5，不该出现整条曲线被压平或顶到上限。
        Assert.Equal(1, result.Gains[5]);
        Assert.Equal(4.5, result.Gains[6]);
        Assert.Equal(6, result.Gains[7]);
        Assert.Contains(result.Gains, g => g > 0);
        Assert.All(result.Gains, g => Assert.InRange(g, -12, 12));
        Assert.InRange(result.Preamp, -24, 0);
        // 真正的验收标准：既有写入链路认这条曲线。
        new EqualizerSettings(DeviceId, result.Gains, result.Preamp).Validate();
    }

    [Fact]
    public void Out_of_range_and_NaN_input_is_clamped_instead_of_throwing()
    {
        var clamped = GameAudioProfile.Compute(new GameAudioTuning(-40, 500, double.NaN));
        var expected = GameAudioProfile.Compute(new GameAudioTuning(0, 100, 0));

        Assert.Equal(expected.Gains, clamped.Gains);
        Assert.Equal(expected.Preamp, clamped.Preamp);
        Assert.Equal(expected.WindCut, clamped.WindCut);
        Assert.Equal(expected.FootstepBoost, clamped.FootstepBoost);
    }

    [Fact]
    public void Every_gain_lands_on_a_half_decibel_step()
    {
        var result = GameAudioProfile.Compute(new GameAudioTuning(37, 63, 88));

        Assert.All(result.Gains, g => Assert.Equal(Math.Round(g * 2) / 2, g, 6));
        Assert.Equal(Math.Round(result.Preamp * 10) / 10, result.Preamp, 6);
    }
}

