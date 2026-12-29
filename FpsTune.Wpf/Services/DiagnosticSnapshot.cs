using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

internal sealed record DiagnosticSources(string Root)
{
    internal Func<MetricsSampler> CreateSampler { get; init; } = () => new MetricsSampler();
    internal Func<int> CatalogCount { get; init; } = () => OptimizationCatalog.ItemOrder.Count;
    internal Func<string, FileAttributes> ReadMetadata { get; init; } = File.GetAttributes;
}

/// <summary>
/// 每次导出独立拥有一个快照。各视图共用一次读数（包括失败），慢探针不重试，
/// 不跨导出缓存。只保留会话摘要，计数器在采样后立即释放。
/// </summary>
internal sealed class DiagnosticSnapshot(DiagnosticSources sources)
{
    internal string Root => sources.Root;
    internal DateTime GeneratedAt { get; } = DateTime.Now;
    internal bool IsAdmin { get; } = AdminHelper.IsAdministrator();
    internal string? GamePath { get; } = StateStore.LoadGamePath();
    internal Lazy<HardwareInfo> Hardware { get; } = new(HardwareInfoService.Get);
    internal Lazy<int> CatalogCount { get; } = new(sources.CatalogCount);
    internal Lazy<(MetricSample Sample, IReadOnlyDictionary<string, string> Reasons)> Metrics { get; } = new(() =>
    {
        using var sampler = sources.CreateSampler();
        return (sampler.SampleOnce(), sampler.UnavailableReasons);
    });
    internal Lazy<(IReadOnlyList<SessionHistoryEntry> Recent, int Unreadable)> Sessions { get; } =
        new(() => PerformanceSessionStore.ReadForDiagnostics(Path.Combine(sources.Root, "sessions")));
    internal Lazy<GainArchive> Gains { get; } =
        new(() => GainArchiveService.ReadForDiagnostics(Path.Combine(sources.Root, "gain-archive.json")));
    internal Lazy<List<AutoProfileEvent>> Events { get; } = new(AutoProfileActivityStore.Load);
    internal Lazy<OperationDiagnosticReport> Operations { get; } = new(() => OperationDiagnostics.Read(sources.Root));
    internal Lazy<object> Update { get; } = new(() => UpdateRecovery.DiagnosticSummary(sources.Root));
}
