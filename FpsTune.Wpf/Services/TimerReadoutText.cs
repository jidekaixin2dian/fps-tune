namespace FpsTune.Wpf.Services;

// 计时器状态原来拼成一句「待机：未检测到游戏运行 · 当前 1.0 毫秒」，每秒刷新一次，
// 状态词、原因、数值全挤在同一行，读起来像乱码。这里拆成两层：
// 主句只说现在是什么状态（关闭 / 待机 / 生效中 + 游戏名），
// 次句才给数值和下一步（当前多少毫秒、系统默认多少、什么时候会自动生效）。
public enum TimerState
{
    Unknown,
    Off,
    Idle,
    Active,
}

public sealed record TimerReadout(string Headline, string Detail, TimerState State);

public static class TimerReadoutText
{
    // Windows 默认定时器精度约 15.625 毫秒，界面上取 15.6。
    public const double DefaultMilliseconds = 15.625;

    /// <summary>
    /// 服务状态到界面状态的映射。放在这里是为了能被单测直接锁住：
    /// Describe 会把传入的 state 原样带回来，光测它等于什么都没测。
    /// </summary>
    public static TimerState StateOf(bool? enabled, bool active)
        => enabled is null ? TimerState.Unknown
            : !enabled.Value ? TimerState.Off
            : active ? TimerState.Active
            : TimerState.Idle;

    public static TimerReadout Describe(TimerState state, string? game, double? milliseconds)
    {
        switch (state)
        {
            case TimerState.Off:
                return new(Str.T("Str.TimerStateOff"), Str.T("Str.TimerDetailOff"), state);
            case TimerState.Active:
            {
                var name = string.IsNullOrWhiteSpace(game) ? null : game.Trim();
                var headline = name is null
                    ? Str.T("Str.TimerStateActive")
                    : Str.T("Str.TimerStateActiveNamed", name);
                return new(headline, Value(milliseconds, running: true), state);
            }
            case TimerState.Idle:
                return new(Str.T("Str.TimerStateIdle"), Value(milliseconds, running: false), state);
            default:
                return new(Str.T("Str.TimerStateUnknown"), Str.T("Str.TimerDetailUnknown"), TimerState.Unknown);
        }
    }

    private static string Value(double? milliseconds, bool running)
    {
        var text = milliseconds is { } ms && ms > 0
            ? Str.T("Str.TimerMsValue", ms)
            : Str.T("Str.TimerMsUnknown");
        return running
            ? Str.T("Str.TimerDetailRunning", text, DefaultMilliseconds)
            : Str.T("Str.TimerDetailIdle", text, DefaultMilliseconds);
    }
}
