using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 「游戏听声」本地离线试听引擎（零外部依赖、零版权音频资源）：
/// 1. 用确定性算法合成约 5.6 秒 48 kHz 战术场景参考音（持续风噪 + 清晰脚步 + 突发枪声冲击）；
/// 2. 用线性相位 FFT 卷积实现与 Equalizer APO <c>GraphicEQ</c> 同口径的对数频率分段幅频响应 + 等效前级；
/// 3. 经系统 <c>winmm.dll!PlaySoundW</c> 内存异步循环播放，支持原声与调校后即时切换，离开页面自动停止。
/// </summary>
public static class AudioPreviewDsp
{
    public const int SampleRate = 48_000;
    public const int ReferenceSampleCount = 268_800; // 5.6 s @ 48 kHz

    private const int KernelFftSize = 32768;
    private const int KernelTapCount = 16385;
    private const int KernelHalfTap = KernelTapCount / 2;
    private const int ConvolveFftSize = 32768;
    private const int ConvolveStep = ConvolveFftSize - KernelTapCount + 1;

    private static readonly double[] LogFreqs =
        EqualizerSettings.Frequencies.Select(Math.Log2).ToArray();

    private static readonly Lazy<float[]> ReferenceSamples = new(GenerateReferencePcm);
    private static readonly Lazy<byte[]> ReferenceWavBytes = new(() => EncodeWav(ReferenceSamples.Value));

    /// <summary>只读参考场景 PCM（归一化到 [-1, 1]）。</summary>
    public static ReadOnlySpan<float> ReferencePcm => ReferenceSamples.Value;

    /// <summary>原声参考 WAV 字节（48 kHz / 16-bit / Mono），可直接播放。</summary>
    public static byte[] ReferenceWav => ReferenceWavBytes.Value;

    /// <summary>
    /// 按 Equalizer APO GraphicEQ 同口径计算给定频率的目标增益（dB）：
    /// 31.5 Hz 以下与 16 kHz 以上平延，中间按 log2(f) 线性插值，并叠加等效前级。
    /// </summary>
    public static double GainDbAt(double frequencyHz, IReadOnlyList<double> gainsDb, double preampDb = 0)
    {
        if (gainsDb is null || gainsDb.Count != EqualizerSettings.Frequencies.Length)
            throw new ArgumentException("Expected 10 equalizer band gains.", nameof(gainsDb));

        var clamped = new double[gainsDb.Count];
        var maxGain = 0.0;
        for (var i = 0; i < gainsDb.Count; i++)
        {
            var g = double.IsFinite(gainsDb[i]) ? Math.Clamp(gainsDb[i], -12, 12) : 0;
            clamped[i] = g;
            if (g > maxGain) maxGain = g;
        }
        var effectivePreamp = Math.Min(double.IsFinite(preampDb) ? Math.Clamp(preampDb, -24, 0) : 0, -maxGain);

        double bandGain;
        if (frequencyHz <= EqualizerSettings.Frequencies[0])
        {
            bandGain = clamped[0];
        }
        else if (frequencyHz >= EqualizerSettings.Frequencies[^1])
        {
            bandGain = clamped[^1];
        }
        else
        {
            var logF = Math.Log2(frequencyHz);
            var idx = 0;
            while (idx < LogFreqs.Length - 2 && logF > LogFreqs[idx + 1])
                idx++;
            var t = (logF - LogFreqs[idx]) / (LogFreqs[idx + 1] - LogFreqs[idx]);
            bandGain = clamped[idx] + t * (clamped[idx + 1] - clamped[idx]);
        }

        return bandGain + effectivePreamp;
    }

