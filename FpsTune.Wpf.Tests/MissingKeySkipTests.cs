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
            // 无 Application.Current 时 Str.T 返回 "!键名!"，所以这里断言键名而不是中文：
            // 删掉跳过分支后会返回另一条文案，这条断言会真的失败。
            Assert.Contains("TweakKeyMissing", state.Current);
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
        RegistryHelper.SnapshotOverride = (_, _, _) => written.Count == 0
            ? new(false, null, RegistryValueKind.None) : new(true, 0, RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (hive, path, name, value, kind) =>
        {
            Assert.Equal(0, value);
            Assert.Equal(RegistryValueKind.DWord, kind);
            written.Add((hive, path, name));
        };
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

    [Fact]
    public void ApplyAll_skips_before_asking_for_a_backup()
    {
        var previousKey = RegistryHelper.KeyExistsOverride;
        var backupRequests = 0;
        RegistryHelper.KeyExistsOverride = (_, _) => false;
        try
        {
            var results = NativeOptimizationEngine.ApplyAll(
                new[] { "nvme-idle-power-off" },
                null,
                beforeApply: _ => { backupRequests++; return Array.Empty<BackupRecord>(); });

            var single = Assert.Single(results);
            Assert.True(single.Skipped);
            Assert.False(single.Ok);
            // 跳过要发生在申请备份之前：否则备份页会留一条「可还原」记录，
            // 而那条改动其实从未发生，只能靠用户手动点一次还原才消失。
            Assert.Equal(0, backupRequests);
        }
        finally
        {
            RegistryHelper.KeyExistsOverride = previousKey;
        }
    }
}
