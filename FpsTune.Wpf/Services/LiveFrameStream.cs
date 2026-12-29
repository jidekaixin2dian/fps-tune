using System.Globalization;
using System.IO;
using System.Text;

namespace FpsTune.Wpf.Services;

/// <summary>One bounded PresentMon reader for the standalone HUD and the recording's live and saved frames.</summary>
internal static class LiveFrameStream
{
    // Drain the entire diagnostic pipe, but keep at most one small line in memory.
    internal static async Task ReadDiagnosticsAsync(TextReader input, Action<string> classify)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        void Flush()
        {
            if (line.Length == 0) return;
            classify(line.ToString());
            line.Clear();
        }
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] == '\n') Flush();
                else if (line.Length < buffer.Length) line.Append(buffer[i]);
            }
        }
        Flush();
    }

    internal static async Task<FrameParseError?> ReadAsync(TextReader input, Func<double, bool> write,
        Func<bool>? begin = null, int? targetPid = null, Func<double?, bool>? admit = null)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        Selector? selector = null;
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] == '\n')
                {
                    if (ReadRecord() is { } error) return error;
                    line.Clear();
                }
                else
                {
                    if (line.Length >= FrameTimeStats.MaxCsvLineChars) return FrameParseError.TooManyFrames;
                    line.Append(buffer[i]);
                }
            }
        }
        if (line.Length > 0 && ReadRecord() is { } lastError) return lastError;
        return selector?.Finish();

        FrameParseError? ReadRecord()
        {
            var text = line.ToString().TrimEnd('\r');
            if (selector is not null) return selector.Read(text);
            var header = FrameTimeStats.ReadHeader(text);
            var column = FrameTimeStats.FindColumn(header);
            if (column < 0) return FrameParseError.UnknownColumns;
            selector = new(header, column, targetPid, write, admit);
            return begin?.Invoke() == false ? FrameParseError.TooManyFrames : null;
        }
    }

    private sealed class Candidate
    {
        internal int Active;
        internal int Count;
        internal bool HasNonDropped;
        internal bool CanUseRenderTimes => Count >= FrameTimeStats.MinFrames && HasNonDropped;
        internal readonly List<double> Pending = [];
    }

    private sealed class Selector(string[] header, int frameColumn, int? targetPid, Func<double, bool> write,
        Func<double?, bool>? admit)
    {
        // Only the small undecided prefix needs storage. Fail closed on unbounded surface churn.
        private const int MaxChains = 64;
        private const int MaxPending = 2048;
        private readonly bool _fps = header[frameColumn].Equals("FPS", StringComparison.OrdinalIgnoreCase);
        private readonly int _pid = FrameTimeStats.FindColumn(header, "ProcessID");
        private readonly int _chain = FrameTimeStats.FindColumn(header, "SwapChainAddress");
        private readonly int _drop = FrameTimeStats.FindColumn(header, "Dropped");
        private readonly int _display = FrameTimeStats.FindColumn(header, "DisplayedTime", "MsBetweenDisplayChange");
        private readonly int _qpc = admit is null ? -1 : FrameTimeStats.FindColumn(header,
            "CPUStartQPCTimeInMs", "CPUStartQPCTime");
        private readonly Dictionary<string, Candidate> _chains = new(StringComparer.OrdinalIgnoreCase);
        private Candidate? _primary;
        private int _pending;

        internal FrameParseError? Read(string line)
        {
            var position = 0;
            scoped ReadOnlySpan<char> chain = default;
            var matches = _pid < 0 || targetPid is null;
            double? duration = null, qpc = null;
            bool? dropped = null;
            var displayed = _display < 0;
            for (var i = 0; FrameTimeStats.NextField(line, ref position, out var field); i++)
            {
                if (i == frameColumn) duration = FrameTimeStats.FrameDuration(field, _fps);
                else if (i == _pid && targetPid.HasValue)
                    matches = int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid == targetPid;
                else if (i == _chain) chain = field;
                else if (i == _drop) dropped = FrameTimeStats.Dropped(field);
                else if (i == _display) displayed = FrameTimeStats.Number(field, positive: true).HasValue;
                else if (i == _qpc) qpc = FrameTimeStats.Number(field, positive: true);
            }

            // Do not let a post-stop row establish a surface, invalidate the previous one
            // or change saved statistics merely because the process was slow to exit.
            if (!matches || duration is not { } ms || admit?.Invoke(qpc) == false) return null;
            if (_chain < 0) return Emit(ms);
            if (chain.IsEmpty) return null;

            var lookup = _chains.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(chain, out var candidate))
            {
                if (_chains.Count >= MaxChains) return FrameParseError.AmbiguousSwapChain;
                _chains.Add(chain.ToString(), candidate = new());
            }
            // Dropped frames still belong to the render stream, but cannot establish a displayed surface.
            candidate.Count++;
            candidate.HasNonDropped |= dropped != true;
            if (dropped.HasValue ? !dropped.Value : displayed) candidate.Active++;
            if (candidate == _primary) return Emit(ms);
            if (_primary is not null)
            {
                // Never switch streams after publishing any part of the recording.
                if (candidate.Active >= FrameTimeStats.MinActiveDisplayFrames ||
                    _primary.Active < FrameTimeStats.MinActiveDisplayFrames && candidate.CanUseRenderTimes)
                    return FrameParseError.AmbiguousSwapChain;
                return null;
            }

            candidate.Pending.Add(ms);
            if (candidate.Active >= FrameTimeStats.MinActiveDisplayFrames) return Select(candidate);
            return ++_pending >= MaxPending ? Finish() : null;
        }

        internal FrameParseError? Finish()
        {
            if (_primary is not null || _pending < FrameTimeStats.MinFrames) return null;
            // At EOF or the prefix limit use the offline reader's render-time fallback.
            // DisplayedTime can stay NA on an otherwise valid single chain.
            var eligible = _chains.Values.Where(c => c.CanUseRenderTimes).Take(2).ToArray();
            return eligible.Length switch
            {
                1 => Select(eligible[0]),
                0 => FrameParseError.NoDisplayEvidence,
                _ => FrameParseError.AmbiguousSwapChain
            };
        }

        private FrameParseError? Select(Candidate candidate)
        {
            _primary = candidate;
            foreach (var value in candidate.Pending)
                if (!write(value)) return FrameParseError.TooManyFrames;
            foreach (var item in _chains.Values) item.Pending.Clear();
            return null;
        }

        private FrameParseError? Emit(double ms) => write(ms) ? null : FrameParseError.TooManyFrames;
    }
}
