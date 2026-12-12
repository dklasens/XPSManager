using System.Diagnostics.Tracing;

namespace XpsManager.Core;

/// <summary>Opt-in ETW/EventPipe markers. No sensor values, user text, identifiers or file logging.</summary>
[EventSource(Name = "XpsManager-Performance")]
public sealed class PerformanceEvents : EventSource
{
    public static readonly PerformanceEvents Log = new();
    private PerformanceEvents() { }

    [Event(1)]
    public void UiPhase(long opening, string surface, string phase, double milliseconds)
    {
        if (IsEnabled()) WriteEvent(1, opening, surface, phase, milliseconds);
    }

    [Event(2)]
    public void BiosWait(double milliseconds)
    {
        if (IsEnabled()) WriteEvent(2, milliseconds);
    }

    [Event(3)]
    public void ProviderCall(string operation)
    {
        if (IsEnabled()) WriteEvent(3, operation);
    }

    [Event(4)]
    public void HardwareRefresh(double milliseconds)
    {
        if (IsEnabled()) WriteEvent(4, milliseconds);
    }
}
