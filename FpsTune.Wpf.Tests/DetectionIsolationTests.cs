using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 检测的单项隔离：某一项读失败时只标这一项，不能连坐整批。
///
/// 背景：修复前 `Scan` 直接对每项调 `GetItemState`，没有任何保护，
/// 而 `RegistryHelper.ReadSnapshot` 也不捕异常——只要有一个键被 ACL 挡住
/// （或被安全软件拦下），`OpenSubKey`/`GetValueNames` 抛出的
/// SecurityException/UnauthorizedAccessException 会冒到 `Scan`，
/// 整页检测结果变成空白，用户看不到任何一项。
/// </summary>
public class DetectionIsolationTests
{
    [Fact]
    public void Failed_probe_returns_not_optimized_instead_of_throwing()
    {
        var def = OptimizationCatalog.Items[0];

        var state = DetectionService.GetItemStateSafe(def, null,
            (_, _) => throw new UnauthorizedAccessException(@"对注册表项 HKEY_LOCAL_MACHINE\SYSTEM 的访问被拒绝。"));

        // 关键：读不到时必须是「未达标」而不是「已达标」——否则用户会以为改过了。
        Assert.False(state.Optimized);
        Assert.False(string.IsNullOrWhiteSpace(state.Current));
    }

    [Fact]
    public void Failed_probe_message_does_not_leak_paths()
    {
        var def = OptimizationCatalog.Items[0];

        var state = DetectionService.GetItemStateSafe(def, null,
            (_, _) => throw new IOException(@"无法读取 C:\Users\Somebody\AppData\Local\FpsTune\settings.json"));

        Assert.DoesNotContain(@"C:\Users\Somebody", state.Current);
    }

    [Fact]
    public void Healthy_probe_passes_through_untouched()
    {
        var def = OptimizationCatalog.Items[0];

        var state = DetectionService.GetItemStateSafe(def, null, (_, _) => (true, "已开启"));

        Assert.True(state.Optimized);
        Assert.Equal("已开启", state.Current);
    }

    [Fact]
    public void Default_probe_is_the_real_detector()
    {
        // 不传 probe 时必须走真实检测（这里只验证不抛异常、返回有文本）。
        var def = OptimizationCatalog.Items.First(i => i.Id == "mouse-accel-off");
        var state = DetectionService.GetItemStateSafe(def, null);
        Assert.False(string.IsNullOrWhiteSpace(state.Current));
    }
}
