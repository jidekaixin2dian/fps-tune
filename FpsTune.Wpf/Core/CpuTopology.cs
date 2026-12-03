using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace FpsTune.Wpf.Core;

/// <summary>
/// CPU 拓扑：按逻辑处理器的效率等级划分掩码。Windows 将性能更高的核心分配到更高的等级。
/// 同构 CPU（全部同等级）不产生隔离掩码，调用方退化为仅降优先级。
/// </summary>
internal static class CpuTopology
{
    internal static Func<ushort[]>? EfficiencyClassesOverride { get; set; }

    /// <summary>每个逻辑处理器的效率等级；检测失败返回空数组（按同构处理）。</summary>
    internal static ushort[] EfficiencyClasses()
    {
        if (EfficiencyClassesOverride is not null) return EfficiencyClassesOverride();
        try { return ParseCoreClasses(); }
        catch { return []; }
    }

    internal static bool? HasHybridCores()
    {
        var classes = EfficiencyClasses();
        return classes.Length == 0 ? null : classes.Any(level => level != classes[0]);
    }

    /// <summary>
    /// 把效率等级划分成游戏核与后台核掩码。
    /// 异构（≥2 级）：游戏=最高性能档，后台=其余；同构：后台掩码为 0（不隔离亲和性）。
    /// </summary>
    public static (nuint GameMask, nuint BackgroundMask) SplitMasks(ushort[] classes)
    {
        var total = Math.Max(1, classes.Length);
        nuint all = total >= 8 * IntPtr.Size ? nuint.MaxValue : ((nuint)1 << total) - 1;
        if (total > 8 * IntPtr.Size || classes.Length == 0 || classes.Distinct().Count() <= 1)
            return (all, 0);
        var fastest = classes.Max();
        nuint game = 0, background = 0;
        for (var i = 0; i < classes.Length; i++)
        {
            var bit = (nuint)1 << i;
            if (classes[i] == fastest) game |= bit;
            else background |= bit;
        }
        return (game, background);
    }

    /// <summary>
    /// GetLogicalProcessorInformationEx(RelationProcessorCore) 手工解析：
    /// 64 位条目包含 8 字节头。紧随其后的 PROCESSOR_RELATIONSHIP 中，GroupMask 从相对偏移 24 开始。
    /// </summary>
    private static ushort[] ParseCoreClasses()
    {
        const uint relationProcessorCore = 0;
        if (!Environment.Is64BitProcess) return [];
        var length = 0u;
        _ = GetLogicalProcessorInformationEx(relationProcessorCore, null, ref length);
        if (length == 0) return [];
        var buffer = new byte[length];
        return GetLogicalProcessorInformationEx(relationProcessorCore, buffer, ref length)
            ? ParseCoreClasses(buffer.AsSpan(0, (int)length), Environment.ProcessorCount) : [];
    }

    internal static ushort[] ParseCoreClasses(ReadOnlySpan<byte> entries, int processorCount)
    {
        if (processorCount is < 1 or > 64) return [];
        var classes = new ushort[processorCount];
        var all = processorCount == 64 ? ulong.MaxValue : (1UL << processorCount) - 1;
        ulong seen = 0;
        while (!entries.IsEmpty)
        {
            if (entries.Length < 48 || BinaryPrimitives.ReadUInt32LittleEndian(entries) != 0) return [];
            var size = BinaryPrimitives.ReadInt32LittleEndian(entries[4..]);
            var groupCount = BinaryPrimitives.ReadUInt16LittleEndian(entries[30..]);
            var groupNumber = BinaryPrimitives.ReadUInt16LittleEndian(entries[40..]);
            var mask = BinaryPrimitives.ReadUInt64LittleEndian(entries[32..]);
            if (size < 48 || size > entries.Length || groupCount != 1 || groupNumber != 0
                || mask == 0 || (mask & (seen | ~all)) != 0) return [];
            seen |= mask;
            for (var bits = mask; bits != 0; bits &= bits - 1)
                classes[BitOperations.TrailingZeroCount(bits)] = entries[9];
            entries = entries[size..];
        }
        return seen == all ? classes : [];
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(uint relationship, [Out] byte[]? buffer, ref uint returnedLength);
}
