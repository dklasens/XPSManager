using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>Track opening phases and dispatcher latency for five seconds only during a requested trace.</summary>
internal sealed class OpenTiming
{
    readonly long _start = Stopwatch.GetTimestamp();
    readonly string _surface;
    readonly DispatcherTimer _probe;
    long _previous;
    double _maxDelay;

    public static OpenTiming? Start(string surface) => PerformanceEvents.Log.IsEnabled() ? new(surface) : null;

    OpenTiming(string surface)
    {
        _surface = surface;
        _previous = _start;
        Mark("start");
        _probe = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _probe.Tick += Probe;
        _probe.Start();
    }

    public void Mark(string phase) =>
        PerformanceEvents.Log.UiPhase(_start, _surface, phase, Stopwatch.GetElapsedTime(_start).TotalMilliseconds);

    void Probe(object? sender, EventArgs args)
    {
        long now = Stopwatch.GetTimestamp();
        _maxDelay = Math.Max(_maxDelay, Stopwatch.GetElapsedTime(_previous, now).TotalMilliseconds - _probe.Interval.TotalMilliseconds);
        _previous = now;
        if (Stopwatch.GetElapsedTime(_start, now).TotalSeconds < 5) return;
        _probe.Stop();
        PerformanceEvents.Log.UiPhase(_start, _surface, "max-input-delay", _maxDelay);
    }

    public void Observe(Window window)
    {
        window.ContentRendered += Rendered;
        void Rendered(object? sender, EventArgs args)
        {
            window.ContentRendered -= Rendered;
            Mark("content-rendered");
        }
        if (window.DataContext is not MainViewModel vm) return;
        vm.PropertyChanged += Changed;
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(MainViewModel.IsBusy) || vm.IsBusy) return;
            vm.PropertyChanged -= Changed;
            Mark(vm.IsLoaded ? "controls-ready" : "read-failed");
        }
    }
}
