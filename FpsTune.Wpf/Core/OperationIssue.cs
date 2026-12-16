using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Core;

[JsonConverter(typeof(JsonStringEnumConverter<FailureKind>))]
internal enum FailureKind
{
    Cancelled, Permission, MissingPath, Dependency, Launch, Timeout, Exit, Receipt,
    Backup, Sensitive, Readback, TargetChanged, Integrity, Unsupported, Unknown
}

[JsonConverter(typeof(JsonStringEnumConverter<WriteState>))]
internal enum WriteState { None, Confirmed, Uncertain }

internal sealed record OperationIssue(string Stage, FailureKind Cause, WriteState Write, int? NativeStatus = null)
{
    internal string Advice => Str.T(Write == WriteState.Uncertain ? "Str.RecheckBackup" : Cause switch
    {
        FailureKind.Cancelled => "Str.ActionCancelled",
        FailureKind.Permission => "Str.OptFailNeedAdmin",
        FailureKind.MissingPath => "Str.OptFailMissing",
        FailureKind.Dependency => "Str.ActionDependency",
        FailureKind.Launch => "Str.ActionLaunch",
        FailureKind.Timeout => "Str.ActionTimeout",
        FailureKind.Exit => "Str.ActionExit",
        FailureKind.Receipt => "Str.ActionReceipt",
        FailureKind.Backup => "Str.ActionBackup",
        FailureKind.Sensitive => "Str.RecoverySensitiveValue",
        FailureKind.Readback => "Str.FixedReadFailed",
        FailureKind.TargetChanged => "Str.BackupTargetChanged",
        FailureKind.Integrity => "Str.AssetUntrusted",
        FailureKind.Unsupported => "Str.OptFailUnsupported",
        _ => "Str.OptFailUnknown"
    });

    internal static FailureKind ExitKind(int status) => status switch
    {
        1223 => FailureKind.Cancelled,
        5 or 740 => FailureKind.Permission,
        unchecked((int)0xc0000135) or unchecked((int)0xc000007b) or unchecked((int)0xc0000139) => FailureKind.Dependency,
        _ => FailureKind.Exit
    };

    internal static OperationIssue From(Exception error, string stage, bool mayHaveWritten = false)
    {
        var cause = error switch
        {
            NativeExecutionException e => e.Kind,
            OperationCanceledException or Win32Exception { NativeErrorCode: 1223 } => FailureKind.Cancelled,
            UnauthorizedAccessException or System.Security.SecurityException or Win32Exception { NativeErrorCode: 5 or 740 } => FailureKind.Permission,
            FileNotFoundException or DirectoryNotFoundException or Win32Exception { NativeErrorCode: 2 or 3 } => FailureKind.MissingPath,
            DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or
                Win32Exception { NativeErrorCode: 126 or 127 or 193 or 216 or 14001 } => FailureKind.Dependency,
            TimeoutException or Win32Exception { NativeErrorCode: 1460 } => FailureKind.Timeout,
            SensitiveBackupException => FailureKind.Sensitive,
            NativeOptimizationEngine.BeforeWriteConflict or BackupCompatibilityException => FailureKind.TargetChanged,
            NativeOptimizationEngine.ReadbackFailure => FailureKind.Readback,
            AssetIntegrityException => FailureKind.Integrity,
            JsonException => FailureKind.Receipt,
            NotSupportedException => FailureKind.Unsupported,
            _ when stage == "launch" => FailureKind.Launch,
            _ when stage is "capture" or "finalize" => FailureKind.Backup,
            _ when stage == "receipt" => FailureKind.Receipt,
            _ => FailureKind.Unknown
        };
        if (error is NativeOptimizationEngine.BeforeWriteConflict or NativeExecutionException { Started: false })
            mayHaveWritten = false;
        if (error is NativeOptimizationEngine.ReadbackFailure) stage = "verify";
        if (error is NativeExecutionException { Started: false }) stage = "launch";
        return new(stage, cause, mayHaveWritten ? WriteState.Uncertain : WriteState.None,
            (error as Win32Exception)?.NativeErrorCode ?? (error as NativeExecutionException)?.Status);
    }
}

internal sealed class NativeExecutionException(NativeResult result, bool previousWrite = false)
    : IOException(new OperationIssue("apply", result.Failure ?? OperationIssue.ExitKind(result.ExitCode), WriteState.None).Advice)
{
    internal FailureKind Kind { get; } = result.Failure ?? OperationIssue.ExitKind(result.ExitCode);
    internal bool Started { get; } = previousWrite || result.Started;
    internal int Status { get; } = result.NativeStatus ?? result.ExitCode;
}
