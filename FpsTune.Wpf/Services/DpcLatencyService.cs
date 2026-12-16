using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

public sealed record DpcDriverSample(
    string Module, int DpcCount, int IsrCount, double DpcTotalMs, double DpcMaxMs, double IsrTotalMs, double IsrMaxMs)
{
    public double CombinedTotalMs => Math.Round(DpcTotalMs + IsrTotalMs, 2);
    public double CombinedMaxMs => Math.Round(Math.Max(DpcMaxMs, IsrMaxMs), 2);
    public int CombinedCount => DpcCount + IsrCount;
}

public sealed record DpcLatencyReport(
    bool Ok, DateTimeOffset MeasuredAt, int DurationSeconds, int ProcessorCount,
    double DpcTotalMs, double DpcMaxMs, double IsrTotalMs, double IsrMaxMs,
    int DpcCount, int IsrCount, double DpcCpuPercent, double IsrCpuPercent,
    IReadOnlyList<DpcDriverSample> Drivers, string Verdict, string Severity, string? Error)
{
    internal OperationIssue? Issue { get; init; }
    internal static DpcLatencyReport Failed(OperationIssue issue)
        => Failed(issue.Cause == FailureKind.Cancelled
            ? Str.T(issue.Stage == "launch" ? "Str.DpcElevationCancelled" : "Str.DpcCancelled")
            : issue.Advice) with { Issue = issue };

    public static DpcLatencyReport Failed(string error) => new(false, DateTimeOffset.Now, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<DpcDriverSample>(), Str.T("Str.DpcVerdictUnknown"), "unknown", error);
}

/// <summary>
/// 只读 DPC/ISR 采样：原生 Win32 内核 ETW real-time session（直调 advapi32.dll），
/// 不加载驱动、不改系统、不留后台服务、不依赖 TraceEvent/msdia140.dll。
/// 需要管理员；每次采样结束即销毁 session。驱动归属通过 SystemModuleInformation + ETW ImageLoad 地址区间映射。
/// </summary>
public static class DpcLatencyService
{
    public const int DefaultSeconds = 30;
    public const int MinSeconds = 5;
    public const int MaxSeconds = 120;

    internal static readonly Guid PerfInfoTaskGuid = new("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc");
    internal static readonly Guid ImageTaskGuid = new("2cb15d1d-5fc1-11d2-abe1-00a0c911f518");

    public static async Task<DpcLatencyReport> MeasureAsync(int seconds, CancellationToken token = default)
    {
        if (!AdminHelper.IsAdministrator())
            return DpcLatencyReport.Failed(Str.T("Str.DpcNeedAdmin"));
        if (seconds is < MinSeconds or > MaxSeconds)
            return DpcLatencyReport.Failed(Str.T("Str.DpcDurationInvalid", MinSeconds, MaxSeconds));
        return await Task.Run(() => Measure(seconds, token)).ConfigureAwait(false);
    }

