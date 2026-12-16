using FpsTune.Wpf.Core;
using Microsoft.Win32;

namespace FpsTune.Wpf.Services;

internal enum SecureBootReading { Enabled, Disabled, Missing, Unreadable }
internal sealed record TuningSystemItem(string Id, string Title, string Detail, bool Ready);
internal sealed record TuningSystemChecks(int? RefreshHz, IReadOnlyList<TuningSystemItem> Items, CpuTuningChecks? Cpu,
    string? PressureHint = null);

internal sealed record CpuTuningChecks(bool? OnAc, int? MaxPercent, int? MaxMhz, bool? Hybrid, int? Policy, SecureBootReading Boot, string? PlanGuid = null)
{
    internal IEnumerable<string> Suggestions()
    {
        if (OnAc != true) yield break;
        if (MaxPercent is >= 0 and < 100) yield return "cpu-max-ac";
        if (MaxMhz is > 0) yield return "cpu-freq-unlock";
        if (Hybrid == true && Policy is 0 or 3 or 4 or 5) yield return "cpu-pcore-sched";
    }

    internal string PowerSummary => Str.T(OnAc switch
    {
        true => "Str.TunePlugged", false => "Str.TuneBattery", _ => "Str.TunePowerUnknown"
    });

    internal string FrequencySummary => Str.T("Str.TuneCpuCaps",
        MaxPercent is >= 0 and <= 100 ? MaxPercent + "%" : Str.T("Str.TuningUnknown"),
        MaxMhz switch { 0 => Str.T("Str.TuneCpuNoLimit"), > 0 => MaxMhz + " MHz", _ => Str.T("Str.TuningUnknown") });

    internal string HybridSummary => Hybrid switch
    {
        false => Str.T("Str.TuneUniform"),
        null => Str.T("Str.TuneTopologyUnknown"),
        true => Str.T("Str.TuneHybridPolicy", Str.T(Policy switch
        {
            0 => "Str.TuneCpuAll", 1 => "Str.TuneCpuFast", 2 => "Str.TuneCpuPreferFast",
            3 => "Str.TuneCpuSmall", 4 => "Str.TuneCpuPreferSmall", 5 => "Str.TuneCpuAuto", _ => "Str.TuningUnknown"
        }))
    };

    internal string SecureBootSummary => Str.T(Boot switch
    {
        SecureBootReading.Enabled => "Str.TuneBootOn", SecureBootReading.Disabled => "Str.TuneBootOff",
        SecureBootReading.Missing => "Str.TuneBootMissing", _ => "Str.TuneBootUnavailable"
    });
}

internal static class GameTuningChecks
{
    internal const string Help = "https://support.riotgames.com/en-us/riot/performance/vanguard-error-codes";
    internal static Func<string, CompetitiveGame, TuningSystemChecks>? ReadOverride { get; set; }

    internal static SecureBootReading ReadSecureBoot()
    {
        try
        {
            var state = RegistryHelper.ReadSnapshot(RegistryHive.LocalMachine,
                @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled");
            return state switch
            {
                { Existed: false } => SecureBootReading.Missing,
                { Kind: RegistryValueKind.DWord, Value: 1 } => SecureBootReading.Enabled,
                { Kind: RegistryValueKind.DWord, Value: 0 } => SecureBootReading.Disabled,
                _ => SecureBootReading.Unreadable
            };
        }
        catch { return SecureBootReading.Unreadable; }
    }

    internal static TuningSystemChecks Read(string path, CompetitiveGame game)
    {
        if (ReadOverride is not null) return ReadOverride(path, game);
        var rows = new List<TuningSystemItem>();
        var catalog = OptimizationCatalog.Items.ToDictionary(i => i.Id);
        foreach (var id in new[] { "game-mode", "gpu-pref", "dvr-off" })
        {
            var item = catalog[id];
            var current = DetectionService.GetItemStateSafe(item, path);
            rows.Add(new(id, item.DisplayName, Str.T(id switch
            {
                "game-mode" => "Str.TuneGameMode", "gpu-pref" => "Str.TuneGpuPreference", _ => "Str.TuneRecording"
            }), current.Optimized));
        }

        CpuTuningChecks? cpu = null;
        if (game == CompetitiveGame.Valorant)
        {
            var (percent, max, hybrid, policy, plan) = BottleneckDiagnostics.ReadGameCpu();
            cpu = new(HardwareInfoService.OnAcPower(), percent, max, hybrid, policy, ReadSecureBoot(), plan);
            foreach (var id in cpu.Suggestions())
                if (catalog[id].Available)
                    rows.Add(new(id, catalog[id].DisplayName, Str.T(id switch
                    {
                        "cpu-max-ac" => "Str.TuneMaxPercent", "cpu-freq-unlock" => "Str.TuneMaxFreq",
                        _ => "Str.TunePcores"
                    }), false));
        }
        return new(DetectionService.PrimaryDisplayHz(), rows, cpu,
            game == CompetitiveGame.DeltaForce ? new GamePreparationService().ReadPressureHint(path) : null);
    }

    internal static string Explain(string key, CompetitiveGame game, GameVideoConfig config)
    {
        if (!config.Values.TryGetValue(key, out var value)) return Str.T("Str.TuneCheckMenu");
        return Str.T(key switch
        {
            "width" or "height" => "Str.TuneResolutionHint",
            "mode" => "Str.TuneModeHint",
            "vsync" => value == "1" ? "Str.TuneSyncOn" : "Str.TuneSyncOff",
            "fps" => game == CompetitiveGame.Valorant ? "Str.TuneMatchHint" : "Str.TuneCapHint",
            "alwaysOn" or "always" => "Str.TuneAlwaysHint",
            "menu" or "menuOn" => "Str.TuneMenuHint",
            "background" or "backgroundOn" => "Str.TuneBackgroundHint",
            "render" => "Str.TuneScaleHint",
            "shadow" => "Str.TuneShadowHint",
            "texture" => "Str.TuneTextureHint",
            "effects" or "post" => "Str.TuneEffectsHint",
            "aa" => "Str.TuneAaHint",
            _ => "Str.TuneRefreshHint"
        });
    }
}
