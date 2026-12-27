using System.IO;
using System.Text.Json;

namespace FpsTune.Wpf.Services;

[Flags]
internal enum FilterChannel { None = 0, Gamma = 1, Icc = 2, Vibrance = 4 }

// Called under SystemMutationGate. A manual write in the middle of an automatic filter would
// otherwise capture the temporary state as its own baseline, even from another application instance.
internal static class FilterWriteGuard
{
    [ThreadStatic] private static Action<FilterChannel, bool>? _checkpoint;
    internal static readonly JsonSerializerOptions ReceiptJson = new() { AllowDuplicateProperties = false, MaxDepth = 16 };
    internal static bool IsAutomatic => _checkpoint is not null;
    internal static void Claim(FilterChannel channel) => _checkpoint?.Invoke(channel, true);
    internal static void Release(FilterChannel channel) => _checkpoint?.Invoke(channel, false);

    internal static T Automatic<T>(Func<T> operation, Action<FilterChannel, bool> checkpoint)
    {
        var prior = _checkpoint;
        _checkpoint = checkpoint;
        try { return operation(); }
        finally { _checkpoint = prior; }
    }

    internal static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static void RequireDesktop(string identity)
    {
        if (IsAutomatic) return;
        if (PerAppFilterExecution.Owns(identity) || FullscreenPendingStore.Load() is { } pending
            && StringComparer.OrdinalIgnoreCase.Equals(pending.Identity, identity))
            throw new InvalidOperationException(Str.T("Str.GuardFilterOwned"));
    }
}
