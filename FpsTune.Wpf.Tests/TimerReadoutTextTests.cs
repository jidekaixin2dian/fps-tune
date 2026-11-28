using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

// 计时器状态的两层显示：状态映射错了比文案写错更难发现（界面只是少了一句），
// 所以这里锁住四个状态到 TimerState 的映射，文案细节交给真渲染用例。
public sealed class TimerReadoutTextTests
{
    [Fact]
    public void Off_state_reports_off()
    {
        var readout = TimerReadoutText.Describe(TimerState.Off, "game", 1.0);
        Assert.Equal(TimerState.Off, readout.State);
        Assert.NotEqual(readout.Headline, readout.Detail);
    }

    [Fact]
    public void Active_state_stays_active_with_or_without_game_name()
    {
        Assert.Equal(TimerState.Active, TimerReadoutText.Describe(TimerState.Active, "三角洲", 0.5).State);
        Assert.Equal(TimerState.Active, TimerReadoutText.Describe(TimerState.Active, "  ", 0.5).State);
        Assert.Equal(TimerState.Active, TimerReadoutText.Describe(TimerState.Active, null, null).State);
    }

    [Fact]
    public void Idle_state_reports_idle()
    {
        Assert.Equal(TimerState.Idle, TimerReadoutText.Describe(TimerState.Idle, null, 15.6).State);
    }

    [Fact]
    public void Unknown_state_reports_unknown_even_with_data()
    {
        var readout = TimerReadoutText.Describe(TimerState.Unknown, "三角洲", 0.5);
        Assert.Equal(TimerState.Unknown, readout.State);
        Assert.NotEqual(readout.Headline, readout.Detail);
    }

    [Fact]
    public void Default_precision_is_windows_timer_resolution()
    {
        // 次句里写的「系统默认约 X 毫秒」必须与这个常量一致，否则两层显示会自相矛盾。
        Assert.InRange(TimerReadoutText.DefaultMilliseconds, 15.6, 15.7);
    }
}
