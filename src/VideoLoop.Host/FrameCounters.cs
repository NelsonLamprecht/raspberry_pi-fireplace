namespace VideoLoop.Host;

/// <summary>
/// One reading of mpv's frame counters, with what is needed to tell whether they started over since: the process,
/// the position in the video, and when the position was read (both in seconds). Null = not available.
/// </summary>
internal sealed record CounterSample(long? Pid, double? Position, double ReadAt, long? Dropped, long? DecoderDropped, long? Delayed);

/// <summary>A total and its change since the previous line.</summary>
internal readonly record struct FrameCount(long Total, long Change);

/// <summary>The three totals for one line. Null = mpv did not give that counter since the previous line.</summary>
internal sealed record FrameTotals(FrameCount? Dropped, FrameCount? DecoderDropped, FrameCount? Delayed);

/// <summary>
/// Adds up mpv's frame counters since the mpv process started. mpv sets them back to 0 each time the video loops,
/// so they are read often. Drops between the last reading and the loop (at most 5 s apart) can be missed.
/// </summary>
internal sealed class FrameCounters
{
    private long? _pid;

    /// <summary>When the counters were last added, or null before the first time.</summary>
    private double? _readAt;

    private RunningTotal _dropped = new();
    private RunningTotal _decoderDropped = new();
    private RunningTotal _delayed = new();

    /// <summary>Adds what is new since the previous reading.</summary>
    public void Add(CounterSample now)
    {
        if (now.Pid is not null && _pid is not null && now.Pid != _pid)
        {
            _readAt = null;
            _dropped = new();
            _decoderDropped = new();
            _delayed = new();
        }

        _pid = now.Pid ?? _pid;
        if (now.Position is null)
        {
            // Cannot tell whether the video looped. The next reading covers this one too.
            return;
        }

        // It looped if the position is less than the time that has passed since the previous reading.
        var startedOver = now.Position < now.ReadAt - _readAt;
        _readAt = now.ReadAt;
        _dropped.Add(now.Dropped, startedOver);
        _decoderDropped.Add(now.DecoderDropped, startedOver);
        _delayed.Add(now.Delayed, startedOver);
    }

    /// <summary>The totals for a line; the next line's changes count from here.</summary>
    public FrameTotals TakeLine()
    {
        return new FrameTotals(_dropped.TakeLine(), _decoderDropped.TakeLine(), _delayed.TakeLine());
    }

    private sealed class RunningTotal
    {
        /// <summary>mpv's own count at the previous reading.</summary>
        private long _before;

        private long _total;
        private long _totalAtLine;
        private bool _readSinceLine;

        public void Add(long? now, bool startedOver)
        {
            if (startedOver)
            {
                _before = 0;
            }

            if (now is null)
            {
                return;
            }

            // A counter that went down also started over.
            _total += now.Value < _before ? now.Value : now.Value - _before;
            _before = now.Value;
            _readSinceLine = true;
        }

        public FrameCount? TakeLine()
        {
            if (!_readSinceLine)
            {
                return null;
            }

            var count = new FrameCount(_total, _total - _totalAtLine);
            _totalAtLine = _total;
            _readSinceLine = false;
            return count;
        }
    }
}
