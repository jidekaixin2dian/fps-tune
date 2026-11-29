using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 检测快照的「过期」判定：目录改过（加/删优化项）之后，页面上「已达标 17/42」
/// 的分母会一直是老数字。以前没有任何地方能判断这件事，用户只能把离开的项当成 bug。
/// 现在元数据里记目录指纹，跟当前目录对不上就在状态行加一句「重新检测一次」。
/// </summary>
[Collection("BackupService serial")]
public class DetectSnapshotStalenessTests
{
    private static string CurrentFingerprint()
        => CatalogLock.ComputeFingerprint(OptimizationCatalog.Items);

    [Fact]
    public void Meta_without_fingerprint_is_not_flagged()
    {
        // 升级前的旧文件没记指纹：无法判断，宁可不提示，也不每次打开都吵一遍。
        Assert.False(StateStore.IsDetectSnapshotOutdated(new StateStore.DetectMeta(DateTime.Now, 1234)));
        Assert.False(StateStore.IsDetectSnapshotOutdated(null));
    }

    [Fact]
    public void Meta_from_current_catalog_is_current()
    {
        var meta = new StateStore.DetectMeta(
            DateTime.Now, 900, OptimizationCatalog.CatalogVersion, CurrentFingerprint(), OptimizationCatalog.Items.Count);

        Assert.False(StateStore.IsDetectSnapshotOutdated(meta));
    }

    [Fact]
    public void Item_count_change_marks_snapshot_outdated()
    {
        var meta = new StateStore.DetectMeta(
            DateTime.Now, 900, OptimizationCatalog.CatalogVersion, CurrentFingerprint(), OptimizationCatalog.Items.Count - 1);

        Assert.True(StateStore.IsDetectSnapshotOutdated(meta));
    }

    [Fact]
    public void Different_fingerprint_marks_snapshot_outdated()
    {
        // 条数不变也可能过期：删一项再加一项，或者把某个 reboot 标记改了。
        var meta = new StateStore.DetectMeta(
            DateTime.Now, 900, OptimizationCatalog.CatalogVersion, new string('a', CatalogLockFile.FingerprintLength),
            OptimizationCatalog.Items.Count);

        Assert.True(StateStore.IsDetectSnapshotOutdated(meta));
    }

    [Fact]
    public void SaveDetectMeta_records_catalog_shape()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-meta-" + Guid.NewGuid().ToString("N"));
        var previous = StateStore.BaseDirOverride;
        StateStore.BaseDirOverride = dir;
        try
        {
            StateStore.SaveDetectMeta(DateTime.Now, 4321);
            var meta = StateStore.LoadDetectMeta();

            Assert.NotNull(meta);
            Assert.Equal(4321, meta!.ElapsedMs);
            Assert.Equal(OptimizationCatalog.Items.Count, meta.ItemCount);
            Assert.Equal(CurrentFingerprint(), meta.CatalogFingerprint);
            Assert.Equal(OptimizationCatalog.CatalogVersion, meta.CatalogVersion);
            Assert.False(StateStore.IsDetectSnapshotOutdated(meta));
        }
        finally
        {
            StateStore.BaseDirOverride = previous;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
