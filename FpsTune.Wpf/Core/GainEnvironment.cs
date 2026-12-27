using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace FpsTune.Wpf.Core;

/// <summary>对照时本机的版本快照。未知值保持空，不将缺失当作升级。</summary>
public sealed record GainEnvironment(string? DriverVersion, string? GameVersion, string? SystemVersion)
{
    internal static Func<string?, GainEnvironment>? ReadOverride { get; set; }
    internal static GainEnvironment Read(string? gamePath) =>
        ReadOverride?.Invoke(gamePath) ?? new(ReadDriverVersion(), ReadGameVersion(gamePath), ReadSystemVersion());

    internal static string? ReadDriverVersion()
    {
        try { return DriverVersions(HardwareInfoService.QueryVideoControllers()); }
        catch { return null; }
    }

    // The archive describes the system. Never assign the first driver's version to a game.
    // Stable ordering uses local device IDs only in memory. No raw IDs enter the archive.
    internal static string? DriverVersions(IEnumerable<(string Name, string Pnp, string Driver)> devices)
    {
        var drivers = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, id, version) in devices)
        {
            if (HardwareInfoService.IsVirtualOrBasicGpu(name)) continue;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)
                || Clean(version) is not { } clean || !drivers.TryAdd(id, clean)) return null;
        }
        return Clean(string.Join(" + ", drivers.Values));
    }

    private static string? ReadGameVersion(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return Clean(info.FileVersion) ?? Clean(info.ProductVersion);
        }
        catch { return null; }
    }

    private static string? ReadSystemVersion()
    {
        try
        {
            var build = Environment.OSVersion.Version.Build;
            var revision = RegistryHelper.ReadValue(RegistryHive.LocalMachine,
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR");
            return build > 0 && revision is int and >= 0 ? FormattableString.Invariant($"{build}.{revision}") : null;
        }
        catch { return null; }
    }

    internal static string? Clean(string? input)
    {
        var text = input?.Trim();
        return text is { Length: > 0 and <= 64 } && text.Any(char.IsAsciiDigit)
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' or '+' or ',')
            ? text : null;
    }

    internal bool ChangedFrom(GainEnvironment? previous) =>
        previous is not null && (Changed(previous.DriverVersion, DriverVersion)
            || Changed(previous.GameVersion, GameVersion) || Changed(previous.SystemVersion, SystemVersion));

    internal static bool Changed(string? before, string? after) =>
        Clean(before) is { } oldVersion && Clean(after) is { } newVersion &&
        !StringComparer.OrdinalIgnoreCase.Equals(oldVersion, newVersion);
}
