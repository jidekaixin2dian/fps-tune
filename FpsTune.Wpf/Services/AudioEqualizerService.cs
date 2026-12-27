using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

public sealed record AudioOutput(string Id, string Name) { public override string ToString() => Name; }
public sealed record EqualizerSettings(string DeviceId, double[] Gains, double Preamp = 0, bool Enabled = true)
{
    public static readonly double[] Frequencies = [31.5, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public void Validate()
    {
        if (!Guid.TryParse(DeviceId, out _) || Gains is null || Gains.Length != Frequencies.Length
            || Gains.Any(v => !double.IsFinite(v) || v is < -12 or > 12) || !double.IsFinite(Preamp) || Preamp is < -24 or > 0)
            throw new InvalidDataException(Str.T("Str.EqInvalid"));
    }
    public double EffectivePreamp => Math.Min(Preamp, -Math.Max(0, Gains.Max()));
}
public sealed record EqualizerEngine(string InstallPath, string ConfigPath, string DeviceTool);
/// <summary>默认输出设备发生变化：<see cref="Previous"/> 为空表示启动后第一次读到设备。</summary>
public sealed record AudioOutputChange(AudioOutput? Previous, AudioOutput? Current);
/// <summary>跟随结果：<see cref="Written"/> 表示真的写了配置文件，<see cref="Key"/> 是展示文案的字符串键。</summary>
public sealed record AudioFollowResult(bool Written, string Key, string Message);

/// <summary>Equalizer APO 只读体检结果：绝不自动重写设备配置，所有端点挂接均提醒由用户在设备配置器中确认。</summary>
public sealed record EqualizerAuditReport(
    bool EngineInstalled,
    bool ConfigExists,
    bool IncludeAttached,
    bool IncludeHashIntact,
    bool TakeoverPaused,
    AudioOutput? DefaultOutput,
    AudioOutput? AppliedTarget,
    bool OutputMismatch,
    string Summary);

/// <summary>Use Equalizer APO's documented config language. Own one include, never replace another equalizer's settings.</summary>
public static class AudioEqualizerService
{
    internal static EqualizerEngine? EngineOverride;
    internal static string? BackupDirOverride;
    /// <summary>测试注入：显式回答「引擎是否存在」，null 表示走真实探测。</summary>
    internal static Func<EqualizerEngine?>? EngineProbeOverride;
    /// <summary>测试注入：假的可用端点列表。</summary>
    internal static Func<IReadOnlyList<AudioOutput>>? OutputsOverride;
    /// <summary>测试注入：假的默认端点。</summary>
    internal static Func<AudioOutput?>? DefaultOutputOverride;
    /// <summary>测试注入：时钟（默认输出轮询按 2 秒节流）。</summary>
    internal static Func<DateTimeOffset>? ClockOverride;
    /// <summary>默认输出轮询间隔，参考实现按固定节流读默认端点。</summary>
    public const int PollIntervalMs = 2000;

    /// <summary>跟随默认输出时等待全局写入闸的时间：跨过一次并发写入，又不至于卡住界面。</summary>
    internal static TimeSpan FollowGateTimeout { get; set; } = TimeSpan.FromMilliseconds(500);
    private static string BackupDir => BackupDirOverride ?? Path.Combine(UserDataPaths.Root, "audio-equalizer");
    private static string ReceiptPath => Path.Combine(BackupDir, "receipt.json");
    private static string PauseFlagPath => Path.Combine(BackupDir, "takeover-paused");
    private const string IncludeName = "FpsTune-Equalizer.txt";
    private const string IncludeBlock = "# BEGIN FpsTune Equalizer\r\nInclude: FpsTune-Equalizer.txt\r\n# END FpsTune Equalizer\r\n";
    private sealed record Receipt(string ConfigPath, byte[] OriginalMain, byte[] Prefix, string? ContentHash, EqualizerSettings Settings, string? PreviousContentHash = null);

