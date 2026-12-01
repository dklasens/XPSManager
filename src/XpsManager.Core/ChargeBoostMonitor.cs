namespace XpsManager.Core;

/// <summary>Bounded exponential backoff for overdue charging-timer retries.</summary>
public sealed class ChargeBoostBackoff
{
    public static readonly TimeSpan NormalInterval = TimeSpan.FromSeconds(30);
    static readonly TimeSpan[] FailureDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15)
    ];

    int _failures;

    public int Failures => _failures;

    public TimeSpan RecordFailure()
    {
        var delay = FailureDelays[Math.Min(_failures, FailureDelays.Length - 1)];
        if (_failures < FailureDelays.Length) _failures++;
        return delay;
    }

    public void Reset() => _failures = 0;
}

/// <summary>Checks the saved deadline without accessing firmware until restoration is due.</summary>
public sealed class ChargeBoostMonitor : IDisposable
{
    readonly object _gate = new();
    readonly Action<string, bool> _log;
    readonly IChargeBoostStore _store;
    readonly Func<IBiosClient> _createBios;
    readonly TimeProvider _clock;
    readonly ChargeBoostBackoff _backoff = new();
    PowerSettings? _settings;
    Timer? _timer;
    bool _disposed;

    public ChargeBoostMonitor(Action<string, bool> log, IChargeBoostStore? store = null,
        Func<IBiosClient>? createBios = null, TimeProvider? clock = null)
    {
        _log = log;
        _store = store ?? new ChargeBoostStore();
        _createBios = createBios ?? (() => new BiosClient());
        _clock = clock ?? TimeProvider.System;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _timer = new Timer(Check, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    public void Signal()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _backoff.Reset();
            _timer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Runs one deadline check synchronously and returns the next scheduled delay.</summary>
    public TimeSpan CheckOnce()
    {
        lock (_gate) return CheckLocked();
    }

    void Check(object? unused)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var next = CheckLocked();
            if (!_disposed) _timer?.Change(next, Timeout.InfiniteTimeSpan);
        }
    }

    TimeSpan CheckLocked()
    {
        try
        {
            if (_store.Read() is not { } state || state.ExpiresAt > _clock.GetUtcNow())
            {
                _backoff.Reset();
                return ChargeBoostBackoff.NormalInterval;
            }
            _settings ??= new PowerSettings(_createBios());
            var restored = new ChargeBoost(_settings, _store, _clock).RestoreIfExpired();
            _backoff.Reset();
            if (restored is not null)
                _log($"Restored battery charging mode to {PowerSettings.ChargeModeLabel(restored)} after 24-hour ExpressCharge.", false);
            return ChargeBoostBackoff.NormalInterval;
        }
        catch (Exception e)
        {
            // Reconnect the WMI provider on the next retry after a failure, matching AutoSwitcher.
            _settings = null;
            var delay = _backoff.RecordFailure();
            _log($"Charging timer: {e.Message} (retrying in {FormatDelay(delay)}).", true);
            return delay;
        }
    }

    static string FormatDelay(TimeSpan delay) =>
        delay.TotalMinutes >= 1 ? $"{(int)delay.TotalMinutes}m" : $"{(int)delay.TotalSeconds}s";

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _timer?.Dispose(); }
    }
}
