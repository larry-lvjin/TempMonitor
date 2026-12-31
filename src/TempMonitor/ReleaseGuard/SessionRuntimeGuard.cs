#nullable enable
using System.Diagnostics;

namespace ProjectReleaseGuard;

internal interface IMonotonicClock
{
    TimeSpan GetElapsed();
}

internal sealed class StopwatchMonotonicClock : IMonotonicClock
{
    private readonly long _origin = Stopwatch.GetTimestamp();

    public TimeSpan GetElapsed() => Stopwatch.GetElapsedTime(_origin);
}

/// <summary>
/// Single-run 72-hour runtime guard:
/// - Locks allowed duration at startup to min(72h, remaining time until 360-day expiry).
/// - Uses monotonic Stopwatch elapsed time only; immune to local system clock changes.
/// - Counts system sleep/hibernation time toward the 72h limit and re-verifies network UTC on resume.
///   Offline resume, clock rollback, or crossing either limit ends the session immediately.
/// </summary>
internal sealed class SessionRuntimeGuard : IDisposable
{
    internal static readonly TimeSpan MaxSingleRunDuration = TimeSpan.FromHours(72);

    private readonly object _gate = new();
    private readonly ReleaseWindow _window;
    private readonly ITrustedUtcClock _clock;
    private readonly IMonotonicClock _monotonic;
    private readonly Action _onExpired;
    private readonly DateTimeOffset _sessionStartUtc;
    private readonly TimeSpan _allowedRunDuration;
    private TimeSpan _baseElapsed;
    private TimeSpan _segmentStartElapsed;
    private DateTimeOffset _lastVerifiedUtc;
    private bool _expired;
    private bool _disposed;
    private Timer? _pollTimer;

    internal SessionRuntimeGuard(
        ReleaseWindow window,
        NetworkUtcSample startSample,
        ITrustedUtcClock clock,
        Action onExpired,
        IMonotonicClock? monotonic = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(onExpired);

        _window = window;
        _clock = clock;
        _monotonic = monotonic ?? new StopwatchMonotonicClock();
        _onExpired = onExpired;
        _sessionStartUtc = startSample.LatestUtc;
        _lastVerifiedUtc = startSample.LatestUtc;

        var remaining = window.ExpiresAtUtc - startSample.LatestUtc;
        _allowedRunDuration = remaining <= TimeSpan.Zero
            ? TimeSpan.Zero
            : (remaining < MaxSingleRunDuration ? remaining : MaxSingleRunDuration);
        _segmentStartElapsed = _monotonic.GetElapsed();

        if (_allowedRunDuration <= TimeSpan.Zero)
            TriggerExpiry();
    }

    internal event Action? Expired;

    internal TimeSpan AllowedRunDuration => _allowedRunDuration;

    internal bool IsExpired
    {
        get
        {
            lock (_gate) return _expired;
        }
    }

    internal TimeSpan GetRemaining()
    {
        lock (_gate)
        {
            if (_expired) return TimeSpan.Zero;
            var seg = _monotonic.GetElapsed() - _segmentStartElapsed;
            if (seg < TimeSpan.Zero) return TimeSpan.Zero;
            var left = _allowedRunDuration - _baseElapsed - seg;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    internal void StartMonitoring()
    {
        lock (_gate)
        {
            if (_disposed || _expired || _pollTimer is not null)
                return;
            _pollTimer = new Timer(_ => CheckMonotonicLimit(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        }
    }

    internal bool CheckMonotonicLimit()
    {
        bool fire = false;
        lock (_gate)
        {
            if (_expired) return false;
            var seg = _monotonic.GetElapsed() - _segmentStartElapsed;
            if (seg < TimeSpan.Zero || _baseElapsed + seg >= _allowedRunDuration)
            {
                _expired = true;
                fire = true;
            }
        }
        if (fire) FireExpired();
        return !fire;
    }

    internal void OnSystemSuspend()
    {
        lock (_gate)
        {
            if (_expired) return;
            var now = _monotonic.GetElapsed();
            var seg = now - _segmentStartElapsed;
            if (seg > TimeSpan.Zero) _baseElapsed += seg;
            _segmentStartElapsed = now;
        }
    }

    internal bool OnSystemResume()
    {
        if (IsExpired) return false;

        NetworkUtcSample? sample;
        try { sample = _clock.GetUtc(CancellationToken.None); }
        catch { sample = null; }

        if (sample is null)
        {
            TriggerExpiry();
            return false;
        }

        bool fire = false;
        lock (_gate)
        {
            if (_expired) return false;
            var s = sample.Value;
            var now = _monotonic.GetElapsed();
            var seg = now - _segmentStartElapsed;
            var monotonicElapsed = _baseElapsed + (seg > TimeSpan.Zero ? seg : TimeSpan.Zero);
            var realElapsed = s.LatestUtc - _sessionStartUtc;
            var effective = realElapsed > monotonicElapsed ? realElapsed : monotonicElapsed;
            if (effective < TimeSpan.Zero) effective = TimeSpan.Zero;

            if (!_window.Contains(s) ||
                effective >= _allowedRunDuration ||
                s.LatestUtc >= _sessionStartUtc + _allowedRunDuration ||
                s.LatestUtc < _lastVerifiedUtc - TimeSpan.FromSeconds(5))
            {
                _expired = true;
                fire = true;
            }
            else
            {
                _baseElapsed = effective;
                _segmentStartElapsed = now;
                if (s.LatestUtc > _lastVerifiedUtc) _lastVerifiedUtc = s.LatestUtc;
            }
        }

        if (fire) FireExpired();
        return !fire;
    }

    private void TriggerExpiry()
    {
        bool fire = false;
        lock (_gate)
        {
            if (!_expired)
            {
                _expired = true;
                fire = true;
            }
        }
        if (fire) FireExpired();
    }

    private void FireExpired()
    {
        try { _pollTimer?.Dispose(); } catch { }
        try { _onExpired(); } catch { }
        try { Expired?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pollTimer?.Dispose();
            _pollTimer = null;
        }
    }
}
