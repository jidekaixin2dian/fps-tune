using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FpsTune.Wpf.Core;

public sealed record NativeResult(int ExitCode, string Output, string Error)
{
    internal FailureKind? Failure { get; init; }
    internal bool Started { get; init; } = true;
    internal int? NativeStatus { get; init; }
    public bool Success => ExitCode == 0;
}

internal enum DynamicTickState
{
    Absent,
    No,
    Yes
}

/// <summary>
/// 直接调用 Windows 原生命令的轻量封装，避免为了核心改动再回退 PowerShell。
/// </summary>
internal static class NativeSystem
{
    internal static Func<string, string[], NativeResult>? RunOverride { get; set; }
    internal static string ResolveExecutable(string fileName)
    {
        if (fileName is not ("powercfg.exe" or "sc.exe" or "bcdedit.exe" or "nvidia-smi.exe"))
            throw new ArgumentException("未知的系统工具", nameof(fileName));

        var systemPath = Path.Combine(Environment.SystemDirectory, fileName);
        if (fileName == "nvidia-smi.exe" && !File.Exists(systemPath))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA Corporation", "NVSMI", fileName);
        return systemPath;
    }

    public static NativeResult Run(string fileName, params string[] arguments) =>
        RunWithTimeout(fileName, 30000, arguments);

    internal static NativeResult RunWithTimeout(string fileName, int milliseconds, params string[] arguments)
    {
        if (RunOverride is not null) { _ = ResolveExecutable(fileName); return RunOverride(fileName, arguments); }
        var psi = new ProcessStartInfo
        {
            FileName = ResolveExecutable(fileName),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        var started = false;
        try
        {
            var budget = TimeSpan.FromMilliseconds(milliseconds);
            var clock = Stopwatch.StartNew();
            using var process = Process.Start(psi);
            if (process is null)
                return new NativeResult(-1, "", Services.Str.T("Str.ActionLaunch")) { Started = false, Failure = FailureKind.Launch };
            started = true;

            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            var outputTask = stdout.ReadToEndAsync();
            var errorTask = stderr.ReadToEndAsync();
            var remaining = budget - clock.Elapsed;
            if (remaining <= TimeSpan.Zero || !process.WaitForExit(remaining))
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                return TimedOut(outputTask, errorTask);
            }
            return ReadReceipt(process.ExitCode, outputTask, errorTask, budget - clock.Elapsed);
        }
        catch (Exception ex)
        {
            var issue = OperationIssue.From(ex is AggregateException group ? group.GetBaseException() : ex,
                started ? "receipt" : "launch");
            return new NativeResult(-1, "", issue.Advice) { Failure = issue.Cause, Started = started, NativeStatus = issue.NativeStatus };
        }
    }

