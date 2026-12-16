using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FpsTune.Wpf.Core;
using System.Security.Principal;
using System.Windows;

namespace FpsTune.Wpf.Services;

public static class AdminHelper
{
    /// <summary>测试注入：把"是否管理员"固定下来，免得用例结果取决于跑测试的账户。</summary>
    internal static Func<bool>? IsAdministratorOverride { get; set; }

    public static bool IsAdministrator()
    {
        if (IsAdministratorOverride is not null)
            return IsAdministratorOverride();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    internal static Func<ProcessStartInfo, Process?>? StartOverride { get; set; }
    internal const string ReviewVerb = "-ReviewSelection";

    private static string ContextDigest(string? game)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            BundledAssets.Digest("catalog.json") + "|" + (game ?? "").ToUpperInvariant())));

    internal static string[] ReviewArguments(IReadOnlyList<string> ids, string? game)
    {
        if (ids.Count == 0 || ids.Count > OptimizationCatalog.Items.Count ||
            ids.Distinct(StringComparer.Ordinal).Count() != ids.Count ||
            ids.Any(id => !OptimizationCatalog.Items.Any(item => item.Available && item.Id == id)))
            throw new InvalidDataException(Str.T("Str.ReviewResumeInvalid"));
        return [ReviewVerb, ContextDigest(game), string.Join(',', ids)];
    }

    internal static string[]? ReadReview(string[] args, string? game)
    {
        if (args is not [ReviewVerb, var digest, var list] || list.Length > 4096 ||
            !IsAdministrator() || digest != ContextDigest(game) ||
            !string.IsNullOrEmpty(game) && !File.Exists(game))
            return null;
        var ids = list.Split(',');
        try { _ = ReviewArguments(ids, game); }
        catch (InvalidDataException) { return null; }
        return ids;
    }

    internal static Process StartDpc(int seconds, string reportPath)
    {
        if (seconds is < DpcLatencyService.MinSeconds or > DpcLatencyService.MaxSeconds ||
            !DpcLatencyService.ValidReportPath(reportPath)) throw new ArgumentException(nameof(reportPath));
        using var parent = Process.GetCurrentProcess();
        return StartSelf(true, ["-DpcLatencyWorker", seconds.ToString(CultureInfo.InvariantCulture), reportPath,
            parent.Id.ToString(CultureInfo.InvariantCulture), parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)]);
    }

    private static Process StartSelf(bool hidden, string[] arguments)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) throw new FileNotFoundException();
        var psi = new ProcessStartInfo
        {
            FileName = exe, UseShellExecute = true, Verb = "runas",
            WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        return (StartOverride is null ? Process.Start(psi) : StartOverride(psi))
            ?? throw new InvalidOperationException(Str.T("Str.ActionLaunch"));
    }

    internal static OperationIssue? TryRestart(IReadOnlyList<string>? ids, string? game)
    {
        try
        {
            using var process = StartSelf(false, ids is null ? [] : ReviewArguments(ids, game));
            if (StartOverride is null && process.WaitForExit(250))
                return new("launch", OperationIssue.ExitKind(process.ExitCode), WriteState.None, process.ExitCode);
            return null;
        }
        catch (Exception ex) { return OperationIssue.From(ex, "launch"); }
    }

    public static void RestartAsAdministrator(IReadOnlyList<string>? ids = null, string? game = null)
    {
        using var trace = OperationDiagnostics.Begin("elevation", ids is null ? "window" : "review");
        trace.Stage("launch");
        if (TryRestart(ids, game) is { } issue)
        {
            trace.Settle(issue.Cause == FailureKind.Cancelled ? "cancelled" : "failed", issue);
            DialogService.Warning(Str.T("Str.NeedsAdmin"), issue.Advice);
            return;
        }
        trace.Complete();
        Application.Current.Shutdown();
    }
}