    /// <summary>构造线性相位 FIR 卷积核（与 GraphicEQ 幅频响应对齐）。</summary>
    internal static float[] BuildLinearPhaseKernel(IReadOnlyList<double> gainsDb, double preampDb)
    {
        var spec = new Complex[KernelFftSize];
        var half = KernelFftSize / 2;
        for (var k = 0; k <= half; k++)
        {
            var freq = k * (double)SampleRate / KernelFftSize;
            var db = GainDbAt(freq, gainsDb, preampDb);
            var mag = Math.Pow(10.0, db / 20.0);
            spec[k] = new Complex(mag, 0);
            if (k > 0 && k < half)
                spec[KernelFftSize - k] = spec[k];
        }

        Fft(spec, inverse: true);

        var kernel = new float[KernelTapCount];
        for (var n = 0; n < KernelTapCount; n++)
        {
            var src = (n - KernelHalfTap + KernelFftSize) % KernelFftSize;
            var window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * n / (KernelTapCount - 1));
            kernel[n] = (float)(spec[src].Real * window);
        }
        return kernel;
    }

    /// <summary>用重叠相加（Overlap-Add）线性相位卷积对任意 PCM 应用 10 段 GraphicEQ。</summary>
    public static float[] ApplyGraphicEq(ReadOnlySpan<float> source, IReadOnlyList<double> gainsDb, double preampDb,
        CancellationToken ct = default)
    {
        if (source.Length == 0) return [];
        ct.ThrowIfCancellationRequested();
        var kernel = BuildLinearPhaseKernel(gainsDb, preampDb);
        ct.ThrowIfCancellationRequested();
        var kernelFreq = new Complex[ConvolveFftSize];
        for (var i = 0; i < kernel.Length; i++)
            kernelFreq[i] = new Complex(kernel[i], 0);
        Fft(kernelFreq, inverse: false);

        var padded = new float[source.Length + KernelTapCount - 1];
        var block = new Complex[ConvolveFftSize];
        for (var offset = 0; offset < source.Length; offset += ConvolveStep)
        {
            ct.ThrowIfCancellationRequested();
            Array.Clear(block);
            var count = Math.Min(ConvolveStep, source.Length - offset);
            for (var i = 0; i < count; i++)
                block[i] = new Complex(source[offset + i], 0);

            Fft(block, inverse: false);
            for (var i = 0; i < ConvolveFftSize; i++)
                block[i] *= kernelFreq[i];
            Fft(block, inverse: true);

            var outLen = Math.Min(ConvolveFftSize, padded.Length - offset);
            for (var i = 0; i < outLen; i++)
                padded[offset + i] += (float)block[i].Real;
        }

        var output = new float[source.Length];
        for (var i = 0; i < source.Length; i++)
            output[i] = Math.Clamp(padded[i + KernelHalfTap], -1f, 1f);
        return output;
    }

    /// <summary>直接把三旋钮结果渲染为可播放 WAV。</summary>
    public static byte[] RenderTunedWav(GameAudioResult result, CancellationToken ct = default)
        => EncodeWav(ApplyGraphicEq(ReferencePcm, result.Gains, result.Preamp, ct));

    /// <summary>按十段增益与前级把参考场景渲染为可播放 WAV。</summary>
    public static byte[] RenderTunedWav(IReadOnlyList<double> gainsDb, double preampDb, CancellationToken ct = default)
        => EncodeWav(ApplyGraphicEq(ReferencePcm, gainsDb, preampDb, ct));

    /// <summary>编码标准 RIFF PCM 16-bit Mono WAV。</summary>
    public static byte[] EncodeWav(ReadOnlySpan<float> samples)
    {
        var dataBytes = samples.Length * 2;
        var wav = new byte[44 + dataBytes];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(span[8..12]);
        "fmt "u8.CopyTo(span[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span[22..24], 1); // Mono
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..32], SampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..34], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..36], 16);
        "data"u8.CopyTo(span[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..44], dataBytes);

        for (var i = 0; i < samples.Length; i++)
        {
            var clamped = Math.Clamp(samples[i], -1f, 1f);
            var pcm = (short)Math.Round(clamped * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 2)..(46 + i * 2)], pcm);
        }
        return wav;
    }

    /// <summary>
    /// 生成确定性战术参考音频（5.6 秒）：
    /// - 底层持续低频风噪（40–170 Hz），响应「风噪抵消」；
    /// - 两段共 8 声清晰碎石脚步（1.5–4.5 kHz），响应「脚步增强」；
    /// - 2 次中频枪声/冲击（280–1600 Hz），响应「防炸耳」。
    /// </summary>
    private static float[] GenerateReferencePcm()
    {
        var samples = new float[ReferenceSampleCount];
        ulong state = 0x5EED_2026_1222_CAFEul;
        double NextNoise()
        {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            return ((state >> 11) * (1.0 / (1UL << 53))) * 2.0 - 1.0;
        }

        // 1. 低频风噪底床（级联二阶低通，截止约 150 Hz + 慢速呼吸调制）
        double lp1 = 0, lp2 = 0;
        const double windAlpha = 0.019;
        for (var i = 0; i < samples.Length; i++)
        {
            var n = NextNoise();
            lp1 += windAlpha * (n - lp1);
            lp2 += windAlpha * (lp1 - lp2);
            var t = (double)i / SampleRate;
            var gust = 0.72 + 0.28 * Math.Sin(2.0 * Math.PI * 0.36 * t);
            var subTone = 0.055 * Math.Sin(2.0 * Math.PI * 63.0 * t) + 0.035 * Math.Sin(2.0 * Math.PI * 112.0 * t);
            samples[i] += (float)((lp2 * 2.2 + subTone) * gust * 0.30);
        }

        // 2. 八声战术脚步（高频砂砾摩擦 + 轻击瞬态，集中在 1.5–4.5 kHz）
        double[] footstepTimes = [0.45, 0.92, 1.39, 1.86, 3.15, 3.62, 4.09, 4.56];
        var stepLen = (int)(0.075 * SampleRate);
        foreach (var startSec in footstepTimes)
        {
            var start = (int)(startSec * SampleRate);
            double prev = 0, prev2 = 0, hp = 0;
            for (var j = 0; j < stepLen && start + j < samples.Length; j++)
            {
                var u = (double)j / stepLen;
                // 双峰包络：脚跟触地 + 脚掌轻擦
                var env = Math.Sin(Math.PI * Math.Min(1.0, u * 2.4)) * Math.Exp(-u * 4.5)
                    + 0.65 * Math.Sin(Math.PI * Math.Clamp((u - 0.28) / 0.72, 0.0, 1.0)) * Math.Exp(-Math.Max(0, u - 0.28) * 5.0);
                var raw = NextNoise();
                // 简单高通 + 轻低通把能量收束到 1.5–4.5 kHz
                hp = 0.76 * (hp + raw - prev);
                prev = raw;
                var bp = 0.55 * hp + 0.45 * prev2;
                prev2 = bp;
                var t = (double)j / SampleRate;
                var grit = 0.28 * Math.Sin(2.0 * Math.PI * 2650.0 * t) + 0.22 * Math.Sin(2.0 * Math.PI * 3850.0 * t);
                samples[start + j] += (float)((bp * 0.52 + grit * 0.25) * env * 0.36);
            }
        }

        // 3. 两次枪声/爆炸冲击（集中在 300–1600 Hz，明显测试防炸耳）
        double[] shotTimes = [2.45, 5.05];
        var shotLen = (int)(0.26 * SampleRate);
        foreach (var startSec in shotTimes)
        {
            var start = (int)(startSec * SampleRate);
            double sLp = 0, sHp = 0, sPrev = 0;
            for (var j = 0; j < shotLen && start + j < samples.Length; j++)
            {
                var t = (double)j / SampleRate;
                var attack = Math.Min(1.0, t / 0.0025);
                var env = attack * Math.Exp(-t * 17.5);
                var raw = NextNoise();
                sLp += 0.22 * (raw - sLp);
                sHp = 0.92 * (sHp + sLp - sPrev);
                sPrev = sLp;
                var crack = Math.Sin(2.0 * Math.PI * (760.0 - 380.0 * Math.Min(1.0, t * 5.0)) * t);
                samples[start + j] += (float)((sHp * 0.85 + crack * 0.35) * env * 0.72);
            }
        }

        // 首尾 30ms 淡入淡出，循环无缝无爆音
        var fade = (int)(0.03 * SampleRate);
        for (var i = 0; i < fade; i++)
        {
            var w = (float)i / fade;
            samples[i] *= w;
            samples[samples.Length - 1 - i] *= w;
        }

        for (var i = 0; i < samples.Length; i++)
            samples[i] = Math.Clamp(samples[i], -0.95f, 0.95f);

        return samples;
    }

    private static void Fft(Complex[] buffer, bool inverse)
    {
        var n = buffer.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j) (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
        }

        var sign = inverse ? 1.0 : -1.0;
        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = sign * 2.0 * Math.PI / len;
            var wlen = new Complex(Math.Cos(angle), Math.Sin(angle));
            for (var i = 0; i < n; i += len)
            {
                var w = Complex.One;
                var half = len >> 1;
                for (var j = 0; j < half; j++)
                {
                    var u = buffer[i + j];
                    var v = buffer[i + j + half] * w;
                    buffer[i + j] = u + v;
                    buffer[i + j + half] = u - v;
                    w *= wlen;
                }
            }
        }

        if (inverse)
        {
            var invN = 1.0 / n;
            for (var i = 0; i < n; i++)
                buffer[i] *= invN;
        }
    }
}