    internal static DpcLatencyReport Measure(int seconds, CancellationToken token = default, bool? isAdmin = null)
    {
        if (isAdmin == false || (isAdmin is null && !AdminHelper.IsAdministrator()))
            return DpcLatencyReport.Failed(Str.T("Str.DpcNeedAdmin"));
        if (seconds is < MinSeconds or > MaxSeconds)
            return DpcLatencyReport.Failed(Str.T("Str.DpcDurationInvalid", MinSeconds, MaxSeconds));
        if (token.IsCancellationRequested) return DpcLatencyReport.Failed(Str.T("Str.DpcCancelled"));
        if (!Environment.Is64BitProcess) return DpcLatencyReport.Failed(Str.T("Str.DpcReadFailed"));

        var modules = KernelModuleMap.Capture();
        if (token.IsCancellationRequested) return DpcLatencyReport.Failed(Str.T("Str.DpcCancelled"));
        var samples = new SampleCollector(modules);
        var sessionName = "FpsTune-Dpc-" + Guid.NewGuid().ToString("N")[..8];

        if (!NativeEtw.QueryPerformanceFrequency(out var qpcFrequency) || qpcFrequency <= 0)
            qpcFrequency = Stopwatch.Frequency;

        var propsPtr = IntPtr.Zero;
        var logfilePtr = IntPtr.Zero;
        var loggerNamePtr = IntPtr.Zero;
        ulong sessionHandle = 0;
        var traceHandle = NativeEtw.InvalidTraceHandle;
        Thread? processor = null;
        var processorOwnsLogfile = false;
        var sessionStarted = false;
        var sessionStopped = false;

        try
        {
            const int propsHeaderSize = 120;
            const int nameBufferBytes = 512;
            const int propsTotalSize = propsHeaderSize + nameBufferBytes;

            propsPtr = NativeEtw.AllocZeroed(propsTotalSize);
            Marshal.WriteInt32(propsPtr, 0, propsTotalSize);                                // Wnode.BufferSize
            Marshal.WriteInt32(propsPtr, 40, 1);                                            // Wnode.ClientContext = QPC
            Marshal.WriteInt32(propsPtr, 44, unchecked((int)NativeEtw.WnodeFlagTracedGuid));
            Marshal.WriteInt32(propsPtr, 48, 64);                                           // BufferSize (KB)
            Marshal.WriteInt32(propsPtr, 52, 4);                                            // MinimumBuffers
            Marshal.WriteInt32(propsPtr, 56, 64);                                           // MaximumBuffers
            Marshal.WriteInt32(propsPtr, 64, unchecked((int)(NativeEtw.EventTraceRealTimeMode | NativeEtw.EventTraceSystemLoggerMode)));
            Marshal.WriteInt32(propsPtr, 68, 1);                                            // FlushTimer (sec)
            Marshal.WriteInt32(propsPtr, 72, unchecked((int)(NativeEtw.EventTraceFlagDpc | NativeEtw.EventTraceFlagInterrupt | NativeEtw.EventTraceFlagImageLoad)));
            Marshal.WriteInt32(propsPtr, 116, propsHeaderSize);                             // LoggerNameOffset

            var startErr = NativeEtw.StartTraceW(out sessionHandle, sessionName, propsPtr);
            if (startErr != 0)
                throw new Win32Exception(unchecked((int)startErr));
            sessionStarted = true;

            Exception? processingError = null;
            NativeEtw.EventRecordCallback callback = recordPtr =>
            {
                if (processingError is not null) return;
                try { HandleNativeEvent(recordPtr, qpcFrequency, samples); }
                catch (Exception ex) { processingError = ex; }
            };
            var callbackPtr = Marshal.GetFunctionPointerForDelegate(callback);

            logfilePtr = NativeEtw.AllocZeroed(NativeEtw.EventTraceLogfileWSizeX64);
            loggerNamePtr = Marshal.StringToHGlobalUni(sessionName);
            Marshal.WriteIntPtr(logfilePtr, 8, loggerNamePtr);                              // LoggerName
            Marshal.WriteInt32(logfilePtr, 28, unchecked((int)(NativeEtw.ProcessTraceModeRealTime | NativeEtw.ProcessTraceModeEventRecord | NativeEtw.ProcessTraceModeRawTimestamp)));
            Marshal.WriteIntPtr(logfilePtr, 424, callbackPtr);                              // EventRecordCallback

            traceHandle = NativeEtw.OpenTraceW(logfilePtr);
            if (traceHandle == NativeEtw.InvalidTraceHandle)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var handles = new[] { traceHandle };
            processor = new Thread(() =>
            {
                try
                {
                    var err = NativeEtw.ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
                    // ERROR_SUCCESS (0) or ERROR_CANCELLED (1223) when stopped cleanly.
                    if (err != 0 && err != 1223)
                        processingError ??= new Win32Exception(unchecked((int)err));
                }
                catch (Exception ex) { processingError ??= ex; }
                finally
                {
                    GC.KeepAlive(callback);
                    Marshal.FreeHGlobal(loggerNamePtr);
                    Marshal.FreeHGlobal(logfilePtr);
                }
            })
            { IsBackground = true, Name = "FpsTune-Dpc-Etw" };
            processor.Start();
            processorOwnsLogfile = true;

            var deadline = Stopwatch.StartNew();
            var duration = TimeSpan.FromSeconds(seconds);
            while (deadline.Elapsed < duration && processor.IsAlive)
            {
                if (token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100))) break;
            }
            var elapsedSeconds = deadline.Elapsed.TotalSeconds;

