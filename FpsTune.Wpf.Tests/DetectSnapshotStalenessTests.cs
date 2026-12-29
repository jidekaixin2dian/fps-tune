using System.Text.Json.Nodes;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>只有当前目录下的完整检测结果才能参与推荐和计数。</summary>
[Collection("BackupService serial")]
public class DetectSnapshotStalenessTests
{
    private static string CurrentFingerprint()
        => CatalogLock.ComputeFingerprint(OptimizationCatalog.Items);

    [Fact]
    public void Missing_meta_fingerprint_or_wrong_catalog_version_requires_detection()
    {
        Assert.True(StateStore.IsDetectSnapshotOutdated(new StateStore.DetectMeta(DateTime.Now, 1234)));
        Assert.True(StateStore.IsDetectSnapshotOutdated(null));
        var meta = StateStore.CurrentDetectMeta(DateTime.Now, 10);
        Assert.True(StateStore.IsDetectSnapshotOutdated(meta with { CatalogVersion = meta.CatalogVersion - 1 }));
        Assert.True(StateStore.IsDetectSnapshotOutdated(meta with { CatalogFingerprint = null }));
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
    public void Saved_detection_and_diagnostic_counts_use_verified_metadata_without_unrelated_live_probes()
    {
        var root = Directory.CreateTempSubdirectory("fpstune-detect-meta-");
        var previous = StateStore.BaseDirOverride;
        var oldProbe = NativePowerOverlay.SupportedOverride;
        try
        {
            StateStore.BaseDirOverride = root.FullName;
            NativePowerOverlay.SupportedOverride = () => true;
            OptimizationCatalog.Invalidate();
            var savedFingerprint = CurrentFingerprint();
            var rows = new JsonArray();
            foreach (var id in OptimizationCatalog.ItemOrder)
                rows.Add(new JsonObject { ["id"] = id, ["name"] = "legacy", ["optimized"] = true });
            var snapshot = new JsonObject { ["gamePath"] = null, ["items"] = rows };
            StateStore.SaveDetect(snapshot);
            StateStore.SaveDetectMeta(DateTime.Now, 42);

            NativePowerOverlay.SupportedOverride = () => throw new IOException("independent probe");
            OptimizationCatalog.Invalidate();
            var meta = StateStore.CurrentDetectMeta(DateTime.Now, 51);
            Assert.Equal(savedFingerprint, meta.CatalogFingerprint);
            Assert.Equal(rows.Count, new DiagnosticSources(root.FullName).CatalogCount());
            var read = StateStore.LoadCurrentDetection(null);
            Assert.NotNull(read);
            Assert.Equal(42, read.Meta.ElapsedMs);
            Assert.False(read.Items.Single(i => i.Id == MemoryCompression.Id).Optimized);
            Assert.True(StateStore.IsDetectSnapshotOutdated(meta with { CatalogFingerprint = "invalid" }));
            rows[0]!["id"] = "not-in-the-catalog";
            StateStore.SaveDetect(snapshot);
            Assert.Null(StateStore.LoadCurrentDetection(null));
            Assert.Throws<IOException>(() => OptimizationCatalog.Items);
        }
        finally
        {
            NativePowerOverlay.SupportedOverride = oldProbe;
            OptimizationCatalog.Invalidate();
            StateStore.BaseDirOverride = previous;
            root.Delete(true);
        }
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