/// <summary>
/// 极简零依赖内存 WAV 循环播放器（winmm.dll PlaySoundW）：
/// 播放期间固定字节数组防止 GC 移动，停止或进程退出时自动解除固定。
/// </summary>
internal static class AudioPreviewPlayer
{
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;
    private const uint SndLoop = 0x0008;

    private static readonly object Gate = new();
    private static GCHandle? _pinned;
    private static bool _playing;

    /// <summary>测试注入：接收将要播放的 WAV 字节，null 表示停止。</summary>
    internal static Action<byte[]?>? PlayOverride { get; set; }

    internal static bool IsPlaying
    {
        get { lock (Gate) return _playing; }
    }

    static AudioPreviewPlayer()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
    }

    internal static bool PlayLoop(byte[] wavBytes)
    {
        if (wavBytes is null || wavBytes.Length < 44) return false;
        lock (Gate)
        {
            if (PlayOverride is { } injected)
            {
                _playing = true;
                injected(wavBytes);
                return true;
            }
            StopCore();
            var handle = GCHandle.Alloc(wavBytes, GCHandleType.Pinned);
            var ok = PlaySoundW(handle.AddrOfPinnedObject(), IntPtr.Zero, SndMemory | SndAsync | SndLoop | SndNoDefault);
            if (!ok)
            {
                handle.Free();
                return false;
            }
            _pinned = handle;
            _playing = true;
            return true;
        }
    }

    internal static void Stop()
    {
        lock (Gate)
        {
            if (PlayOverride is { } injected)
            {
                _playing = false;
                injected(null);
                return;
            }
            StopCore();
        }
    }

    private static void StopCore()
    {
        if (_playing || _pinned is not null)
        {
            try { _ = PlaySoundW(IntPtr.Zero, IntPtr.Zero, 0); } catch { /* 退出兜底不抛异常 */ }
        }
        if (_pinned is { IsAllocated: true } pinned)
            pinned.Free();
        _pinned = null;
        _playing = false;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("winmm.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundW(IntPtr pszSound, IntPtr hmod, uint fdwSound);
}
