using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 目录锁守卫：catalog 的形状（有哪些项、哪些需要重启、分组与风险标记）
/// 必须与入库的 catalog.lock.json 一致。
///
/// 这样做的目的：以前条数是硬编码在测试里的（48），每扩一项就要改测试断言，
/// 测试从「守门」退化成「记账」。现在扩充目录必须显式更新锁文件，
/// diff 里能直接看出加了哪几项、有没有把某一项误标成需重启。
///
/// 更新方式：`pwsh -File tools/update-catalog-lock.ps1`（带环境变量跑本类，写回锁文件）。
/// </summary>
public class CatalogLockTests
{
    /// <summary>设置这个环境变量时，测试会把当前目录形状写回锁文件，而不是做比对。</summary>
    private const string WriteModeVariable = "FPS_TUNE_WRITE_CATALOG_LOCK";

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            if (File.Exists(Path.Combine(dir, "catalog", "catalog.json")))
                return dir;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar))!;
        }
        throw new InvalidOperationException("未定位到仓库根");
    }

    private static string LockPath => Path.Combine(RepoRoot(), "catalog", "catalog.lock.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    [Fact]
    public void Catalog_matches_its_lock_file()
    {
        var actual = CatalogLock.Describe(OptimizationCatalog.Items, OptimizationCatalog.CatalogVersion);

        if (Environment.GetEnvironmentVariable(WriteModeVariable) == "1")
        {
            File.WriteAllText(LockPath, JsonSerializer.Serialize(actual, Options) + "\n", new UTF8Encoding(false));
            return;
        }

        Assert.True(File.Exists(LockPath),
            "缺少 catalog/catalog.lock.json；先运行 tools/update-catalog-lock.ps1 生成。");

        var expected = JsonSerializer.Deserialize<CatalogLockFile>(File.ReadAllText(LockPath), Options);
        Assert.NotNull(expected);

        var diff = CatalogLock.Diff(expected!, actual);
        Assert.True(diff is null,
            "catalog 与 catalog.lock.json 不一致：" + diff +
            "。确认这些变化是有意的之后，运行 tools/update-catalog-lock.ps1 更新锁文件。");
    }

    [Fact]
    public void Fingerprint_ignores_text_but_not_structure()
    {
        var baseline = OptimizationCatalog.Items;
        Assert.Equal(CatalogLock.ComputeFingerprint(baseline), CatalogLock.ComputeFingerprint(baseline));

        // 改文案（名称/说明）不该让锁失效——否则每改一句提示都要更新锁文件。
        var renamed = baseline
            .Select(i => i.Id == baseline[0].Id ? i with { Name = i.Name + "（改名）" } : i)
            .ToList();
        Assert.Equal(CatalogLock.ComputeFingerprint(baseline), CatalogLock.ComputeFingerprint(renamed));

        // 改风险标记必须让锁失效。
        var flipped = baseline
            .Select(i => i.Id == baseline[0].Id ? i with { Reboot = !i.Reboot } : i)
            .ToList();
        Assert.NotEqual(CatalogLock.ComputeFingerprint(baseline), CatalogLock.ComputeFingerprint(flipped));
    }

    [Fact]
    public void Diff_reports_each_disagreement_in_words()
    {
        var actual = CatalogLock.Describe(OptimizationCatalog.Items, OptimizationCatalog.CatalogVersion);
        var expected = actual with
        {
            ItemCount = actual.ItemCount - 1,
            Fingerprint = new string('0', CatalogLockFile.FingerprintLength),
            RebootItems = actual.RebootItems.Where((_, index) => index != 0).ToList(),
        };

        var diff = CatalogLock.Diff(expected, actual);
        Assert.NotNull(diff);
        Assert.Contains("itemCount", diff);
        Assert.Contains("fingerprint", diff);
        Assert.Contains("new reboot items", diff);
    }
}
