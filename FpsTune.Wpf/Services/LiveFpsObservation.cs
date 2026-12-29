namespace FpsTune.Wpf.Services;

/// <summary>One source and one window. A stream can be attached before a rate is measurable.</summary>
internal readonly record struct LiveFpsObservation(
    LiveFpsSource Source,
    string? TargetName,
    LiveFpsSnapshot? Rate,
    string? UnavailableReasonKey = null,
    string? ProcessName = null,
    double[]? RecentFrames = null)
{
    internal static LiveFpsObservation Render(LiveFpsSource source, string? label, string? process,
        LiveFrameWindow frames, bool includeFrames)
    {
        var rate = frames.Read(includeFrames ? HudFrameTimeline.WindowFrames : 0, out var recent);
        return new(source, label, rate, ProcessName: process, RecentFrames: recent);
    }

    private bool HasFrames => RecentFrames is { Length: >= LiveFrameWindow.MinFrames } || Rate?.HasPerFrameMetrics == true;

    internal HudTimelineSnapshot? AnalyzeTimeline()
        => Source is LiveFpsSource.SessionRender or LiveFpsSource.LiveRender
            ? HudFrameTimeline.Analyze(RecentFrames) : null;

    internal (string GameName, string Source, string? TargetProcess, bool HasPerFrameStutter) Attribution
        => Source switch
        {
            LiveFpsSource.SessionRender => (TargetName ?? "", "session-render", ProcessName, HasFrames),
            LiveFpsSource.LiveRender => (TargetName ?? "", "live-render", ProcessName, HasFrames),
            LiveFpsSource.DesktopPresent => (Str.T("Str.HudDesktopSourceName"), "desktop-present", null, false),
            _ => ("", "none", null, false),
        };

    internal StutterEvidenceContext Evidence()
    {
        var (name, source, process, perFrame) = Attribution;
        var timeline = AnalyzeTimeline();
        var spikes = timeline is null ? [] : timeline.StutterIndices.Select(i => timeline.Frames[i]).ToArray();
        return new(name, spikes, timeline?.MedianMs ?? 0, Source == LiveFpsSource.None ? 0 : Rate?.Fps ?? 0,
            perFrame && Rate is { HasPerFrameMetrics: true } ? Rate.P1Low : 0, source, process)
        {
            WindowSeconds = Source == LiveFpsSource.None ? null : Rate?.WindowSeconds,
            SampleCount = Source == LiveFpsSource.None ? null : Rate?.Samples,
            TimelineSampleCount = timeline?.Frames.Count,
        };
    }
}
