using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class TrayMemoryTrimTests
{
    [Fact]
    public void Trim_skips_when_recording_is_active()
    {
        var called = 0;
        MemoryTrimService.TrimWorkingSetOverride = () => called++;
        try
        {
            Assert.False(MemoryTrimService.TryTrimForTray(isRecording: true));
            Assert.Equal(0, called);
        }
        finally
        {
            MemoryTrimService.TrimWorkingSetOverride = null;
        }
    }

    [Fact]
    public void Trim_runs_when_idle_in_tray()
    {
        var called = 0;
        MemoryTrimService.TrimWorkingSetOverride = () => called++;
        try
        {
            Assert.True(MemoryTrimService.TryTrimForTray(isRecording: false));
            Assert.Equal(1, called);
        }
        finally
        {
            MemoryTrimService.TrimWorkingSetOverride = null;
        }
    }

    [Fact]
    public void Cancelled_tray_trim_does_not_touch_the_working_set()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var called = 0;
        MemoryTrimService.TrimWorkingSetOverride = () => called++;
        try
        {
            Assert.False(MemoryTrimService.TryTrimForTray(token: cancellation.Token));
            Assert.Equal(0, called);
        }
        finally { MemoryTrimService.TrimWorkingSetOverride = null; }
    }

    [Fact]
    public void Native_working_set_trim_succeeds_on_current_process()
    {
        MemoryTrimService.TrimWorkingSetOverride = null;
        var before = MemoryTrimService.CurrentWorkingSetBytes();
        Assert.True(before > 0);
        Assert.True(MemoryTrimService.TryTrimForTray(isRecording: false));
        var after = MemoryTrimService.CurrentWorkingSetBytes();
        Assert.True(after > 0);
    }
}
