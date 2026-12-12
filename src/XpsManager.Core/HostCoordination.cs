using System.Security.AccessControl;
using System.Security.Principal;

namespace XpsManager.Core;

public enum FanOwnerState { Free, Held, Abandoned, Unknown }

/// <summary>
/// Machine-wide ownership of manual fan control. Only the holder (the service, or the app when the service is not
/// running) may write fan speeds, so two hosts never drive the fans at once. The lock is a named mutex: if the holder
/// dies, Windows marks it abandoned and the next owner starts by re-establishing BIOS or manual control itself.
/// A mutex belongs to the thread that took it, so a dedicated thread holds it until <see cref="Dispose"/>.
/// </summary>
public sealed class FanOwnership : IDisposable
{
    public const string MutexName = @"Global\XpsManager.FanOwner.v1";
    /// <summary>Set by the service while it is waiting to take ownership; an app holding it releases it.</summary>
    public const string ReleaseEventName = @"Global\XpsManager.ReleaseFans.v1";
    /// <summary>Set by the CLI after saving configuration, for an app that hosts the engine itself.</summary>
    public const string ConfigChangedEventName = @"Global\XpsManager.ConfigChanged.v1";

    readonly ManualResetEventSlim _release = new();
    Thread? _thread;

    /// <summary>The previous owner exited without releasing ownership (for example it crashed).</summary>
    public bool WasAbandoned { get; private set; }

    FanOwnership() { }

    /// <summary>
    /// Takes ownership, waiting up to <paramref name="wait"/>. With <paramref name="askCurrentOwner"/> the current owner
    /// is asked to hand over first (the service does this when it starts). Returns null when ownership was not obtained.
    /// </summary>
    public static FanOwnership? TryAcquire(TimeSpan wait, bool askCurrentOwner = false)
    {
        using var request = askCurrentOwner ? OpenEvent(ReleaseEventName, EventResetMode.ManualReset) : null;
        return TryAcquire(wait, static () => MutexAcl.Create(false, MutexName, out _, AdminOnly<MutexSecurity>()), request);
    }

    // The test suite uses isolated kernel objects with this same ownership and handover protocol.
    internal static FanOwnership? TryAcquire(TimeSpan wait, Func<Mutex> createMutex, EventWaitHandle? request = null)
    {
        request?.Set();
        try
        {
            var owner = new FanOwnership();
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() => owner.Hold(wait, result, createMutex)) { IsBackground = true, Name = "XPS Manager fan ownership" };
            thread.Start();
            if (!result.Task.GetAwaiter().GetResult())
            {
                owner._release.Dispose();
                return null;
            }
            owner._thread = thread;
            return owner;
        }
        finally { request?.Reset(); }
    }

    void Hold(TimeSpan wait, TaskCompletionSource<bool> result, Func<Mutex> createMutex)
    {
        Mutex mutex;
        try { mutex = createMutex(); }
        catch (Exception e) when (e is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            result.SetResult(false);
            return;
        }
        using (mutex)
        {
            bool owned;
            try { owned = mutex.WaitOne(wait); }
            catch (AbandonedMutexException) { owned = true; WasAbandoned = true; }
            result.SetResult(owned);
            if (!owned) return;
            _release.Wait();
            mutex.ReleaseMutex();
        }
    }

    /// <summary>True when some process holds fan ownership right now.</summary>
    public static bool IsHeldElsewhere() => Probe() == FanOwnerState.Held;

    /// <summary>
    /// Whether a host owns the fans, nobody does, or the last owner exited without handing back. Unknown when this
    /// process may not open the lock (it is Administrators/SYSTEM only).
    /// </summary>
    public static FanOwnerState Probe()
    {
        using (var identity = WindowsIdentity.GetCurrent())
            if (!identity.IsSystem && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return FanOwnerState.Unknown;
        using var probe = TryAcquire(TimeSpan.Zero);
        return probe is null ? FanOwnerState.Held : probe.WasAbandoned ? FanOwnerState.Abandoned : FanOwnerState.Free;
    }

    /// <summary>Calls <paramref name="callback"/> once, on a pool thread, when the service asks for ownership.</summary>
    public static RegisteredWaitHandle? OnReleaseRequested(Action callback) => OnSignal(ReleaseEventName, EventResetMode.ManualReset, callback, once: true);

    /// <summary>Calls <paramref name="callback"/> on a pool thread whenever the CLI reports a configuration change.</summary>
    public static RegisteredWaitHandle? OnConfigChanged(Action callback) => OnSignal(ConfigChangedEventName, EventResetMode.AutoReset, callback, once: false);

    /// <summary>Tells an app that hosts the engine itself to re-read the configuration.</summary>
    public static void SignalConfigChanged()
    {
        using var signal = OpenEvent(ConfigChangedEventName, EventResetMode.AutoReset);
        signal?.Set();
    }

    static RegisteredWaitHandle? OnSignal(string name, EventResetMode mode, Action callback, bool once)
    {
        var handle = OpenEvent(name, mode);
        if (handle is null) return null;
        // The registration keeps the handle alive; it is closed when the registration is unregistered with it.
        return ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => callback(), null, Timeout.Infinite, once);
    }

    static EventWaitHandle? OpenEvent(string name, EventResetMode mode)
    {
        try { return EventWaitHandleAcl.Create(false, mode, name, out _, AdminOnly<EventWaitHandleSecurity>()); }
        catch (Exception e) when (e is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException) { return null; }
    }

    static T AdminOnly<T>() where T : NativeObjectSecurity, new()
    {
        var security = new T();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            var id = new SecurityIdentifier(sid, null);
            switch (security)
            {
                case MutexSecurity m: m.AddAccessRule(new MutexAccessRule(id, MutexRights.FullControl, AccessControlType.Allow)); break;
                case EventWaitHandleSecurity ev: ev.AddAccessRule(new EventWaitHandleAccessRule(id, EventWaitHandleRights.FullControl, AccessControlType.Allow)); break;
            }
        }
        return security;
    }

    /// <summary>Releases ownership. Dispose the engine (which returns the fans to the BIOS) first.</summary>
    public void Dispose()
    {
        _release.Set();
        _thread?.Join(TimeSpan.FromSeconds(5));
    }
}

/// <summary>Upper bound on a single firmware WMI call, so a stalled provider returns an error instead of hanging.</summary>
internal static class WmiTimeouts
{
    public static System.Management.InvokeMethodOptions Firmware => new(null, TimeSpan.FromSeconds(10));
}
