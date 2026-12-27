using System.Buffers.Binary;
using System.IO;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class AudioPreviewDspTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ft-audio-audit-").FullName;

    public AudioPreviewDspTests() => Str.HeadlessChinese = true;

    public void Dispose()
    {
        Str.HeadlessChinese = false;
        AudioPreviewPlayer.PlayOverride = null;
        AudioPreviewPlayer.Stop();
        AudioEqualizerService.EngineOverride = null;
        AudioEqualizerService.EngineProbeOverride = null;
        AudioEqualizerService.BackupDirOverride = null;
        AudioEqualizerService.OutputsOverride = null;
        AudioEqualizerService.DefaultOutputOverride = null;
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Reference_wav_is_valid_48khz_16bit_mono_pcm_and_non_silent()
    {
        var wav = AudioPreviewDsp.ReferenceWav;
        Assert.Equal(44 + AudioPreviewDsp.ReferenceSampleCount * 2, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.Equal(AudioPreviewDsp.SampleRate, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34, 2)));

        var rms = Math.Sqrt(AudioPreviewDsp.ReferencePcm.ToArray().Select(x => (double)x * x).Average());
        Assert.InRange(rms, 0.01, 0.45);
    }

    [Theory]
    [InlineData(63.0, 1, -6.0)]
    [InlineData(1000.0, 5, 0.0)]
    [InlineData(4000.0, 7, 6.0)]
    public void Linear_phase_graphic_eq_matches_target_band_gain_and_effective_preamp(double freqHz, int bandIndex, double bandGainDb)
    {
        var gains = new double[10];
        gains[bandIndex] = bandGainDb;
        const double preamp = 0;

        // 构造纯正弦波（1.0 秒），截掉首尾稳态后验证 RMS 增益与 Equalizer APO GraphicEQ 目标值一致。
        var samples = new float[AudioPreviewDsp.SampleRate];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = 0.4f * (float)Math.Sin(2.0 * Math.PI * freqHz * i / AudioPreviewDsp.SampleRate);

        var filtered = AudioPreviewDsp.ApplyGraphicEq(samples, gains, preamp);
        var inRms = Rms(samples.AsSpan(10000, 28000));
        var outRms = Rms(filtered.AsSpan(10000, 28000));
        var actualDb = 20.0 * Math.Log10(outRms / inRms);
        var expectedDb = AudioPreviewDsp.GainDbAt(freqHz, gains, preamp);

        Assert.InRange(actualDb, expectedDb - 0.5, expectedDb + 0.5);
    }

    [Fact]
    public void Tuned_render_differs_from_reference_and_respects_player_override_lifecycle()
    {
        var tuned = GameAudioProfile.Compute(new GameAudioTuning(WindNoise: 100, Footstep: 100, ExplosionTamer: 60));
        var wav = AudioPreviewDsp.RenderTunedWav(tuned);
        Assert.Equal(AudioPreviewDsp.ReferenceWav.Length, wav.Length);
        Assert.NotEqual(AudioPreviewDsp.ReferenceWav, wav);

        var events = new List<int?>();
        AudioPreviewPlayer.PlayOverride = bytes => events.Add(bytes?.Length);
        Assert.True(AudioPreviewPlayer.PlayLoop(wav));
        Assert.True(AudioPreviewPlayer.IsPlaying);
        AudioPreviewPlayer.Stop();
        Assert.False(AudioPreviewPlayer.IsPlaying);
        Assert.Equal(new int?[] { wav.Length, null }, events);
    }

    [Fact]
    public void Audit_status_is_read_only_and_detects_missing_engine_mismatch_and_drift()
    {
        AudioEqualizerService.BackupDirOverride = Path.Combine(_root, "eq-backup");
        AudioEqualizerService.EngineProbeOverride = () => null;
        AudioEqualizerService.DefaultOutputOverride = () => null;
        var missing = AudioEqualizerService.AuditStatus();
        Assert.False(missing.EngineInstalled);
        Assert.Equal(Str.T("Str.EqAuditNoEngine"), missing.Summary);

        var cfgDir = Path.Combine(_root, "apo", "config");
        Directory.CreateDirectory(cfgDir);
        var mainPath = Path.Combine(cfgDir, "config.txt");
        File.WriteAllText(mainPath, "# user config\n");
        var toolPath = Path.Combine(_root, "apo", "DeviceSelector.exe");
        File.WriteAllText(toolPath, "");

        var devA = new AudioOutput(Guid.NewGuid().ToString("B"), "Headset A");
        var devB = new AudioOutput(Guid.NewGuid().ToString("B"), "Speaker B");
        AudioEqualizerService.EngineProbeOverride = null;
        AudioEqualizerService.EngineOverride = new EqualizerEngine(Path.Combine(_root, "apo"), cfgDir, toolPath);
        AudioEqualizerService.OutputsOverride = () => [devA, devB];
        AudioEqualizerService.DefaultOutputOverride = () => devA;

        var notApplied = AudioEqualizerService.AuditStatus();
        Assert.True(notApplied.EngineInstalled);
        Assert.False(notApplied.IncludeAttached);
        Assert.Equal(Str.T("Str.EqAuditNotApplied"), notApplied.Summary);

        AudioEqualizerService.Apply(new EqualizerSettings(devA.Id, new double[10], 0, true));
        var ready = AudioEqualizerService.AuditStatus();
        Assert.True(ready.IncludeAttached && ready.IncludeHashIntact && !ready.OutputMismatch);
        Assert.Contains("Headset A", ready.Summary);

        AudioEqualizerService.DefaultOutputOverride = () => devB;
        var mismatch = AudioEqualizerService.AuditStatus();
        Assert.True(mismatch.OutputMismatch);
        Assert.Contains("Speaker B", mismatch.Summary);

        // 外部改写我们的 include 文件后，只读体检必须如实报漂移，绝不静默覆盖
        var ownPath = Path.Combine(cfgDir, "FpsTune-Equalizer.txt");
        var tampered = "# externally edited\n";
        File.WriteAllText(ownPath, tampered);
        var drifted = AudioEqualizerService.AuditStatus();
        Assert.False(drifted.IncludeHashIntact);
        Assert.Equal(Str.T("Str.EqAuditDrifted"), drifted.Summary);
        Assert.Equal(tampered, File.ReadAllText(ownPath));

        // 旁路模式（Enabled=false）应报告旁路而不是“已生效”
        var receiptPath = Path.Combine(_root, "eq-backup", "receipt.json");
        File.Delete(ownPath);
        File.WriteAllText(mainPath, "# user config\n");
        File.Delete(receiptPath);
        AudioEqualizerService.DefaultOutputOverride = () => devA;
        AudioEqualizerService.Apply(new EqualizerSettings(devA.Id, new double[10], 0, false));
        var bypassed = AudioEqualizerService.AuditStatus();
        Assert.Equal(Str.T("Str.EqAuditBypassed", "Headset A"), bypassed.Summary);

        // 回执损坏必须报告损坏，不误导为“尚未写入”
        File.WriteAllText(receiptPath, "{broken-json");
        var corrupt = AudioEqualizerService.AuditStatus();
        Assert.Equal(Str.T("Str.EqAuditCorruptReceipt"), corrupt.Summary);

        // 无回执但残留自有配置，应报告未登记配置
        File.Delete(receiptPath);
        var unreg = AudioEqualizerService.AuditStatus();
        Assert.Equal(Str.T("Str.EqAuditUnregistered"), unreg.Summary);

        // 删掉自有文件仅在 config.txt 残留 Include 行，也必须检出未登记挂载
        File.Delete(ownPath);
        File.WriteAllText(mainPath, "Include: FpsTune-Equalizer.txt\n");
        var unregInclude = AudioEqualizerService.AuditStatus();
        Assert.Equal(Str.T("Str.EqAuditUnregistered"), unregInclude.Summary);

        // config.txt 缺失应报配置缺失，不误报“未安装”
        File.Delete(mainPath);
        var missingCfg = AudioEqualizerService.AuditStatus();
        Assert.Equal(Str.T("Str.EqAuditConfigMissing"), missingCfg.Summary);
    }

    [Fact]
    public void Apply_graphic_eq_honors_cancellation_token()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            AudioPreviewDsp.ApplyGraphicEq(AudioPreviewDsp.ReferencePcm, new double[10], 0, cts.Token));
    }

    private static double Rms(ReadOnlySpan<float> data)
    {
        double sum = 0;
        for (var i = 0; i < data.Length; i++)
            sum += (double)data[i] * data[i];
        return Math.Sqrt(sum / data.Length);
    }
}
