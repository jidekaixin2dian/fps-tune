namespace FpsTune.Wpf.Services;

/// <summary>
/// 「游戏听声」的三个调音旋钮。三个值都是 0–100 的强度，不是 dB——
/// 用户不需要知道频段，只需要说清楚「风噪大不大、脚步听不清、枪声炸不炸耳」。
/// </summary>
/// <param name="WindNoise">风噪抵消强度：0 不处理，100 把低频轰鸣压到最低。</param>
/// <param name="Footstep">脚步增强强度：0 不处理，100 尽量抬起摩擦与静步声。</param>
/// <param name="ExplosionTamer">防炸耳强度：0 不处理，100 冲击最柔、前级余量最多。</param>
public sealed record GameAudioTuning(double WindNoise = 0, double Footstep = 0, double ExplosionTamer = 0)
{
    /// <summary>三旋钮都在零位，等价于「只要推荐曲线」。</summary>
    public static GameAudioTuning Off { get; } = new();

    /// <summary>
    /// 夹到 0–100 并取整。界面滑块本来就在范围内，但设置文件是可以被手改的，
    /// 越界值进来不能让后面的曲线计算算出 -80 dB 这种没法写的增益。
    /// </summary>
    public GameAudioTuning Normalized() => new(
        Normalize(WindNoise), Normalize(Footstep), Normalize(ExplosionTamer));

    private static double Normalize(double value)
        => double.IsNaN(value) ? 0 : Math.Round(Math.Clamp(value, 0, 100), 0, MidpointRounding.AwayFromZero);
}

/// <summary>
/// 三旋钮算出来的结果。<see cref="Gains"/> 与 <see cref="Preamp"/> 直接就能塞进
/// <see cref="EqualizerSettings"/> 走既有的写入链路；另外三个字段是给界面显示「到底动了多少」用的，
/// 免得用户只看到一排滑块跳变，不知道自己做成了什么。
/// </summary>
/// <param name="Gains">十段增益（dB），顺序与 <see cref="EqualizerSettings.Frequencies"/> 一致。</param>
/// <param name="Preamp">前级（dB，-24–0），已包含峰值抵消与防炸耳余量。</param>
/// <param name="WindCut">相对推荐曲线，低频被压掉多少 dB（正数表示衰减）。</param>
/// <param name="FootstepBoost">相对推荐曲线，4 kHz 被抬起多少 dB。</param>
/// <param name="TamerHeadroom">防炸耳额外留出的前级余量（dB）。</param>
public sealed record GameAudioResult(
    double[] Gains, double Preamp, double WindCut, double FootstepBoost, double TamerHeadroom);

/// <summary>
/// 把「风噪抵消 / 脚步增强 / 防炸耳」翻译成十段均衡曲线。
///
/// 为什么单独放在这里而不是写进界面：这套换算要能被单测逐段钉住（哪一段该降、降多少），
/// 也要能在没有 Equalizer APO、没有声卡的本机跑。界面只负责把旋钮值递进来、把结果画出来。
///
/// 三段处理各自占不同的频段，尽量不互相拆台：
/// - 风噪是 20–200 Hz 的宽带轰鸣，越往极低频压得越狠；
/// - 脚步是 1–8 kHz 的摩擦瞬态，2–4 kHz 抬得最多；
/// - 枪声爆炸的冲击能量在 250 Hz–2 kHz，压这里同时要把 1–2 kHz 让一点给脚步，
///   所以「防炸耳拉满」时脚步会变沉——这是取舍，不是 bug，界面上有对应说明。
/// </summary>
public static class GameAudioProfile
{
    /// <summary>
    /// 十段的推荐起点（dB）。低频略降去掉轰鸣、中高频抬起定位感——
    /// 与预设里的「脚步」曲线取同一组数，免得同一件事出现两套看起来差不多却不一样的值。
    /// </summary>
    public static readonly double[] Recommended = [-4, -3, -2, 0, 1, 2, 3, 3, 1, 0];

    /// <summary>界面滑块与这里共用 0.5 dB 步长，避免「算出来 2.37、界面上显示 2.5」的不一致。</summary>
    public const double Step = 0.5;

    /// <summary>防炸耳拉满时额外留出的前级余量（dB）。</summary>
    public const double MaxTamerHeadroom = 3;

    /// <summary>按三旋钮算出一条十段曲线。任何输入都不会抛异常，越界值先夹回 0–100。</summary>
    public static GameAudioResult Compute(GameAudioTuning? tuning)
    {
        var t = (tuning ?? GameAudioTuning.Off).Normalized();
        var wind = t.WindNoise / 100;
        var step = t.Footstep / 100;
        var tamer = t.ExplosionTamer / 100;

        var gains = (double[])Recommended.Clone();

        // 风噪：极低频最多 -4 dB，63 Hz 最多 -6 dB，250 Hz 只剩 -2 dB。
        gains[0] += -4 * wind;
        gains[1] += -6 * wind;
        gains[2] += -4.5 * wind;
        gains[3] += -2 * wind;

        // 脚步：1 kHz +2、2 kHz +3.5、4 kHz +3、8 kHz +1。
        gains[5] += 2 * step;
        gains[6] += 3.5 * step;
        gains[7] += 3 * step;
        gains[8] += 1 * step;

        // 防炸耳：冲击频段下压，1–2 kHz 与脚步相反向抵消。
        gains[3] += -1.5 * tamer;
        gains[4] += -2.5 * tamer;
        gains[5] += -3 * tamer;
        gains[6] += -2 * tamer;

        for (var i = 0; i < gains.Length; i++)
            gains[i] = Math.Clamp(Snap(gains[i]), -12, 12);

        var headroom = Snap(MaxTamerHeadroom * tamer);
        var preamp = Math.Clamp(Snap(-Math.Max(0, gains.Max()) - headroom), -24, 0);

        return new GameAudioResult(
            gains,
            preamp,
            Snap(Recommended[1] - gains[1], 0.1),
            Snap(gains[7] - Recommended[7], 0.1),
            headroom);
    }

    private static double Snap(double value, double step = Step)
        => Math.Round(value / step, MidpointRounding.AwayFromZero) * step;
}