            var stopError = NativeEtw.StopSession(sessionHandle, sessionName, propsPtr);
            if (stopError is not (0 or NativeEtw.ErrorWmiInstanceNotFound))
                throw new Win32Exception(unchecked((int)stopError));
            sessionStopped = true;

            if (!processor.Join(TimeSpan.FromSeconds(8)))
                return DpcLatencyReport.Failed(Str.T("Str.DpcTimeout"));
            if (token.IsCancellationRequested) return DpcLatencyReport.Failed(Str.T("Str.DpcCancelled"));
            if (processingError is not null)
                return DpcLatencyReport.Failed(PrivacyScrub.Sanitize(processingError.Message));
            if (elapsedSeconds < seconds || stopError != 0 || NativeEtw.LostEvents(propsPtr))
                return DpcLatencyReport.Failed(Str.T("Str.DpcReadFailed"));

            return samples.Build(seconds, elapsedSeconds);
        }
        catch (Exception ex)
        {
            return DpcLatencyReport.Failed(PrivacyScrub.Sanitize(ex.Message));
        }
        finally
        {
            if (sessionStarted && !sessionStopped)
            {
                try { NativeEtw.StopSession(sessionHandle, sessionName, propsPtr); } catch { }
            }
            if (traceHandle != NativeEtw.InvalidTraceHandle)
            {
                try { NativeEtw.CloseTrace(traceHandle); } catch { }
            }
            if (processor is { IsAlive: true })
            {
                try { processor.Join(TimeSpan.FromSeconds(2)); } catch { }
            }
            if (!processorOwnsLogfile)
            {
                if (loggerNamePtr != IntPtr.Zero) Marshal.FreeHGlobal(loggerNamePtr);
                if (logfilePtr != IntPtr.Zero) Marshal.FreeHGlobal(logfilePtr);
            }
            if (propsPtr != IntPtr.Zero) Marshal.FreeHGlobal(propsPtr);
        }
    }

    private static void HandleNativeEvent(IntPtr recordPtr, long qpcFrequency, SampleCollector samples)
    {
        if (recordPtr == IntPtr.Zero) return;
        // Verified x64 EVENT_RECORD / EVENT_HEADER offsets (evntcons.h):
        // +4 Flags (ushort), +16 TimeStamp (long), +24 ProviderId (Guid, 16B),
        // +42 Version (byte), +45 Opcode (byte), +86 UserDataLength (ushort), +96 UserData (IntPtr).
        Span<byte> guidBytes = stackalloc byte[16];
        for (var i = 0; i < 16; i++)
            guidBytes[i] = Marshal.ReadByte(recordPtr, 24 + i);
        var providerId = new Guid(guidBytes);
        if (providerId != PerfInfoTaskGuid && providerId != ImageTaskGuid)
            return;

        var flags = unchecked((ushort)Marshal.ReadInt16(recordPtr, 4));
        var pointerSize = (flags & NativeEtw.EventHeaderFlag64BitHeader) != 0 ? 8 : 4;
        var timestamp = Marshal.ReadInt64(recordPtr, 16);
        var version = Marshal.ReadByte(recordPtr, 42);
        var opcode = Marshal.ReadByte(recordPtr, 45);
        var dataLen = unchecked((ushort)Marshal.ReadInt16(recordPtr, 86));
        var dataPtr = Marshal.ReadIntPtr(recordPtr, 96);
        if (dataLen == 0 || dataPtr == IntPtr.Zero) return;

        if (providerId == PerfInfoTaskGuid)
        {
            if (opcode is not (66 or 67 or 68 or 69 or 50) || dataLen < 8 + pointerSize) return;
            Span<byte> perfPayload = stackalloc byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(perfPayload, Marshal.ReadInt64(dataPtr));
            if (pointerSize == 8) BinaryPrimitives.WriteInt64LittleEndian(perfPayload[8..], Marshal.ReadInt64(dataPtr, 8));
            else BinaryPrimitives.WriteInt32LittleEndian(perfPayload[8..], Marshal.ReadInt32(dataPtr, 8));
            ProcessEventRecord(providerId, opcode, version, pointerSize, timestamp, perfPayload[..(8 + pointerSize)], qpcFrequency, samples);
            return;
        }

        if (opcode is not (10 or 3 or 4)) return;
        var payload = new byte[dataLen];
        Marshal.Copy(dataPtr, payload, 0, dataLen);
        ProcessEventRecord(providerId, opcode, version, pointerSize, timestamp, payload, qpcFrequency, samples);
    }

    /// <summary>纯托管内核 ETW 负载解析（供原生回调与单元测试共用）。</summary>
    internal static void ProcessEventRecord(
        Guid providerId, byte opcode, byte version, int pointerSize,
        long eventTimestampQpc, ReadOnlySpan<byte> payload, long qpcFrequency, SampleCollector samples)
    {
        if (pointerSize is not (4 or 8)) return;

        if (providerId == PerfInfoTaskGuid)
        {
            // DPC (68), ThreadedDPC (66), TimerDPC (69), ISR (67), ISR-MSI (50)
            if (opcode is not (66 or 67 or 68 or 69 or 50)) return;
            if (payload.Length < 8 + pointerSize || qpcFrequency <= 0) return;

            var initialQpc = BinaryPrimitives.ReadInt64LittleEndian(payload);
            if (eventTimestampQpc < initialQpc) return;
            var routine = ReadPointer(payload.Slice(8), pointerSize);
            var elapsedMs = (eventTimestampQpc - initialQpc) * 1000.0 / qpcFrequency;

            if (opcode is 67 or 50) samples.AddIsr(routine, elapsedMs);
            else samples.AddDpc(routine, elapsedMs);
            return;
        }

        if (providerId == ImageTaskGuid)
        {
            // Load (10), DCStart (3), DCEnd (4)
            if (opcode is not (10 or 3 or 4)) return;
            if (payload.Length < pointerSize * 2) return;

            var imageBase = ReadPointer(payload, pointerSize);
            var imageSize = unchecked((uint)ReadPointer(payload.Slice(pointerSize), pointerSize));
            var fileNameOffset = version >= 2
                ? 0x2C + 3 * (pointerSize - 4)
                : version == 1
                    ? 0x0C + 2 * (pointerSize - 4)
                    : -1;
            if (fileNameOffset < 0 || fileNameOffset + 2 > payload.Length) return;

            var fileName = ReadNullTerminatedUtf16(payload.Slice(fileNameOffset));
            if (!string.IsNullOrWhiteSpace(fileName))
                samples.AddImage(imageBase, imageSize, fileName);
        }
    }

    private static ulong ReadPointer(ReadOnlySpan<byte> span, int pointerSize)
        => pointerSize == 8
            ? BinaryPrimitives.ReadUInt64LittleEndian(span)
            : BinaryPrimitives.ReadUInt32LittleEndian(span);

    private static string ReadNullTerminatedUtf16(ReadOnlySpan<byte> bytes)
    {
        var charCount = 0;
        while (charCount * 2 + 1 < bytes.Length)
        {
            if (bytes[charCount * 2] == 0 && bytes[charCount * 2 + 1] == 0) break;
            charCount++;
        }
        return charCount == 0 ? string.Empty : Encoding.Unicode.GetString(bytes.Slice(0, charCount * 2));
    }

    /// <summary>通过独立管理员进程采样，避免重启整个 GUI；结果走临时 JSON 文件。</summary>
    public static async Task<DpcLatencyReport> MeasureElevatedAsync(int seconds, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return DpcLatencyReport.Failed(Str.T("Str.DpcCancelled"));
        if (seconds is < MinSeconds or > MaxSeconds)
            return DpcLatencyReport.Failed(Str.T("Str.DpcDurationInvalid", MinSeconds, MaxSeconds));
        if (AdminHelper.IsAdministrator()) return await MeasureAsync(seconds, token).ConfigureAwait(false);
        var stage = "launch";
        var outPath = Path.Combine(UserDataPaths.Root, $"dpc-latency-{Guid.NewGuid():N}.json");
        var stopPath = outPath + ".stop";
        var removeFiles = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            token.ThrowIfCancellationRequested();
            using var process = AdminHelper.StartDpc(seconds, outPath);
            stage = "measure";
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(seconds + 45));
            try { await process.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    removeFiles = false;
                    File.WriteAllText(stopPath, "stop");
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    try { await process.WaitForExitAsync(stop.Token).ConfigureAwait(false); removeFiles = true; }
                    catch (OperationCanceledException) { /* Keep the stop signal available for the worker. */ }
                }
                return DpcLatencyReport.Failed(new OperationIssue(stage, token.IsCancellationRequested ? FailureKind.Cancelled : FailureKind.Timeout, WriteState.None));
            }
            stage = "receipt";
            if (!File.Exists(outPath) || process.ExitCode is not (0 or 1))
                return DpcLatencyReport.Failed(new OperationIssue(stage, process.ExitCode == 0 ? FailureKind.Receipt :
                    OperationIssue.ExitKind(process.ExitCode), WriteState.None, process.ExitCode));
            if (new FileInfo(outPath).Length > 256 * 1024) throw new InvalidDataException();
            var json = await File.ReadAllTextAsync(outPath, token).ConfigureAwait(false);
            return ReadWorkerReport(json, seconds, process.ExitCode);
        }
        catch (Exception ex) { return DpcLatencyReport.Failed(OperationIssue.From(ex, stage)); }
        finally
        {
            if (removeFiles)
            {
                try { File.Delete(outPath); File.Delete(stopPath); } catch { }
            }
        }
    }

    internal static DpcLatencyReport ReadWorkerReport(string json, int seconds, int exitCode)
    {
        try
        {
            var report = JsonSerializer.Deserialize<DpcLatencyReport>(json);
            if (report is not null && report.Drivers is { Count: <= 12 } && report.Drivers.All(d =>
                    d is not null && !string.IsNullOrWhiteSpace(d.Module) && d.Module.Length <= 260 &&
                    d.DpcCount >= 0 && d.IsrCount >= 0 && d.DpcMaxMs >= 0 && d.IsrMaxMs >= 0) &&
                !RecoveryValueGuard.ContainsCredential(json))
            {
                if (exitCode == 0 && report.Ok && report.DurationSeconds == seconds && report.ProcessorCount > 0 &&
                    report.DpcCount >= 0 && report.IsrCount >= 0 && (long)report.DpcCount + report.IsrCount > 0 &&
                    report.DpcMaxMs >= 0 && report.IsrMaxMs >= 0 && report.Severity is "high" or "watch" or "good")
                    return report;
                if (exitCode == 1 && !report.Ok && !string.IsNullOrWhiteSpace(report.Error))
                    return FailedWorker(report);
            }
        }
        catch (JsonException) { }
        return DpcLatencyReport.Failed(new OperationIssue("receipt", FailureKind.Receipt, WriteState.None, exitCode));

        static DpcLatencyReport FailedWorker(DpcLatencyReport report) => DpcLatencyReport.Failed(OperationDiagnostics.Scrub(report.Error))
            with { Issue = new("measure", FailureKind.Exit, WriteState.None, 1) };
    }

    internal static bool ValidReportPath(string reportPath)
    {
        const string prefix = "dpc-latency-";
        var name = Path.GetFileNameWithoutExtension(reportPath);
        return Path.IsPathFullyQualified(reportPath) && name.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name[prefix.Length..], "N", out _) && Path.GetExtension(reportPath) == ".json" &&
            string.Equals(Path.GetDirectoryName(reportPath), UserDataPaths.Root, StringComparison.OrdinalIgnoreCase);
    }

    internal static int RunElevatedWorker(string duration, string reportPath, string parentPid, string parentStarted)
    {
        try
        {
            if (!AdminHelper.IsAdministrator() || !int.TryParse(duration, out var seconds)
                || seconds is < MinSeconds or > MaxSeconds || !int.TryParse(parentPid, out var pid)
                || !long.TryParse(parentStarted, out var ticks) || !ValidReportPath(reportPath)) return 2;
            using var parent = Process.GetProcessById(pid);
            if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != ticks) return 2;
            using var cancelled = new CancellationTokenSource();
            using var finished = new CancellationTokenSource();
            var stopPath = reportPath + ".stop";
            var monitor = Task.Run(() => WatchParentAsync(parent, stopPath, cancelled, finished.Token));
            DpcLatencyReport report;
            try { report = Measure(seconds, cancelled.Token, isAdmin: true); }
            finally { finished.Cancel(); monitor.GetAwaiter().GetResult(); }
            if (cancelled.IsCancellationRequested || parent.HasExited || File.Exists(stopPath)) return 1;
            using var output = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(output, report);
            output.Flush(flushToDisk: true);
            return report.Ok ? 0 : 1;
        }
        catch { return 2; }
    }

    private static async Task WatchParentAsync(Process parent, string stopPath, CancellationTokenSource cancelled, CancellationToken finished)
    {
        try
        {
            while (!parent.HasExited && !File.Exists(stopPath))
                await Task.Delay(100, finished).ConfigureAwait(false);
            cancelled.Cancel();
        }
        catch (OperationCanceledException) when (finished.IsCancellationRequested) { }
        catch { cancelled.Cancel(); }
    }

    internal sealed class SampleCollector
    {
        private readonly List<KernelModule> _modules;
        private readonly Dictionary<ulong, Bucket> _samplesByRoutine = new();
        private readonly object _gate = new();

        public SampleCollector(IReadOnlyList<KernelModule> modules)
            => _modules = modules.Where(m => m.Base != 0 && m.Size > 0).ToList();

        public void AddDpc(ulong routine, double ms) => Add(routine, ms, false);
        public void AddIsr(ulong routine, double ms) => Add(routine, ms, true);

        public void AddImage(ulong imageBase, uint imageSize, string? fileName)
        {
            if (imageBase == 0 || imageSize == 0 || string.IsNullOrWhiteSpace(fileName)) return;
            lock (_gate)
            {
                if (_modules.Any(m => m.Base == imageBase)) return;
                _modules.Add(new KernelModule(imageBase, imageSize, Path.GetFileName(fileName)));
            }
        }

        private void Add(ulong routine, double ms, bool isr)
        {
            if (double.IsNaN(ms) || double.IsInfinity(ms) || ms < 0) return;
            lock (_gate)
            {
                if (!_samplesByRoutine.TryGetValue(routine, out var bucket)) _samplesByRoutine[routine] = bucket = new();
                if (isr)
                {
                    bucket.IsrCount++;
                    bucket.IsrTotalMs += ms;
                    bucket.IsrMaxMs = Math.Max(bucket.IsrMaxMs, ms);
                }
                else
                {
                    bucket.DpcCount++;
                    bucket.DpcTotalMs += ms;
                    bucket.DpcMaxMs = Math.Max(bucket.DpcMaxMs, ms);
                }
            }
        }

        public DpcLatencyReport Build(int requestedSeconds, double elapsedSeconds)
        {
            lock (_gate)
            {
                // 采样结束后统一归属，避免 DPC 先于 ImageLoad 到达时被永久记成 Unknown。
                var modules = _modules.OrderByDescending(m => m.Base).ToList();
                var buckets = new Dictionary<string, Bucket>(StringComparer.OrdinalIgnoreCase);
                var totals = new Bucket();
                foreach (var (routine, sample) in _samplesByRoutine)
                {
                    var module = KernelModuleMap.Resolve(modules, routine);
                    if (!buckets.TryGetValue(module, out var bucket))
                        buckets[module] = bucket = new Bucket();
                    bucket.Add(sample);
                    totals.Add(sample);
                }
                var drivers = buckets
                    .Select(pair => new DpcDriverSample(pair.Key, pair.Value.DpcCount, pair.Value.IsrCount,
                        Round(pair.Value.DpcTotalMs), Round(pair.Value.DpcMaxMs),
                        Round(pair.Value.IsrTotalMs), Round(pair.Value.IsrMaxMs)))
                    .OrderByDescending(d => d.DpcTotalMs + d.IsrTotalMs)
                    .ThenByDescending(d => d.DpcMaxMs)
                    .Take(12).ToList();
                var cpuWindowMs = Math.Max(1, elapsedSeconds) * 1000.0 * Math.Max(1, Environment.ProcessorCount);
                var dpcCpu = Round(totals.DpcTotalMs / cpuWindowMs * 100);
                var isrCpu = Round(totals.IsrTotalMs / cpuWindowMs * 100);
                var (verdict, severity) = DpcVerdict(totals.DpcMaxMs, dpcCpu, totals.DpcTotalMs);
                var hasSamples = totals.DpcCount + totals.IsrCount > 0;
                return new DpcLatencyReport(hasSamples, DateTimeOffset.Now, requestedSeconds,
                    Environment.ProcessorCount, Round(totals.DpcTotalMs), Round(totals.DpcMaxMs), Round(totals.IsrTotalMs), Round(totals.IsrMaxMs),
                    totals.DpcCount, totals.IsrCount, dpcCpu, isrCpu, drivers, verdict, severity,
                    hasSamples ? null : Str.T("Str.DpcNoSamples"));
            }
        }

        private static (string Text, string Severity) DpcVerdict(double maxMs, double cpuPercent, double totalMs)
        {
            _ = totalMs; // 累计值随采样长度增长，不参与阈值判断，避免 30 秒正常样本被误报。
            return maxMs >= 10 || cpuPercent >= 8 ? (Str.T("Str.DpcVerdictHigh"), "high")
                : maxMs >= 2 || cpuPercent >= 3 ? (Str.T("Str.DpcVerdictWatch"), "watch")
                : (Str.T("Str.DpcVerdictGood"), "good");
        }
        private static double Round(double value) => Math.Round(value, 2);
        private sealed class Bucket
        {
            public int DpcCount; public int IsrCount;
            public double DpcTotalMs; public double DpcMaxMs;
            public double IsrTotalMs; public double IsrMaxMs;

            public void Add(Bucket other)
            {
                DpcCount += other.DpcCount;
                IsrCount += other.IsrCount;
                DpcTotalMs += other.DpcTotalMs;
                IsrTotalMs += other.IsrTotalMs;
                DpcMaxMs = Math.Max(DpcMaxMs, other.DpcMaxMs);
                IsrMaxMs = Math.Max(IsrMaxMs, other.IsrMaxMs);
            }
        }
    }

    internal readonly record struct KernelModule(ulong Base, uint Size, string Name);

    internal static class KernelModuleMap
    {
        private const int SystemModuleInformation = 11;
        private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

        public static IReadOnlyList<KernelModule> Capture()
        {
            try
            {
                var size = 0;
                var status = NtQuerySystemInformation(SystemModuleInformation, IntPtr.Zero, 0, out size);
                if (status != StatusInfoLengthMismatch && status != 0) return Array.Empty<KernelModule>();
                size = Math.Max(size, 64 * 1024);
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    var buffer = Marshal.AllocHGlobal(size);
                    try
                    {
                        status = NtQuerySystemInformation(SystemModuleInformation, buffer, size, out var needed);
                        if (status == StatusInfoLengthMismatch) { size = Math.Max(needed, size * 2); continue; }
                        if (status != 0) return Array.Empty<KernelModule>();
                        var count = Marshal.ReadInt32(buffer);
                        var list = new List<KernelModule>(count);
                        var first = IntPtr.Add(buffer, IntPtr.Size);
                        // RTL_PROCESS_MODULE_INFORMATION: 指针字段在前，不能依赖整个结构体的
                        // 托管布局（x64 下曾把 ImageBase 读成 0）。按公开偏移逐个字段取。
                        var pointerBytes = IntPtr.Size;
                        var stride = 3 * pointerBytes + 16 + 256;
                        for (var i = 0; i < count; i++)
                        {
                            var info = IntPtr.Add(first, i * stride);
                            var imageBase = unchecked((ulong)Marshal.ReadIntPtr(info, 2 * pointerBytes).ToInt64());
                            var imageSize = unchecked((uint)Marshal.ReadInt32(info, 3 * pointerBytes));
                            var nameOffset = Marshal.ReadInt16(info, 3 * pointerBytes + 14) & 0xFFFF;
                            var path = new byte[256];
                            Marshal.Copy(IntPtr.Add(info, 3 * pointerBytes + 16), path, 0, path.Length);
                            nameOffset = Math.Min(nameOffset, path.Length);
                            var end = Array.IndexOf(path, (byte)0, nameOffset);
                            if (end < 0) end = path.Length;
                            var name = Encoding.ASCII.GetString(path, nameOffset, end - nameOffset);
                            if (name.Length == 0) name = "ntoskrnl.exe";
                            list.Add(new KernelModule(imageBase, imageSize, Path.GetFileName(name)));
                        }
                        return list;
                    }
                    finally { Marshal.FreeHGlobal(buffer); }
                }
            }
            catch { }
            return Array.Empty<KernelModule>();
        }

        public static string Resolve(IReadOnlyList<KernelModule> modules, ulong address)
        {
            if (address == 0) return "Unknown";
            foreach (var module in modules)
            {
                if (address >= module.Base && address < module.Base + module.Size)
                    return module.Name;
            }
            return "Unknown";
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returnLength);
    }

    private static class NativeEtw
    {
        public const uint EventTraceRealTimeMode = 0x00000100;
        public const uint EventTraceSystemLoggerMode = 0x02000000;
        public const uint WnodeFlagTracedGuid = 0x00020000;
        public const uint EventTraceFlagImageLoad = 0x00000004;
        public const uint EventTraceFlagDpc = 0x00000020;
        public const uint EventTraceFlagInterrupt = 0x00000040;
        public const uint EventTraceControlStop = 1;
        public const uint ErrorWmiInstanceNotFound = 4201;
        public const uint ProcessTraceModeRealTime = 0x00000100;
        public const uint ProcessTraceModeRawTimestamp = 0x00001000;
        public const uint ProcessTraceModeEventRecord = 0x10000000;
        public const ushort EventHeaderFlag64BitHeader = 0x0040;
        public const int EventTraceLogfileWSizeX64 = 448;
        public const ulong InvalidTraceHandle = ulong.MaxValue;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate void EventRecordCallback(IntPtr eventRecord);

        public static IntPtr AllocZeroed(int size)
        {
            var ptr = Marshal.AllocHGlobal(size);
            var zeros = new byte[size];
            Marshal.Copy(zeros, 0, ptr, size);
            return ptr;
        }

        public static uint StopSession(ulong sessionHandle, string sessionName, IntPtr propsPtr)
            => ControlTraceW(sessionHandle, sessionName, propsPtr, EventTraceControlStop);

        public static bool LostEvents(IntPtr propsPtr) => Marshal.ReadInt32(propsPtr, 88) != 0 // EventsLost
            || Marshal.ReadInt32(propsPtr, 100) != 0; // RealTimeBuffersLost

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        public static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        public static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern ulong OpenTraceW(IntPtr logfile);

        [DllImport("advapi32.dll")]
        public static extern uint ProcessTrace([In] ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

        [DllImport("advapi32.dll")]
        public static extern uint CloseTrace(ulong traceHandle);

        [DllImport("kernel32.dll")]
        public static extern bool QueryPerformanceFrequency(out long frequency);
    }
}
