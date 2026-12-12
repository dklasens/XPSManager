using System.Diagnostics;
using XpsManager.Core;

namespace XpsManager.App;

internal sealed record HardwareReadings(PowerState Power, FanSnapshot Fans, WindowsPowerState Windows, long Timestamp)
{
    internal bool Fresh => Stopwatch.GetElapsedTime(Timestamp) < TimeSpan.FromSeconds(2);
}

/// <summary>One discovery cache and serial queue for the desktop UI. Service control stays independent.</summary>
internal sealed class HardwareSession(IWindowsPowerModeClient windows, Func<PowerSettings>? powerFactory = null,
    Func<FanController>? fanFactory = null)
{
    readonly object _sync = new();
    readonly SemaphoreSlim _serial = new(1);
    Task<HardwareReadings>? _refresh;
    Task<PowerState>? _powerRead;
    HardwareReadings? _last;
    PowerSettings? _settings;
    FanController? _reader;
    int _generation;
    int _connectedGeneration;
    int _revision;
    int _writes;

    public bool IsWriting => Volatile.Read(ref _writes) != 0;

    public HardwareReadings? Last { get { lock (_sync) return _last; } }
    internal PowerSettings Settings => _settings ??= powerFactory?.Invoke() ?? new PowerSettings(new BiosClient());

    public void Invalidate()
    {
        lock (_sync)
        {
            _generation++;
            _revision++;
            _last = null;
            _refresh = null;
            _powerRead = null;
        }
    }

    public Task<HardwareReadings> RefreshAsync(bool force = false)
    {
        lock (_sync)
        {
            if (_refresh is { IsCompleted: false }) return _refresh;
            if (!force && _last is { Fresh: true }) return Task.FromResult(_last);
            int revision = _revision;
            var started = Stopwatch.GetTimestamp();
            return _refresh = RunAsync(() =>
            {
                var sample = new HardwareReadings(Settings.Read(), ReadFans(), windows.ReadState(), Stopwatch.GetTimestamp());
                PerformanceEvents.Log.HardwareRefresh(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                lock (_sync) if (revision == _revision) _last = sample;
                return sample;
            });
        }
    }

    public async Task<T> ExecuteAsync<T>(Func<T> action)
    {
        Interlocked.Increment(ref _writes);
        try
        {
            Task<T> write;
            lock (_sync)
            {
                // A view opened during a write must queue behind it, even if the old snapshot is recent.
                _revision++;
                _last = null;
                _refresh = null;
                _powerRead = null;
                write = RunAsync(action);
            }
            return await write.ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref _writes); }
    }

    public Task<PowerState> ReadPowerAsync()
    {
        lock (_sync)
            return _powerRead is { IsCompleted: false } ? _powerRead : _powerRead = RunAsync(() => Settings.Read());
    }
    public Task<(WindowsPowerState Windows, FanSnapshot? Fans)> PollAsync(bool measureFans) =>
        RunAsync(() => (windows.ReadState(), measureFans ? ReadFans() : null));

    async Task<T> RunAsync<T>(Func<T> work)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                lock (_sync)
                {
                    if (_connectedGeneration != _generation)
                    {
                        _connectedGeneration = _generation;
                        _settings = null;
                        _reader = null;
                    }
                }
                try { return work(); }
                catch (BiosException) { _settings = null; throw; }
            }).ConfigureAwait(false);
        }
        finally { _serial.Release(); }
    }

    FanSnapshot ReadFans()
    {
        try
        {
            _reader ??= fanFactory?.Invoke() ?? new FanController(new DellFanClient());
            var sample = _reader.Read();
            if (!sample.IsSupported || sample.Fans.Any(f => f.Rpm is null)) _reader = null;
            return sample;
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            _reader = null;
            return new FanSnapshot(false, FanMode.Auto, [], null, e.Message);
        }
    }
}
