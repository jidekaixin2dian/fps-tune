using System.Security.Cryptography;
using System.Text;

namespace FpsTune.Wpf.Core;

/// <summary>
/// `catalog/catalog.lock.json` 的形状。
///
/// 为什么要这份文件：目录条目数以前是硬编码在测试里的（`Assert.Equal(48, ids.Count)`），
/// 每加一项就要改测试、改 README、改发布说明，测试从「守门」退化成「记账」。
/// 改成锁文件后，目录的「当前形状」是一份入库、可 diff 的契约：
/// 想改目录，就必须显式更新锁文件，diff 里一眼能看出加了什么、哪个项变成了需重启。
/// </summary>
public sealed record CatalogLockFile(
    int CatalogVersion,
    int ItemCount,
    IReadOnlyList<string> RebootItems,
    string Fingerprint)
{
    /// <summary>指纹只覆盖结构与风险属性，不含文案——改文案不该逼着人更新锁文件。</summary>
    public const int FingerprintLength = 16;
}

public static class CatalogLock
{
    /// <summary>
    /// 计算目录指纹：每项取 id/kind/group/admin/reboot/default/common，
    /// 按 id 序数排序后逐行拼接，再取 SHA-256 前 16 位十六进制。
    /// 任何「加项、删项、换分组、改风险标记」都会变；改文案不会。
    /// </summary>
    public static string ComputeFingerprint(IEnumerable<OptimizationItemDefinition> items)
    {
        var lines = items
            .Select(i => string.Join('|',
                i.Id,
                i.Kind,
                i.Group,
                i.Admin ? "1" : "0",
                i.Reboot ? "1" : "0",
                i.Default ? "1" : "0",
                i.Common ? "1" : "0",
                i.ManualOnly ? "1" : "0",
                i.Targets is [var t] ? FormattableString.Invariant($"{t.Root}|{t.Path}|{t.Name}|{t.Kind}|{t.Value}|{t.KeyMustExist}|{t.ExistingMax}") : ""))
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();

        var payload = string.Join("\n", lines);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..CatalogLockFile.FingerprintLength].ToLowerInvariant();
    }

    /// <summary>把当前内存里的目录「按锁文件的形式」描述出来，用于与入库的锁文件比对。</summary>
    public static CatalogLockFile Describe(IEnumerable<OptimizationItemDefinition> items, int catalogVersion)
    {
        var list = items.ToList();
        return new CatalogLockFile(
            catalogVersion,
            list.Count,
            list.Where(i => i.Reboot)
                .Select(i => i.Id)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList(),
            ComputeFingerprint(list));
    }

    /// <summary>
    /// 比对锁文件与当前目录。返回 null 表示一致；否则返回一句可直接贴进失败信息的差异描述。
    /// 差异逐项列出而不是只给「不一致」——否则没人知道是加了一项还是改了一个标记。
    /// 这里的措辞是给开发者看的诊断信息（只出现在测试失败信息里，不进界面），
    /// 所以用英文，避免与「界面文案必须走资源」的棘轮规则混淆。
    /// </summary>
    public static string? Diff(CatalogLockFile expected, CatalogLockFile actual)
    {
        var problems = new List<string>();

        if (expected.CatalogVersion != actual.CatalogVersion)
            problems.Add($"catalogVersion {expected.CatalogVersion} -> {actual.CatalogVersion}");
        if (expected.ItemCount != actual.ItemCount)
            problems.Add($"itemCount {expected.ItemCount} -> {actual.ItemCount}");
        if (!string.Equals(expected.Fingerprint, actual.Fingerprint, StringComparison.Ordinal))
            problems.Add($"fingerprint {expected.Fingerprint} -> {actual.Fingerprint}");

        var expectedReboot = expected.RebootItems ?? Array.Empty<string>();
        var actualReboot = actual.RebootItems ?? Array.Empty<string>();
        var added = actualReboot.Except(expectedReboot, StringComparer.Ordinal).ToList();
        var removed = expectedReboot.Except(actualReboot, StringComparer.Ordinal).ToList();
        if (added.Count > 0)
            problems.Add("new reboot items: " + string.Join(", ", added));
        if (removed.Count > 0)
            problems.Add("no longer need reboot: " + string.Join(", ", removed));

        return problems.Count == 0 ? null : string.Join("; ", problems);
    }
}
