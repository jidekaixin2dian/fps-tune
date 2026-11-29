using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// ICC 文件名反查预设。方案里只存名字，不存曲线参数——恢复时靠这一层把名字翻译回预设。
/// 认得出来的才算「本工具装的」，认不出来的（系统 profile）不参与跨机恢复。
/// </summary>
public class IccProfileNameTests
{
    [Theory]
    [InlineData("FpsTune-Vivid-v4.icc", IccFilterPreset.Vivid)]
    [InlineData("FpsTune-Muted.icc", IccFilterPreset.Muted)]
    [InlineData("FpsTune-NightGuard-v2.icc", IccFilterPreset.NightGuard)]
    [InlineData("fpstune-Cool-V4.ICC", IccFilterPreset.Cool)]
    public void Known_names_map_back_to_their_preset(string fileName, IccFilterPreset expected)
    {
        Assert.Equal(expected, IccProfileGenerator.PresetFromFileName(fileName));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sRGB IEC61966-2.1.icc")]
    [InlineData("FpsTune-NotAPreset-v4.icc")]
    [InlineData("FpsTune-Vivid.icm")]
    public void Everything_else_is_treated_as_foreign(string? fileName)
    {
        Assert.Null(IccProfileGenerator.PresetFromFileName(fileName));
    }

    [Fact]
    public void Generated_names_round_trip()
    {
        // 生成 → 反查 → 再生成，必须仍是同一个名字：否则方案存下来的名字下次认不出来。
        foreach (var preset in Enum.GetValues<IccFilterPreset>())
        {
            var name = IccProfileGenerator.FileNameFor(preset);
            Assert.Equal(preset, IccProfileGenerator.PresetFromFileName(name));
        }
    }
}
