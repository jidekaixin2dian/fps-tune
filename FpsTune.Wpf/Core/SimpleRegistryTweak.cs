using System.IO;
using System.Text.Json.Serialization;
using FpsTune.Wpf.Services;
using Microsoft.Win32;

namespace FpsTune.Wpf.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SimpleRegistryTweak(string Root, string Path, string Name, string Kind, int Value,
    string AppliedMessageKey, bool KeyMustExist = false, int? ExistingMax = null)
{
    [JsonIgnore]
    internal RegistryHive Hive => Root switch
    {
        "HKCU" => RegistryHive.CurrentUser,
        "HKLM" => RegistryHive.LocalMachine,
        _ => throw new InvalidDataException(Str.T("Str.AssetUntrusted"))
    };

    internal static SimpleRegistryTweak? For(string id)
        => OptimizationCatalog.Items.FirstOrDefault(i => i.Id == id)?.Targets?.Single();

    internal void Validate(OptimizationItemDefinition item, HashSet<string> seen)
    {
        if (item.Kind != "registry" || Kind != "DWord" || item.Admin != (Hive == RegistryHive.LocalMachine) ||
            string.IsNullOrWhiteSpace(Path) || string.IsNullOrWhiteSpace(Name) || Name.Contains('\\') ||
            (Path + Name).IndexOfAny(['*', '?', '/', ':', '|', '\0']) >= 0 ||
            Path.Split('\\').Any(part => part is "" or "." or "..") ||
            !(Path.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase) ||
              Hive == RegistryHive.LocalMachine && Path.StartsWith(@"SYSTEM\CurrentControlSet\", StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrEmpty(AppliedMessageKey) || !AppliedMessageKey.StartsWith("Str.", StringComparison.Ordinal) ||
            ExistingMax is int max && (!KeyMustExist || max < 0 || Value < 0 || Value > max) ||
            item.ManualOnly && (ExistingMax is null || item.Default || item.Common || item.Admin) ||
            !seen.Add(Root + "|" + Path + "|" + Name))
            throw new InvalidDataException(Str.T("Str.AssetUntrusted"));
    }

    internal string? SkipReason()
    {
        if (KeyMustExist && !RegistryHelper.KeyExists(Hive, Path))
            return Str.T(ExistingMax is null ? "Str.TweakKeyMissing" : "Str.FixedNotSupported");
        if (ExistingMax is int max && (RegistryHelper.ReadSnapshot(Hive, Path, Name) is not
            { Existed: true, Kind: RegistryValueKind.DWord, Value: int value } || value < 0 || value > max))
            return Str.T("Str.FixedNotSupported");
        return null;
    }
}
