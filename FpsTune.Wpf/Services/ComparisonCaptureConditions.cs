using System.IO;

namespace FpsTune.Wpf.Services;

public enum ComparisonFrameGeneration { Unknown, Off, On }

public sealed record ComparisonSetup(string Scene, string Quality, ComparisonFrameGeneration FrameGeneration)
{
    internal bool IsComplete => IsRecorded(Scene, 160) && IsRecorded(Quality, 120)
        && FrameGeneration is ComparisonFrameGeneration.Off or ComparisonFrameGeneration.On;

    private static bool IsRecorded(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);
}

public sealed record ComparisonCaptureConditions(ComparisonSetup Setup, IReadOnlyDictionary<string, string>? GameSettings)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ConfigKey { get; init; }

    internal static ComparisonCaptureConditions Collect(string? path, ComparisonSetup setup)
    {
        var normalized = setup with
        {
            Scene = PrivacyScrub.Sanitize(setup.Scene.Trim()),
            Quality = PrivacyScrub.Sanitize(setup.Quality.Trim()),
        };
        IReadOnlyDictionary<string, string>? settings = null;
        string? identity = null;
        if (!string.IsNullOrWhiteSpace(path) && GameTuning.Identify(path) is { } game)
        {
            try
            {
                var candidates = GameVideoConfig.Discover(path, game);
                if (candidates.Count == 1)
                {
                    var config = GameVideoConfig.Read(candidates[0], game);
                    settings = config.Values;
                    identity = GameTuning.Key(config.Path);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
        }
        return new(normalized, settings) { ConfigKey = identity };
    }

    internal static string? Issue(ComparisonCaptureConditions? a, ComparisonCaptureConditions? b)
    {
        if (a?.Setup.IsComplete != true || b?.Setup.IsComplete != true)
            return "Str.ComparisonConditionsIncomplete";
        if (a.ConfigKey != b.ConfigKey || a.Setup != b.Setup || (a.GameSettings is null) != (b.GameSettings is null)
            || a.GameSettings is { } first && b.GameSettings is { } second
            && (first.Count != second.Count || first.Any(entry => second.GetValueOrDefault(entry.Key) != entry.Value)))
            return "Str.ComparisonConditionsChanged";
        return null;
    }
}