    internal static void ValidateTransferredBackup(byte[] bytes, bool importing)
    {
        var r = ParseReceipt(System.Text.Encoding.UTF8.GetString(bytes));
        if (!r.Prefix.SequenceEqual(EncodingFor(r.OriginalMain).GetBytes(IncludeBlock)))
            throw new InvalidDataException(Str.T("Str.EqBackupInvalid"));
        if (importing)
        {
            var engine = FindEngine() ?? throw new InvalidDataException(Str.T("Str.EqInstallFirst"));
            if (!Path.GetFullPath(r.ConfigPath).Equals(Path.GetFullPath(engine.ConfigPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Str.T("Str.EqMoved"));
        }
    }

    private static Receipt ParseReceipt(string json)
    {
        var r = JsonSerializer.Deserialize<Receipt>(json) ?? throw new InvalidDataException(Str.T("Str.EqBackupInvalid"));
        if (!Path.IsPathFullyQualified(r.ConfigPath) || r.OriginalMain is null || r.Prefix is null || r.Prefix.Length == 0 || r.Settings is null)
            throw new InvalidDataException(Str.T("Str.EqBackupInvalid"));
        r.Settings.Validate();
        return r;
    }
    public static EqualizerEngine? FindEngine()
    {
        var engine = FindEngineInstall();
        return engine is not null && (EngineOverride is not null || EngineProbeOverride is not null || File.Exists(Path.Combine(engine.ConfigPath, "config.txt")))
            ? engine
            : null;
    }

    private static EqualizerEngine? FindEngineInstall()
    {
        if (EngineProbeOverride is not null) return EngineProbeOverride();
        if (EngineOverride is not null) return EngineOverride;
        using var reg = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\EqualizerAPO");
        var root = Environment.ExpandEnvironmentVariables(reg?.GetValue("InstallPath") as string ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EqualizerAPO"));
        var config = Environment.ExpandEnvironmentVariables(reg?.GetValue("ConfigPath") as string ?? Path.Combine(root, "config"));
        var tool = new[] { "DeviceSelector.exe", "Configurator.exe" }.Select(n => Path.Combine(root, n)).FirstOrDefault(File.Exists);
        return tool is null ? null : new(root, config, tool);
    }
    public static IReadOnlyList<AudioOutput> Outputs() => OutputsOverride?.Invoke() ?? ReadOutputs();

    private static IReadOnlyList<AudioOutput> ReadOutputs()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render");
        var result = new List<AudioOutput>();
        foreach (var id in root?.GetSubKeyNames() ?? [])
        {
            using var endpoint = root!.OpenSubKey(id);
            if (endpoint?.GetValue("DeviceState") is not int state || state != 1 || !Guid.TryParse(id, out _)) continue;
            using var properties = endpoint.OpenSubKey("Properties");
            var name = properties?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},14") as string;
            if (string.IsNullOrWhiteSpace(name))
            {
                var connection = properties?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string;
                var device = properties?.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string;
                name = string.IsNullOrWhiteSpace(connection) ? device : string.IsNullOrWhiteSpace(device) ? connection : connection + " (" + device + ")";
            }
            result.Add(new(id, string.IsNullOrWhiteSpace(name) ? id : name));
        }
        return result;
    }
    /// <summary>两个端点是否同一台设备：ID 可能是裸 GUID、也可能是带大括号的 GUID。</summary>
    public static bool SameDevice(string? left, string? right)
        => Guid.TryParse(left, out var a) && Guid.TryParse(right, out var b)
            ? a == b
            : !string.IsNullOrEmpty(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>系统当前默认渲染端点；读不到时返回 null（不猜、不拿列表第一台顶上）。</summary>
    public static AudioOutput? DefaultOutput()
    {
        var probed = DefaultOutputOverride is not null ? DefaultOutputOverride() : AudioEndpointProbe.Probe();
        if (probed is null) return null;
        // 探测只保证 ID 可用，友好名来自 MMDevices 的端点属性。
        var id = AudioEndpointProbe.Normalize(probed.Id) ?? probed.Id;
        return Outputs().FirstOrDefault(d => SameDevice(d.Id, id)) ?? probed with { Id = id };
    }

    /// <summary>本程序当前写入的目标设备（以已应用的方案为准，没写过返回 null）。</summary>
    public static AudioOutput? AppliedTarget()
    {
        EqualizerSettings? saved;
        try { saved = VerifiedAppliedSettings(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
        if (saved is null) return null;
        return Outputs().FirstOrDefault(d => SameDevice(d.Id, saved.DeviceId)) ?? new AudioOutput(saved.DeviceId, saved.DeviceId);
    }

    /// <summary>
    /// 暂停接管：置位后不再写入自己的配置文件（应用会被挡下并如实说明）。
    /// 已写进去的 include 与用户 config.txt 主体都不动；恢复接管后下次应用才继续写入。
    /// </summary>
    public static bool TakeoverPaused
    {
        get => File.Exists(PauseFlagPath);
        set
        {
            using var gate = SystemMutationGate.Acquire(TimeSpan.Zero);
            if (value)
            {
                Directory.CreateDirectory(BackupDir);
                File.WriteAllText(PauseFlagPath, "paused", new UTF8Encoding(false));
            }
            else if (File.Exists(PauseFlagPath)) File.Delete(PauseFlagPath);
        }
    }

    private static AudioOutput? _lastDefaultOutput;
    private static DateTimeOffset _lastPollAt;
    private static bool _defaultObserved;

    /// <summary>2 秒节流轮询默认端点；只有真的换了设备才返回变化，第一次读到只作初始化。</summary>
    public static AudioOutputChange? PollDefaultOutput()
    {
        var now = ClockOverride?.Invoke() ?? DateTimeOffset.UtcNow;
        if (_defaultObserved && now - _lastPollAt < TimeSpan.FromMilliseconds(PollIntervalMs)) return null;
        _lastPollAt = now;
        var current = DefaultOutput();
        if (!_defaultObserved)
        {
            _defaultObserved = true; _lastDefaultOutput = current;
            return null;
        }
        var previous = _lastDefaultOutput; _lastDefaultOutput = current;
        if (previous is null && current is null) return null;
        return SameDevice(previous?.Id, current?.Id) ? null : new AudioOutputChange(previous, current);
    }

    internal static void ResetDefaultOutputTracking()
    {
        _defaultObserved = false; _lastDefaultOutput = null; _lastPollAt = default;
    }

    /// <summary>面板定时调用：设备变了就给一句可展示的结果；follow 为真时顺手把方案写到新设备。</summary>
    public static AudioFollowResult? MonitorDefaultOutput(bool follow, bool reconcile = false)
    {
        var change = PollDefaultOutput();
        if (follow && reconcile) return FollowDefaultOutput();
        if (change is null) return null;
        if (change.Current is null) return new(false, "Str.EqNoDefaultOutput", Str.T("Str.EqNoDefaultOutput"));
        return follow
            ? FollowDefaultOutput()
            : new(false, "Str.EqOutputSwitched", Str.T("Str.EqOutputSwitched", change.Current.Name));
    }

    /// <summary>
    /// 把已应用的方案写到当前默认输出设备。
    /// 未安装引擎、暂停接管、没有可跟随的方案时只返回原因，不写任何文件。
    /// </summary>
    public static AudioFollowResult FollowDefaultOutput()
    {
        AudioOutput? target = null;
        try
        {
            // 跟随默认输出是「用户切了设备就补一次写入」的路径，不是后台任务：
            // 之前用零等待，撞上任意一次并发的系统写入（例如同时点的还原、电源写入）
            // 就立刻退回「正忙」，用户看到的是「刚才明明点了跟随却没生效」。
            // 这里给一个短等待——写入本身通常几十毫秒，500 毫秒足够跨过一次并发，
            // 真的卡住才报忙。
            using var gate = SystemMutationGate.Acquire(FollowGateTimeout);
            if (TakeoverPaused) return new(false, "Str.EqTakeoverPaused", Str.T("Str.EqTakeoverPaused"));
            target = DefaultOutput();
            if (target is null || !Guid.TryParse(target.Id, out var deviceId))
                return new(false, "Str.EqNoDefaultOutput", Str.T("Str.EqNoDefaultOutput"));
            if (FindEngine() is null) return new(false, "Str.EqFollowNoEngine", Str.T("Str.EqFollowNoEngine"));
            var saved = VerifiedAppliedSettings();
            if (saved is null) return new(false, "Str.EqFollowNoSettings", Str.T("Str.EqFollowNoSettings"));
            if (SameDevice(saved.DeviceId, target.Id)) return new(false, "Str.EqFollowAlready", Str.T("Str.EqFollowAlready", target.Name));
            Apply(saved with { DeviceId = deviceId.ToString("B") });
            return new(true, "Str.EqFollowed", Str.T("Str.EqFollowed", target.Name));
        }
        catch (TimeoutException)
        {
            return new(false, "Str.EqFollowBusy", Str.T("Str.PowerDetailsBusy"));
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(false, "Str.EqFollowFailed", Str.T("Str.EqFollowFailed",
                target?.Name ?? Str.T("Str.EqFollowSystemDefault"), PrivacyScrub.Sanitize(ex.Message)));
        }
    }
    internal static string BuildConfiguration(EqualizerSettings settings)
    {
        settings.Validate();
        static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
        var text = "# Managed by FPS Tune. Existing config.txt remains intact.\n";
        if (!settings.Enabled) return text + "# Bypass\n";
        // Device selector scope ends inside this include. Capture devices are never selected.
        return text + "Device: " + Guid.Parse(settings.DeviceId).ToString("B") + "\nChannel: all\nPreamp: " + Number(settings.EffectivePreamp)
            + " dB\nGraphicEQ: " + string.Join("; ", EqualizerSettings.Frequencies.Select((f, i) => Number(f) + " " + Number(settings.Gains[i]))) + "\nDevice: all\nChannel: all\n";
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static Receipt? Load()
    {
        if (!File.Exists(ReceiptPath)) return null;
        if (new FileInfo(ReceiptPath).Length > 3000000) throw new InvalidDataException(Str.T("Str.EqBackupLarge"));
        return ParseReceipt(File.ReadAllText(ReceiptPath));
    }
    private static void Save(Receipt r) => AtomicFile.WriteAllTextDurable(ReceiptPath, JsonSerializer.Serialize(r), new UTF8Encoding(false));
    public static EqualizerSettings? SavedSettings() => Load()?.Settings;

    /// <summary>
    /// 只读核对 Equalizer APO 安装、配置文件、接管哈希与当前默认输出是否一致。
    /// 不写入任何文件，也如实提示“端点是否已挂接 APO 需在设备配置器确认”。
    /// </summary>
    public static EqualizerAuditReport AuditStatus()
    {
        var engine = FindEngineInstall();
        var defaultOut = DefaultOutput();
        if (engine is null)
            return new(false, false, false, false, TakeoverPaused, defaultOut, null, false, Str.T("Str.EqAuditNoEngine"));

        var mainPath = Path.Combine(engine.ConfigPath, "config.txt");
        var ownPath = Path.Combine(engine.ConfigPath, IncludeName);
        var configExists = File.Exists(mainPath);
        var paused = TakeoverPaused;
        Receipt? receipt = null;
        var receiptCorrupt = false;
        if (File.Exists(ReceiptPath))
        {
            try { receipt = Load(); }
            catch { receiptCorrupt = true; }
        }

        var attached = false;
        var hashOk = false;
        var unregistered = false;
        AudioOutput? target = null;
        if (!receiptCorrupt && receipt is not null && configExists
            && Path.GetFullPath(engine.ConfigPath).Equals(Path.GetFullPath(receipt.ConfigPath), StringComparison.OrdinalIgnoreCase))
        {
            target = Outputs().FirstOrDefault(d => SameDevice(d.Id, receipt.Settings.DeviceId))
                ?? new AudioOutput(receipt.Settings.DeviceId, receipt.Settings.DeviceId);
            try
            {
                var mainBytes = File.ReadAllBytes(mainPath);
                attached = FindEntry(mainBytes, receipt) >= 0;
                hashOk = File.Exists(ownPath) && receipt.ContentHash is not null && Hash(File.ReadAllBytes(ownPath)) == receipt.ContentHash;
            }
            catch { /* 只读体检不抛异常 */ }
        }
        else if (!receiptCorrupt && receipt is null && configExists)
        {
            try
            {
                var mainBytes = File.ReadAllBytes(mainPath);
                var enc = EncodingFor(mainBytes);
                var mainText = enc.GetString(mainBytes);
                unregistered = File.Exists(ownPath)
                    || mainText.Contains("FpsTune Equalizer", StringComparison.OrdinalIgnoreCase)
                    || mainText.Contains(IncludeName, StringComparison.OrdinalIgnoreCase);
            }
            catch { /* 只读体检不抛异常 */ }
        }

        var mismatch = target is not null && defaultOut is not null && !SameDevice(target.Id, defaultOut.Id);
        string summary;
        if (!configExists)
            summary = Str.T("Str.EqAuditConfigMissing");
        else if (paused)
            summary = Str.T("Str.EqAuditPaused");
        else if (receiptCorrupt)
            summary = Str.T("Str.EqAuditCorruptReceipt");
        else if (unregistered)
            summary = Str.T("Str.EqAuditUnregistered");
        else if (receipt is null)
            summary = Str.T("Str.EqAuditNotApplied");
        else if (!attached || !hashOk)
            summary = Str.T("Str.EqAuditDrifted");
        else if (!receipt.Settings.Enabled)
            summary = Str.T("Str.EqAuditBypassed", target?.Name ?? Str.T("Str.Unknown"));
        else if (mismatch)
            summary = Str.T("Str.EqAuditMismatch", target!.Name, defaultOut!.Name);
        else
            summary = Str.T("Str.EqAuditReady", target?.Name ?? Str.T("Str.Unknown"));

        return new(true, configExists, attached, hashOk, paused, defaultOut, target, mismatch, summary);
    }

    private static EqualizerSettings? VerifiedAppliedSettings()
    {
        var r = Load();
        if (r?.ContentHash is null) return null;
        var engine = FindEngine();
        if (engine is null || !Path.GetFullPath(r.ConfigPath).Equals(Path.GetFullPath(engine.ConfigPath), StringComparison.OrdinalIgnoreCase))
            return null;

        var own = new FileInfo(Path.Combine(engine.ConfigPath, IncludeName));
        var main = new FileInfo(Path.Combine(engine.ConfigPath, "config.txt"));
        if (!own.Exists || own.Length > 65536 || !main.Exists || main.Length > 1000000)
            return null;
        return Hash(File.ReadAllBytes(own.FullName)) == r.ContentHash && FindEntry(File.ReadAllBytes(main.FullName), r) >= 0
            ? r.Settings
            : null;
    }

    public static bool HasBackup => File.Exists(ReceiptPath);
    internal static Func<string, bool>? RestoreAccessDeniedOverride;
    public static bool RestoreNeedsAdmin()
    {
        var receipt = Load();
        if (receipt is null) return false;
        return RestoreAccessDeniedOverride?.Invoke(receipt.ConfigPath)
            ?? RestoreFileAccess.RequiresElevation(receipt.ConfigPath, "config.txt", IncludeName);
    }
    private static Encoding EncodingFor(byte[] bytes) => bytes.AsSpan().StartsWith(Encoding.Unicode.GetPreamble()) ? Encoding.Unicode
        : bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.GetPreamble()) ? Encoding.BigEndianUnicode : new UTF8Encoding(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
    private static int PreambleLength(byte[] bytes, Encoding encoding) => bytes.AsSpan().StartsWith(encoding.GetPreamble()) ? encoding.GetPreamble().Length : 0;
    private static void CheckOwnFile(string path, Receipt r)
    {
        if (File.Exists(path) && Hash(File.ReadAllBytes(path)) is var hash && hash != r.ContentHash && hash != r.PreviousContentHash)
            throw new InvalidOperationException(Str.T("Str.EqFileChanged"));
    }
    private static int FindEntry(byte[] bytes, Receipt r)
    {
        var index = bytes.AsSpan().IndexOf(r.Prefix);
        var encoding = EncodingFor(bytes);
        var newline = encoding.GetBytes("\n");
        if (index >= 0 && index != PreambleLength(bytes, encoding)
            && (index < newline.Length || !bytes.AsSpan(index - newline.Length, newline.Length).SequenceEqual(newline)))
            throw new InvalidOperationException(Str.T("Str.EqEntryAmbiguous"));
        if (index >= 0 && bytes.AsSpan(index + r.Prefix.Length).IndexOf(r.Prefix) >= 0)
            throw new InvalidOperationException(Str.T("Str.EqEntryAmbiguous"));
        return index;
    }
    public static void Apply(EqualizerSettings settings)
    {
        settings.Validate();
        using var gate = SystemMutationGate.Acquire();
        if (TakeoverPaused) throw new InvalidOperationException(Str.T("Str.EqTakeoverPaused"));
        var engine = FindEngine() ?? throw new InvalidOperationException(Str.T("Str.EqInstallFirst"));
        if (EngineOverride is null && EngineProbeOverride is null && !Outputs().Any(d => SameDevice(d.Id, settings.DeviceId)))
            throw new InvalidOperationException(Str.T("Str.EqDisconnected"));
        var mainPath = Path.Combine(engine.ConfigPath, "config.txt");
        var ownPath = Path.Combine(engine.ConfigPath, IncludeName);
        if (new FileInfo(mainPath).Length > 1000000) throw new InvalidDataException(Str.T("Str.EqMainLarge"));
        var bytes = File.ReadAllBytes(mainPath); var encoding = EncodingFor(bytes); var bom = PreambleLength(bytes, encoding);
        var r = Load();
        if (r is not null && !Path.GetFullPath(engine.ConfigPath).Equals(Path.GetFullPath(r.ConfigPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Str.T("Str.EqMoved"));
        if (r is null)
        {
            var mainText = encoding.GetString(bytes);
            if (File.Exists(ownPath)
                || mainText.Contains("FpsTune Equalizer", StringComparison.OrdinalIgnoreCase)
                || mainText.Contains(IncludeName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Str.T("Str.EqUnregistered"));
            r = new(engine.ConfigPath, bytes, encoding.GetBytes(IncludeBlock), null, settings);
        }
        CheckOwnFile(ownPath, r);
        var attached = FindEntry(bytes, r) >= 0;
        if (!attached && !bytes.SequenceEqual(r.OriginalMain)) throw new InvalidOperationException(Str.T("Str.EqEntryMissing"));
        var content = new UTF8Encoding(false).GetBytes(BuildConfiguration(settings));
        r = r with { Settings = settings, ContentHash = Hash(content), PreviousContentHash = File.Exists(ownPath) ? Hash(File.ReadAllBytes(ownPath)) : null };
        Save(r); // Receipt exists before the first engine write, including partial failure recovery.
        AtomicFile.WriteAllBytes(ownPath, content);
        if (!attached) AtomicFile.WriteAllBytes(mainPath, bytes[..bom].Concat(r.Prefix).Concat(bytes[bom..]).ToArray());
        if (!File.ReadAllBytes(ownPath).SequenceEqual(content) || FindEntry(File.ReadAllBytes(mainPath), r) < 0)
            throw new IOException(Str.T("Str.EqReadback"));
        Save(r with { PreviousContentHash = null });
    }
    public static bool Restore()
    {
        using var gate = SystemMutationGate.Acquire();
        var r = Load(); if (r is null) return false;
        var mainPath = Path.Combine(r.ConfigPath, "config.txt"); var ownPath = Path.Combine(r.ConfigPath, IncludeName);
        CheckOwnFile(ownPath, r);
        var bytes = File.ReadAllBytes(mainPath); var entry = FindEntry(bytes, r);
        if (entry >= 0)
        {
            var restored = bytes[..entry].Concat(bytes[(entry + r.Prefix.Length)..]).ToArray();
            AtomicFile.WriteAllBytes(mainPath, restored);
            if (!File.ReadAllBytes(mainPath).SequenceEqual(restored)) throw new IOException(Str.T("Str.EqRestoreFailed"));
        }
        else if (!bytes.SequenceEqual(r.OriginalMain)) throw new InvalidOperationException(Str.T("Str.EqRestoreChanged"));
        if (File.Exists(ownPath)) File.Delete(ownPath);
        File.Delete(ReceiptPath);
        return true;
    }
}
