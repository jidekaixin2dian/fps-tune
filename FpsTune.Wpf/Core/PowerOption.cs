namespace FpsTune.Wpf.Core;

// The backup ID selects a fixed Windows setting; backup documents cannot choose a target.
internal sealed record PowerOption(string Setting, int Target, string? Group = null, int Maximum = 100)
{
    internal const string ProcessorGroup = "54533251-82be-4824-96c1-47b60b740d00";
    internal static bool TargetsPlan(string id) => id is "power-tuning" or "pcie-aspm-off" || Find(id) is not null;
    internal static PowerOption For(string id) => Find(id) ?? throw new InvalidOperationException("Unknown power setting.");
    private static PowerOption? Find(string id) => id switch
    {
        "cpu-epp-ac" => new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863", 0),
        "cpu-max-ac" => new("bc5038f7-23e0-4960-96da-33abaf5935ec", 100),
        "cpu-freq-unlock" => new("75b0ae3f-bce0-45a7-8c89-c9611c25e100", 0, Maximum: int.MaxValue),
        "cpu-pcore-sched" => new("93b8b6dc-0698-4d1c-9ee4-0644e900c85d", 2, Maximum: 5),
        "wifi-performance-ac" => new("12bbebe6-58d6-4636-95bb-3217ef867c1a", 0, "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1", 3),
        "disk-awake-ac" => new("6738e2c4-e8a5-4a42-b16a-e040e769756e", 0, "0012ee47-9041-4b5d-9b77-535fba8b1442", int.MaxValue),
        _ => null
    };
    internal int Read(string plan)
    {
        var value = NativePowerSettings.ReadAc(plan, Group ?? ProcessorGroup, Setting);
        if (value < 0 || value > Maximum) throw new InvalidOperationException("Invalid power value.");
        return value;
    }
    internal bool Set(string plan, int value, int? expected, Action<int, int>? saveIntent = null)
    {
        if (!Guid.TryParse(plan, out _) || value < 0 || value > Maximum)
            throw new InvalidOperationException("Invalid power target.");
        var current = Read(plan);
        if (current == value) return false;
        if (expected.HasValue && current != expected)
            throw new NativeOptimizationEngine.BeforeWriteConflict();
        if (saveIntent is not null)
        {
            // Apply to the captured scheme even if it has since become inactive.
            // The durable write itself can take time. Recheck the exact index.
            saveIntent(0, value);
            try
            {
                if (Read(plan) != current) throw new NativeOptimizationEngine.BeforeWriteConflict();
            }
            catch
            {
                saveIntent(0, current);
                throw new NativeOptimizationEngine.BeforeWriteConflict();
            }
        }
        var result = NativeSystem.Run("powercfg.exe", "-setacvalueindex", plan, Group ?? ProcessorGroup, Setting,
            value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!result.Success)
        {
            if (!result.Started) saveIntent?.Invoke(0, current);
            throw new NativeExecutionException(result);
        }
        if (string.Equals(NativePowerSettings.RequireActiveGuid(), plan, StringComparison.OrdinalIgnoreCase))
        {
            result = NativeSystem.Run("powercfg.exe", "-setactive", plan);
            if (result.ExitCode != 0) throw new NativeExecutionException(result, previousWrite: true);
        }
        if (Read(plan) != value) throw new NativeOptimizationEngine.ReadbackFailure();
        return true;
    }
}