    internal static NativeResult ReadReceipt(int exitCode, Task<string> output, Task<string> error, TimeSpan remaining)
    {
        // A descendant can still hold either pipe after the original process exited.
        // A zero exit code without a complete receipt is not proof of success.
        if (remaining <= TimeSpan.Zero || !Task.WaitAll([output, error], remaining))
            return TimedOut(output, error);
        return new(exitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static NativeResult TimedOut(Task output, Task error)
    {
        // Closing the local readers can fault an outstanding read after we return.
        _ = Task.WhenAll(output, error).ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new NativeResult(-1, "", Services.Str.T("Str.ActionTimeout")) { Failure = FailureKind.Timeout };
    }

    public static string? GetActivePowerSchemeGuid()
    {
        var r = Run("powercfg.exe", "-getactivescheme");
        if (!r.Success)
            return null;

        var match = Regex.Match(r.Output,
            @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})");
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    public static int? GetServiceStartValue(string serviceName)
    {
        var snapshot = RegistryHelper.ReadSnapshot(
            RegistryHive.LocalMachine,
            @"SYSTEM\CurrentControlSet\Services\" + serviceName,
            "Start");
        if (snapshot.Kind == RegistryValueKind.DWord && snapshot.Value is int i && i is >= 0 and <= 4)
            return i;
        return null;
    }

    public static string? GetServiceStartMode(string serviceName)
    {
        var value = GetServiceStartValue(serviceName);
        return value switch
        {
            0 => "boot",
            1 => "system",
            2 => "auto",
            3 => "demand",
            4 => "disabled",
            _ => null
        };
    }

    /// <summary>sc query 的当前 STATE（RUNNING / STOPPED / ...）；查询失败返回 null，由调用方保守处理。</summary>
    public static string? GetServiceState(string serviceName)
    {
        if (RunOverride is null) return NativeServiceStatus.Read(serviceName);
        var r = Run("sc.exe", "query", serviceName);
        if (!r.Success)
            return null;
        var match = Regex.Match(r.Output, @"STATE\s*:\s*\d+\s+(\S+)");
        return match.Success ? match.Groups[1].Value : null;
    }

    public static bool IsHibernateEnabled()
    {
        var value = RegistryHelper.ReadSnapshot(RegistryHive.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled");
        if (!value.Existed || value.Kind != RegistryValueKind.DWord || value.Value is not int enabled || enabled is not (0 or 1))
            throw new InvalidOperationException(Services.Str.T("Str.HibernateReadUnavailable"));
        return enabled == 1;
    }

    public static bool IsDynamicTickEnabled()
    {
        try
        {
            return GetDynamicTickState() == DynamicTickState.Yes;
        }
        catch
        {
            // 检测接口保持布尔兼容；需要修改/备份时由调用方显式报告查询失败。
            return false;
        }
    }

    public static DynamicTickState GetDynamicTickState()
    {
        var r = Run("bcdedit.exe", "/enum", "{current}");
        if (!r.Success)
            throw new InvalidOperationException("查询 disabledynamictick 失败：" + (string.IsNullOrWhiteSpace(r.Error) ? $"退出码 {r.ExitCode}" : r.Error.Trim()));

        return ParseDynamicTickState(r.Output);
    }

    internal static DynamicTickState ParseDynamicTickState(string output)
    {
        var match = Regex.Match(output ?? "", @"(?im)^\s*disabledynamictick\s+(yes|no)\b");
        if (!match.Success)
        {
            if (Regex.IsMatch(output ?? "", @"(?im)^\s*disabledynamictick\b"))
                throw new InvalidDataException(Services.Str.T("Str.BackupFormatInvalid"));
            return DynamicTickState.Absent;
        }

        return string.Equals(match.Groups[1].Value, "yes", StringComparison.OrdinalIgnoreCase)
            ? DynamicTickState.Yes
            : DynamicTickState.No;
    }

    public static string? GetMainGpuDriverKeyPath()
    {
        const string basePath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
            .OpenSubKey(basePath);
        if (key is null)
            return null;

        var subs = key.GetSubKeyNames()
            .Where(x => Regex.IsMatch(x, @"^00\d\d$"))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        if (subs.Length == 0)
            return null;

        // 优先选择独立显卡（NVIDIA/AMD/Radeon），再退回 Intel；
        // 基础显示适配器（没装显卡驱动 / 远程会话）不是用户实际使用的显卡，
        // 写它的驱动项既没意义也可能被系统拒绝，直接排除。
        var real = subs
            .Select(sub => (Sub: sub, Desc: ReadDriverDesc(key, sub)))
            .Where(x => x.Desc.Length > 0 && !HardwareInfoService.IsVirtualOrBasicGpu(x.Desc))
            .ToArray();

        foreach (var (sub, desc) in real)
            if (desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                return $@"{basePath}\{sub}";

        foreach (var (sub, desc) in real)
            if (desc.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                return $@"{basePath}\{sub}";

        return real.Length > 0 ? $@"{basePath}\{real[0].Sub}" : null;
    }

    private static string ReadDriverDesc(RegistryKey key, string sub)
    {
        using var subKey = key.OpenSubKey(sub);
        return subKey?.GetValue("DriverDesc")?.ToString() ?? "";
    }
}
