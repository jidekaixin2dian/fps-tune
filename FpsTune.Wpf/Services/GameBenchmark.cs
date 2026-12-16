using System.IO;

namespace FpsTune.Wpf.Services;

internal sealed record BenchmarkDelta(double Average, double Low, double P99, int Stutters, string? Changed);

internal static class GameBenchmark
{
    internal static CaptureRequest Request(string path, CompetitiveGame game, GameVideoConfig? config,
        bool routeConfirmed, ComparisonFrameGeneration generation)
    {
        if (game is not (CompetitiveGame.DeltaForce or CompetitiveGame.Valorant) || GameTuning.Identify(path) != game)
            throw new InvalidOperationException(Str.T("Str.PlanGameChanged"));
        var current = config?.Fresh(game);
        var setup = new ComparisonSetup(routeConfirmed ? GameTuning.Scene(path) : "",
            routeConfirmed ? Str.T("Str.TuneSameRoute") : "", generation);
        var conditions = new ComparisonCaptureConditions(setup, current?.Values)
            { ConfigKey = current is null ? null : GameTuning.Key(current.Path) };
        return new(Path.GetFileNameWithoutExtension(path), GamePath: path, DurationSec: 60,
            Label: Str.T("Str.TuningAdviceTitle"), IncludeResourceTimeline: true,
            TrackFrameTypes: true, RequireForeground: true, Conditions: conditions) { KeepDisplayOnly = true };
    }

    internal static BenchmarkDelta? Compare(TuningAdviceResult? before, TuningAdviceResult after, out string note)
    {
        note = Str.T("Str.TuneNeedPair");
        if (before is null) return null;
        var a = before.Run;
        var b = after.Run;
        if (!Reliable(before) || !Reliable(after) || a.Id == b.Id || a.StartedAt >= b.StartedAt ||
            string.IsNullOrWhiteSpace(a.GameKey) || a.GameKey != b.GameKey)
            return null;
        note = Str.T("Str.TuneNeedConditions");
        if (a.Conditions is not { Setup.IsComplete: true, GameSettings: { } first, ConfigKey.Length: 64 } left ||
            b.Conditions is not { Setup.IsComplete: true, GameSettings: { } second } right ||
            !GameVideoConfig.ValidValues(new(first)) || !GameVideoConfig.ValidValues(new(second))) return null;
        note = Str.T("Str.TuneConditionsDiffer");
        if (left.ConfigKey != right.ConfigKey || left.Setup != right.Setup ||
            first.Count != second.Count || first.Keys.Any(k => !second.ContainsKey(k))) return null;
        var changed = first.Keys.Where(k => first[k] != second[k])
            .Select(k => k switch
            {
                "width" or "height" => "resolution", "always" or "alwaysOn" => "fps",
                _ => k
            }).Distinct(StringComparer.Ordinal).ToArray();
        if (changed.Length > 1) return null;
        note = "";
        return new(b.AvgFps - a.AvgFps, b.P1Low - a.P1Low, b.P99Ms - a.P99Ms, b.Stutters - a.Stutters,
            changed.FirstOrDefault());

        static bool Reliable(TuningAdviceResult result) =>
            result.EvidenceNote is null && result.Run is { Error: null, DurationSec: 60, TargetProcessId: > 0,
                ForegroundInterrupted: false, EventsLost: null or 0, Frames: >= 100, AvgFps: > 0, P1Low: > 0,
                P99Ms: > 0, Stutters: >= 0, SampleElapsedMs: >= 55_000 and <= 65_000 } r &&
            double.IsFinite(r.AvgFps) && double.IsFinite(r.P1Low) && double.IsFinite(r.P99Ms);
    }
}
