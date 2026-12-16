using System.IO;
using System.Management;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

// Use the same static CIM methods as Windows' MMAgent module. No guessed registry value.
internal static class MemoryCompression
{
    internal const string Id = "mem-compress-off";
    internal const string Kind = "memory-compression";
    private const string AgentPath = @"root\Microsoft\Windows\PS_MMAgent:PS_MMAgent";
    internal static Func<bool>? ReadOverride { get; set; }
    internal static Action<bool>? WriteOverride { get; set; }

    internal static (bool Optimized, string Current) Detect()
    {
        if (ReadOverride is null && !AdminHelper.IsAdministrator())
            return (false, Str.T("Str.CompressionAdmin"));
        try
        {
            var enabled = Read();
            return (!enabled, Str.T(enabled ? "Str.CompressionOn" : "Str.CompressionOff"));
        }
        catch (Exception ex)
        {
            return (false, OptimizationFailureText.Describe(ex));
        }
    }

    internal static string State() => Read() ? "on" : "off";

    private static bool Read()
    {
        if (ReadOverride is not null) return ReadOverride();
        using var result = Invoke("Get");
        using var output = result["cmdletOutput"] as ManagementBaseObject;
        return output?["MemoryCompression"] is bool enabled
            ? enabled : throw new InvalidDataException(Str.T("Str.MemoryCompressionUnavailable"));
    }

    private static ManagementBaseObject Invoke(string method)
    {
        if (!AdminHelper.IsAdministrator()) throw new UnauthorizedAccessException();
        try
        {
            using var agent = new ManagementClass(AgentPath);
            using var args = method == "Get" ? null : agent.GetMethodParameters(method);
            if (args is not null) args["MemoryCompression"] = true;
            var result = agent.InvokeMethod(method, args, null);
            if (result?["ReturnValue"] is uint code && code == 0) return result;
            result?.Dispose();
            throw new IOException(Str.T(method == "Get" ? "Str.MemoryCompressionUnavailable" : "Str.CompressionWriteFailed"));
        }
        catch (ManagementException ex)
        {
            throw new InvalidOperationException(Str.T(method == "Get" ? "Str.MemoryCompressionUnavailable" : "Str.CompressionWriteFailed"), ex);
        }
    }

    internal static (bool Ok, bool Changed, bool Skipped, string Message) Disable(BackupRecord? original)
    {
        if (original is not { Id: Id, Kind: Kind, OldState: "on" or "off" })
            throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        if (State() != original.OldState) throw new InvalidOperationException(Str.T("Str.BackupTargetChanged"));
        if (original.OldState == "off") return (true, false, false, Str.T("Str.TweakAlreadyDone"));
        SetAndVerify(false);
        return (true, true, false, Str.T("Str.CompressionChanged"));
    }

    internal static void Restore(BackupRecord record)
    {
        if (record.OldState is not ("on" or "off")) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        if (State() != record.OldState) SetAndVerify(record.OldState == "on");
    }

    private static void SetAndVerify(bool enabled)
    {
        if (WriteOverride is not null) WriteOverride(enabled);
        else
        {
            using var result = Invoke(enabled ? "Enable" : "Disable");
        }
        if (Read() != enabled) throw new IOException(Str.T("Str.CompressionMismatch"));
    }
}
