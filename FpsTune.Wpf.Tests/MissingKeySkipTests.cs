using FpsTune.Wpf.Core;
using Microsoft.Win32;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 「键本身不存在就别写」的守门。硬件/驱动没装的机器上，写进去只会造出一个空键，
/// 检测还会永远说「未达标」——用户看到的就是一个永远消不掉的红点。
/// 这里用注入的键存在性判断模拟两种机器，不碰真实注册表。
/// </summary>
[Collection("BackupService serial")]
public class MissingKeySkipTests
{
    private static OptimizationItemDefinition NvmeItem()
        => OptimizationCatalog.Items.First(i => i.Id == "nvme-idle-power-off");

    [Fact]
    public void Detect_reports_the_skip_instead_of_a_bare_not_optimized()
    {
        var previous = RegistryHelper.KeyExistsOverride;
        RegistryHelper.KeyExistsOverride = (_, _) => false;
        try
        {
            var state = DetectionService.GetItemState(NvmeItem(), null);

            Assert.False(state.Optimized);
            Assert.False(string.IsNullOrWhiteSpace(state.Current));
        }
        finally
        {
            RegistryHelper.KeyExistsOverride = previous;
        }
    }

    [Fact]
    public void Apply_skips_without_touching_the_registry()
    {
        var previousKey = RegistryHelper.KeyExistsOverride;
        var previousSet = RegistryHelper.SetOverride;
        var written = false;
        RegistryHelper.KeyExistsOverride = (_, _) => false;
        RegistryHelper.SetOverride = (_, _, _, _, _) => written = true;
        try
        {
            var result = NativeOptimizationEngine.ApplyOneForTest(NvmeItem());

            Assert.True(result.Skipped);
            Assert.False(result.Ok);
            Assert.False(written);
        }
        finally
        {
            RegistryHelper.KeyExistsOverride = previousKey;
            RegistryHelper.SetOverride = previousSet;
        }
    }

    [Fact]
    public void Apply_writes_normally_when_the_key_exists()
    {
        var previousKey = RegistryHelper.KeyExistsOverride;
        var previousSnapshot = RegistryHelper.SnapshotOverride;
        var previousSet = RegistryHelper.SetOverride;
        var written = new List<(RegistryHive Hive, string Path, string Name)>();
        RegistryHelper.KeyExistsOverride = (_, _) => true;
        RegistryHelper.SnapshotOverride = (_, _, _) => new RegistryHelper.Snapshot(false, null, RegistryValueKind.None);
        RegistryHelper.SetOverride = (hive, path, name, _, _) => written.Add((hive, path, name));
        try
        {
            var result = NativeOptimizationEngine.ApplyOneForTest(NvmeItem());

            Assert.False(result.Skipped);
            Assert.True(result.Ok);
            Assert.True(result.Changed);
            var hit = Assert.Single(written);
            Assert.Equal("IdlePowerMode", hit.Name);
        }
        finally
        {
            RegistryHelper.KeyExistsOverride = previousKey;
            RegistryHelper.SnapshotOverride = previousSnapshot;
            RegistryHelper.SetOverride = previousSet;
        }
    }
}
