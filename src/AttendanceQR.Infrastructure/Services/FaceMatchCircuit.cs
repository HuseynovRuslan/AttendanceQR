namespace AttendanceQR.Infrastructure.Services;

/// <summary>
/// Stops calling AWS Rekognition while AWS keeps failing, and lets one call through now and then to see whether it is back
/// (Faza 1.1). Face matching is advisory and must never slow a check-in down, but from 28.11 to 05.12.2026 every call failed
/// for eight days — an expired account, «The security token included in the request is invalid» — and each one still went
/// out, was waited on, and wrote a warning with its stack trace: 500–750 a day, with nobody told.
///
/// <list type="bullet">
/// <item><see cref="OpenAfter"/> service failures in a row (not «no face in this photo», which is an answer) open it;</item>
/// <item>while open, callers get «unknown» at once — no network, no wait — and record Error / don't-warn exactly as for a
/// failed call;</item>
/// <item>after the pause one call goes through: success closes it, failure opens it again with the pause doubled, up to
/// <see cref="LongestPause"/>.</item>
/// </list>
/// One per process (a singleton): every scope's face-match service shares what AWS has been doing.
/// </summary>
public sealed class FaceMatchCircuit(TimeProvider? clock = null)
{
    public const int OpenAfter = 5;
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private int _failuresInARow;
    private DateTime _closedUntilUtc;   // while open: no call before this
    private TimeSpan _pause = FirstPause;
    private bool _probeOut;

    /// <summary>Open: AWS has failed <see cref="OpenAfter"/> times in a row and calls are being skipped.</summary>
    public bool IsOpen
    {
        get { lock (_gate) return _failuresInARow >= OpenAfter; }
    }

    /// <summary>May this caller call AWS now? Closed: yes. Open: only the one probe after the pause.</summary>
    public bool TryEnter()
    {
        lock (_gate)
        {
            if (_failuresInARow < OpenAfter)
                return true;
            if (_probeOut || _clock.GetUtcNow().UtcDateTime < _closedUntilUtc)
                return false;
            _probeOut = true;
            return true;
        }
    }

    /// <summary>AWS answered. True when this ends an outage (the circuit was open).</summary>
    public bool Succeeded()
    {
        lock (_gate)
        {
            var wasOpen = _failuresInARow >= OpenAfter;
            _failuresInARow = 0;
            _pause = FirstPause;
            _probeOut = false;
            return wasOpen;
        }
    }

    /// <summary>AWS failed. Says whether this failure opened the circuit (or re-opened it after a probe), and for how long.</summary>
    public (bool Opened, TimeSpan Pause, int InARow) Failed()
    {
        lock (_gate)
        {
            var wasProbe = _probeOut;
            _probeOut = false;
            _failuresInARow++;
            if (_failuresInARow < OpenAfter)
                return (false, TimeSpan.Zero, _failuresInARow);
            if (wasProbe)
                _pause = TimeSpan.FromTicks(Math.Min(_pause.Ticks * 2, LongestPause.Ticks));
            _closedUntilUtc = _clock.GetUtcNow().UtcDateTime + _pause;
            return (_failuresInARow == OpenAfter || wasProbe, _pause, _failuresInARow);
        }
    }

    /// <summary>A call that did not get an answer either way (the caller gave up first): a probe slot is handed back.</summary>
    public void Abandoned()
    {
        lock (_gate)
            _probeOut = false;
    }
}
