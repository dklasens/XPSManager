using Microsoft.Win32;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XpsManager.Core;

public sealed record ChargeBoostState(
    DateTimeOffset ExpiresAt,
    string Error = "",
    string ReturnMode = PowerSettings.PrimarilyAcChargeMode)
{
    /// <summary>Falls back to Primarily AC Use for legacy v2.1.0 entries that omitted ReturnMode.</summary>
    [JsonIgnore]
    public string EffectiveReturnMode =>
        string.IsNullOrWhiteSpace(ReturnMode) ? PowerSettings.PrimarilyAcChargeMode : ReturnMode;
}

public interface IChargeBoostStore
{
    ChargeBoostState? Read();
    void Write(ChargeBoostState? state);
}

/// <summary>One atomic value in the existing admin/SYSTEM-writable settings key.</summary>
public sealed class ChargeBoostStore : IChargeBoostStore
{
    public ChargeBoostState? Read()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(AutoSwitchStore.KeyPath);
        if (key?.GetValue("ChargeBoost") is not string json) return null;
        return JsonSerializer.Deserialize<ChargeBoostState>(json)
            ?? throw new InvalidDataException("The saved ExpressCharge timer could not be read.");
    }

    public void Write(ChargeBoostState? state)
    {
        using var key = AutoSwitchStore.OpenWritableKey();
        if (state is null) key.DeleteValue("ChargeBoost", false);
        else key.SetValue("ChargeBoost", JsonSerializer.Serialize(state), RegistryValueKind.String);
        key.Flush(); // Commit recovery intent before changing firmware.
    }
}

/// <summary>Persistent 24-hour override. Every transition shares the cross-process BIOS gate.</summary>
public sealed class ChargeBoost(PowerSettings settings, IChargeBoostStore store, TimeProvider? clock = null)
{
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public ChargeBoostState Start()
    {
        using var operation = settings.EnterOperation();
        if (store.Read() is not null)
            throw new InvalidOperationException("A charging timer is already saved. Return to the previous charging mode before starting another.");
        if (settings.IsAdminPasswordSet())
            throw new BiosException(PowerSettings.AdminPasswordError);
        var mode = settings.ReadChargeMode();
        if (mode.IsReadOnly || !mode.PossibleValues.Contains(PowerSettings.ExpressChargeMode, StringComparer.Ordinal))
            throw new BiosException("This BIOS must support writable ExpressCharge mode.");
        if (mode.CurrentValue == PowerSettings.ExpressChargeMode)
            throw new InvalidOperationException("ExpressCharge is already active. Switch to another charging mode before starting a 24-hour timer.");
        if (string.IsNullOrWhiteSpace(mode.CurrentValue) || !mode.PossibleValues.Contains(mode.CurrentValue, StringComparer.Ordinal))
            throw new BiosException($"Cannot restore '{mode.CurrentValue}' later because this BIOS does not advertise it as writable.");

        var state = new ChargeBoostState(_clock.GetUtcNow().AddHours(24), "", mode.CurrentValue);
        store.Write(state);
        try { settings.SetChargeMode(PowerSettings.ExpressChargeMode); }
        catch (Exception e)
        {
            // A failed verification can follow a successful firmware write. Keep the deadline
            // so even a crash or failed rollback cannot strand ExpressCharge indefinitely.
            store.Write(state with { Error = "ExpressCharge could not be verified: " + e.Message });
            throw;
        }
        return state;
    }

    public string? ReturnNow()
    {
        using var operation = settings.EnterOperation();
        if (store.Read() is not { } state) return null;
        Restore(state);
        return state.EffectiveReturnMode;
    }

    public string? RestoreIfExpired()
    {
        using var operation = settings.EnterOperation();
        if (store.Read() is not { } state || state.ExpiresAt > _clock.GetUtcNow()) return null;
        Restore(state);
        return state.EffectiveReturnMode;
    }

    void Restore(ChargeBoostState state)
    {
        var target = state.EffectiveReturnMode;
        try
        {
            settings.SetChargeMode(target);
            store.Write(null); // Only forget the deadline after firmware read-back succeeds.
        }
        catch (Exception e)
        {
            store.Write(state with { Error = $"Could not restore {PowerSettings.ChargeModeLabel(target)}: {e.Message}" });
            throw;
        }
    }
}
