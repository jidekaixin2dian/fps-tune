using System.IO;
using Microsoft.Win32;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

// Account preference deliberately lives outside installation and app-data directories.
// The installer neither owns nor removes this key; restoring app backups does not reset it.
internal sealed class CommunityPreferences(string keyPath = @"Software\FpsTune\Preferences",
    Func<bool>? readOverride = null, Action? writeOverride = null)
{
    private const string ValueName = "CommunityReminderDismissed";

    internal bool IsSuppressed
    {
        get
        {
            if (readOverride is not null) return readOverride();
            try
            {
                return RegistryHelper.ReadSnapshot(RegistryHive.CurrentUser, keyPath, ValueName)
                    is { Kind: RegistryValueKind.DWord, Value: 1 };
            }
            catch { return false; }
        }
    }

    internal void Suppress()
    {
        if (writeOverride is not null) { writeOverride(); return; }
        RegistryHelper.SetValue(RegistryHive.CurrentUser, keyPath, ValueName, 1, RegistryValueKind.DWord);
        if (!IsSuppressed)
            throw new IOException("Community preference could not be verified.");
    }
}
