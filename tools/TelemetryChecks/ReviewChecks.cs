using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using XpsManager.App;
using XpsManager.Core;

/// <summary>
/// Regression checks for the 2 December 2026 adversarial code review (findings 1–10 and extras), all with fake
/// firmware. Checks that need machine-wide objects (Global\ mutexes, an Administrators-owned folder) run when elevated
/// and are reported as skipped otherwise.
/// </summary>
internal static class ReviewChecks
{
    static readonly bool Elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static void Run()
    {
        HandbackChecks();
        Console.WriteLine("PASS: review 1 · a failed return to BIOS control is retried until the firmware accepts it");
        ThermalErrorChecks();
        Console.WriteLine("PASS: review 4 · a thermal-profile error does not stop the fan rule");
        StalledSensorChecks();
        Console.WriteLine("PASS: review 5 · a stalled sensor read is bounded, single, and advances the missing-reading rule");
        if (Elevated)
        {
            OwnershipChecks();
            Console.WriteLine("PASS: review 3 · one fan owner at a time, handed over on request");
            HandOverChecks();
            Console.WriteLine("PASS: review 3 · app-to-service hand-over on one shared fake controller: the app hands back before the service writes");
        }
        else Console.WriteLine("SKIP: review 3 · fan ownership needs Global\\ objects (run elevated)");
        SigningChecks();
        Console.WriteLine("PASS: review 6 · releases need the offline signature; Authenticode is verified, not just read");
        DownloadChecks();
        Console.WriteLine("PASS: review 6 · MSI and portable downloads: only the trusted fixture verifies (unsigned, wrong key, tampered, no key refused); unsigned update refused by a signed build");
        FolderChecks();
        Console.WriteLine(Elevated
            ? "PASS: review 8 · staging folders that others can write are rejected; protected ones accepted"
            : "PASS: review 8 · staging folders that others can write are rejected (protected case needs elevation)");
        ExtraChecks();
        Console.WriteLine("PASS: review extras · null curve points, field-level edits, metadata limits, shared telemetry");
        ServiceQueryChecks();
        Console.WriteLine("PASS: review extras · service existence: absent, running and stopped services");
        IdleStatusChecks();
        Console.WriteLine("PASS: review extras · steady BIOS auto reads no sensors and writes status once");
    }

    // ---- 1: unconfirmed handback

    static void HandbackChecks()
    {
        var hw = new Firmware { Temp = 60 };
        var loop = new FanCurveLoop(hw, (_, _) => { });
        loop.Apply(FanSetting.ForRpm(5200), null, 2);
        Check(hw.Manual, "fixed speed puts the fake firmware in manual mode");

        hw.RestoreFailures = 1;
        loop.Apply(FanSetting.Auto, null, 2);
        Check(hw.Manual && loop.State.State == FanControlState.HandbackPending && loop.State.LastError is not null,
            "a rejected restore is reported as pending, not as BIOS control");
        Check(loop.NextDue is { } due && due <= TimeSpan.FromSeconds(FanCurveLoop.MaxRetrySeconds), "the loop keeps running to retry, with a bounded interval");
        Check(loop.MayOwnFans, "the loop still counts as owning the fans");

        loop.StepNow();
        Check(!hw.Manual && loop.State.State == FanControlState.Bios && loop.State.LastError is null, "the retry returns the fans to the BIOS");
        Check(loop.NextDue is null, "once confirmed, BIOS auto stops polling");
        var writes = hw.Ops.Count;
        loop.Apply(FanSetting.Auto, null, 2);
        Check(hw.Ops.Count == writes, "no further writes once the handback is confirmed");

        // A failed speed write whose own rollback also failed: the firmware state is unknown until a restore succeeds.
        hw.Ops.Clear();
        loop.Apply(FanSetting.ForRpm(5000), null, 2);
        hw.Fail = true;
        hw.RollbackFails = true;
        hw.RestoreFailures = 1;
        loop.Apply(FanSetting.ForRpm(6000), null, 2);
        Check(hw.Manual && loop.State.State == FanControlState.HandbackPending, "write and rollback failures leave a pending handback");
        hw.Fail = false;
        loop.Dispose();
        Check(!hw.Manual && hw.Ops[^1] == "RestoreAuto", "dispose completes a pending handback");

        // Dispose while the restore keeps failing still tries once and does not throw.
        var stuck = new Firmware { Temp = 60 };
        var stuckLoop = new FanCurveLoop(stuck, (_, _) => { });
        stuckLoop.Apply(FanSetting.ForRpm(5200), null, 2);
        stuck.RestoreFailures = 10;
        stuckLoop.Apply(FanSetting.Auto, null, 2);
        var before = stuck.Ops.Count(o => o == "RestoreAuto");
        stuckLoop.Dispose();
        Check(stuck.Ops.Count(o => o == "RestoreAuto") == before + 1, "dispose attempts the outstanding handback");
    }

    // ---- 4: thermal error and fans

    static void ThermalErrorChecks()
    {
        var store = new MemoryPolicyStore(new PolicyConfiguration
        {
            LinkWindowsPowerMode = true,
            FanControlOnBattery = false,
            Rules = new Dictionary<WindowsPowerMode, ModeRule>
            {
                [WindowsPowerMode.BestPerformance] = new("UltraPerformance", FanSetting.ForRpm(5000)),
                [WindowsPowerMode.BestPowerEfficiency] = new("Quiet", FanSetting.Auto),
            },
        });
        var windows = new Windows { Mode = WindowsPowerMode.BestPerformance };
        var thermal = new Thermal();
        var hw = new Firmware { Temp = 60 };
        bool? ac = true;
        using var engine = new PolicyEngine("test", store, windows, thermal, hw, () => ac);
        engine.ApplyNow();
        Check(hw.Manual, "fixed speed on AC");

        thermal.Throw = true;
        windows.Mode = WindowsPowerMode.BestPowerEfficiency;
        ac = false;
        engine.ApplyNow();
        Check(!hw.Manual && engine.FanState?.Setting == FanSetting.Auto, "unplugging returns the fans to the BIOS although the thermal write failed");
        Thread.Sleep(400); // Status is published off-thread.
        Check(store.ReadStatus()?.LastError?.Contains("simulated", StringComparison.Ordinal) == true, "the thermal error stays visible in status");
    }

    // ---- 5: stalled sensor

    static void StalledSensorChecks()
    {
        using var release = new ManualResetEventSlim();
        var hw = new Firmware { Temp = 60, BlockReads = release };
        var loop = new FanCurveLoop(hw, (_, _) => { }, readTimeout: TimeSpan.FromMilliseconds(150));
        var watch = Stopwatch.StartNew();
        loop.Apply(FanSetting.ForRpm(5200), null, 2);
        Check(watch.Elapsed < TimeSpan.FromSeconds(2), "a stalled read returns within its deadline");
        Check(loop.State.LastError?.Contains("timed out", StringComparison.Ordinal) == true, "the stall is reported");
        loop.StepNow();
        loop.StepNow();
        Check(hw.ReadsStarted == 1, "no second read starts while the first is still running");
        Check(loop.State.State is FanControlState.SafetyBios or FanControlState.Bios, "three missing readings leave the BIOS in control");
        watch.Restart();
        loop.Dispose();
        Check(watch.Elapsed < TimeSpan.FromSeconds(2), "shutdown does not wait for the stalled read");
        release.Set();
    }

    // ---- 3: ownership

    static void OwnershipChecks()
    {
        using var app = FanOwnership.TryAcquire(TimeSpan.FromSeconds(2));
        Check(app is not null, "the first host takes ownership");
        Check(FanOwnership.TryAcquire(TimeSpan.Zero) is null, "a second host cannot take it while held");

        // The app hands over when the service asks, as PolicyHost does.
        var appOwner = app!;
        var wait = FanOwnership.OnReleaseRequested(() => appOwner.Dispose());
        using var service = FanOwnership.TryAcquire(TimeSpan.FromSeconds(5), askCurrentOwner: true);
        wait?.Unregister(null);
        Check(service is not null, "the service obtains ownership after asking the app to release it");
        Check(FanOwnership.Probe() == FanOwnerState.Held, "ownership is visible to other processes");
        service!.Dispose();
        Check(FanOwnership.Probe() == FanOwnerState.Free, "released ownership is free again");
    }

    static void HandOverChecks()
    {
        var firmware = new Firmware { Temp = 60 };
        var appOwner = FanOwnership.TryAcquire(TimeSpan.FromSeconds(2))!;
        var appLoop = new FanCurveLoop(firmware, (_, _) => { });
        appLoop.Apply(FanSetting.ForRpm(4000), null, 2);
        Check(firmware.Manual, "the app drives the shared controller");

        // PolicyHost's response to the service's request: dispose the engine (hand back), then release ownership.
        var wait = FanOwnership.OnReleaseRequested(() => { appLoop.Dispose(); appOwner.Dispose(); });
        using var serviceOwner = FanOwnership.TryAcquire(TimeSpan.FromSeconds(5), askCurrentOwner: true);
        wait?.Unregister(null);
        Check(serviceOwner is not null, "the service takes ownership");
        Check(!firmware.Manual && firmware.Ops[^1] == "RestoreAuto", "the app handed the fans back before the service wrote anything");

        var serviceLoop = new FanCurveLoop(firmware, (_, _) => { });
        serviceLoop.Apply(FanSetting.ForRpm(5200), null, 2);
        Check(firmware.Manual && firmware.Ops[^1] == "Apply:5200:manual", "the service re-establishes manual control itself");
        var count = firmware.Ops.Count;
        appLoop.Apply(FanSetting.ForRpm(3000), null, 2);
        appLoop.Dispose();
        Check(firmware.Ops.Count == count, "the outgoing app can no longer issue commands");
        serviceLoop.Dispose();
    }

    // ---- 6: signing

    static void SigningChecks()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trusted = new[] { Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) };
        var v = new Version(3, 1, 0);
        var sums = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  XpsManager.exe\n"u8.ToArray();
        var sig = ReleaseSigning.Sign(v, sums, key);
        Check(ReleaseSigning.Verify(v, sums, sig, trusted), "a release signed with the release key verifies");
        Check(!ReleaseSigning.Verify(v, sums, ReleaseSigning.Sign(v, sums, other), trusted), "another key is rejected");
        var tampered = (byte[])sums.Clone();
        tampered[0] = (byte)'f';
        Check(!ReleaseSigning.Verify(v, tampered, sig, trusted), "changed checksums are rejected");
        Check(!ReleaseSigning.Verify(new Version(3, 2, 0), sums, sig, trusted), "a signature cannot be replayed for another version");
        Check(!ReleaseSigning.Verify(v, sums, "not base64!", trusted), "a malformed signature is rejected");
        Check(!ReleaseSigning.Verify(v, sums, sig, []), "no compiled-in key, no trust");
        foreach (var compiled in ReleaseSigning.PublicKeys)
        {
            using var parsed = ECDsa.Create();
            parsed.ImportSubjectPublicKeyInfo(Convert.FromBase64String(compiled), out _);
            Check(parsed.KeySize == 256, "every compiled-in release key is an ECDSA P-256 public key");
        }

        GitHubRelease Release(params string[] assets) => new()
        {
            TagName = "v3.1.0",
            Assets = assets.Select(a => new GitHubAsset { Name = a, Url = $"https://github.com/{Updater.Repository}/releases/download/v3.1.0/{a}", Size = 1000 }).ToList(),
        };
        Check(Updater.Evaluate(Release("XpsManager.exe", "SHA256SUMS.txt"), InstallKind.Portable, new Version(3, 0, 0)) is null, "an unsigned release is not offered");
        Check(Updater.Evaluate(Release("XpsManager.exe", "SHA256SUMS.txt", ReleaseSigning.SignatureAsset), InstallKind.Portable, new Version(3, 0, 0)) is not null,
            "a signed release is offered");

        // Authenticode: a validly signed Microsoft runtime file passes; the same bytes with one change do not.
        var signedFile = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");
        Check(Authenticode.TrustedSigner(signedFile) is not null, "a validly signed file yields its signer");
        var copy = Path.Combine(Path.GetTempPath(), $"xpsm-tampered-{Guid.NewGuid():N}.dll");
        try
        {
            var bytes = File.ReadAllBytes(signedFile);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(copy, bytes);
            Check(Authenticode.TrustedSigner(copy) is null, "a tampered file with a copied certificate is rejected");
        }
        finally { File.Delete(copy); }
    }

    static void DownloadChecks()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string[] trusted = [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())];
        var version = new Version(3, 2, 0);
        foreach (var name in new[] { "XpsManager-3.2.0-win-x64.msi", "XpsManager.exe" })
        {
            var payload = RandomNumberGenerator.GetBytes(4096);
            var sums = System.Text.Encoding.ASCII.GetBytes($"{Convert.ToHexStringLower(SHA256.HashData(payload))}  {name}\n");
            string Run(byte[] served, string signature, IReadOnlyList<string> keys)
            {
                var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"xpsm-dl-{Guid.NewGuid():N}"));
                try
                {
                    var files = new Dictionary<string, byte[]>
                    {
                        [name] = served,
                        ["SHA256SUMS.txt"] = sums,
                        [ReleaseSigning.SignatureAsset] = System.Text.Encoding.ASCII.GetBytes(signature),
                    };
                    using var http = new HttpClient(new FixtureHandler(files));
                    ReleaseAsset Asset(string n) => new(n, new Uri($"https://github.com/{Updater.Repository}/releases/download/v3.2.0/{n}"), files[n].Length);
                    var update = new AvailableUpdate(version, "v3.2.0", new Uri("https://github.com/"), "", Asset(name), Asset("SHA256SUMS.txt"), Asset(ReleaseSigning.SignatureAsset));
                    try
                    {
                        var verified = new Updater(http, keys, dir.FullName).DownloadAsync(update).GetAwaiter().GetResult();
                        using (verified.Check()) { }
                        return "installable";
                    }
                    catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
                    {
                        return Directory.EnumerateFiles(dir.FullName).Any() ? "refused, file left behind" : "refused";
                    }
                }
                finally { dir.Delete(recursive: true); }
            }
            var good = ReleaseSigning.Sign(version, sums, key);
            Check(Run(payload, good, trusted) == "installable", $"{name}: the trusted fixture verifies");
            Check(Run(payload, ReleaseSigning.Sign(version, sums, other), trusted) == "refused", $"{name}: a signature by another key is refused before download");
            Check(Run(payload, "", trusted) == "refused", $"{name}: an empty signature is refused");
            Check(Run(payload, ReleaseSigning.Sign(new Version(3, 1, 0), sums, key), trusted) == "refused", $"{name}: a signature for another version is refused");
            var tampered = (byte[])payload.Clone();
            tampered[0] ^= 1;
            Check(Run(tampered, good, trusted) == "refused", $"{name}: a payload that differs from its signed checksum is refused and deleted");
            Check(Run(payload, good, []) == "refused", $"{name}: with no trusted key nothing installs");
        }

        // Publisher pinning: when the running build is signed, an unsigned update is refused; the same publisher passes.
        var signed = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");
        var unsigned = Path.Combine(Path.GetTempPath(), $"xpsm-unsigned-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(unsigned, RandomNumberGenerator.GetBytes(512));
        try
        {
            Check(Throws<InvalidDataException>(() => Updater.VerifyPublisher(unsigned, signed)), "a signed build refuses an unsigned update");
            Updater.VerifyPublisher(signed, signed);
            Updater.VerifyPublisher(unsigned, unsigned); // An unsigned build relies on the release signature alone.
        }
        finally { File.Delete(unsigned); }
    }

    sealed class FixtureHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var name = Uri.UnescapeDataString(request.RequestUri!.Segments[^1]);
            return Task.FromResult(files.TryGetValue(name, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    // ---- 8: staging folders

    static void FolderChecks()
    {
        var open = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"xpsm-open-{Guid.NewGuid():N}"));
        try
        {
            var acl = open.GetAccessControl();
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
            open.SetAccessControl(acl);
            Check(!MachineData.IsProtected(open), "a folder Users can modify is not protected");
        }
        finally { open.Delete(); }

        if (!Elevated) return;
        var shut = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"xpsm-shut-{Guid.NewGuid():N}"));
        shut.Create(MachineData.ProtectedAcl());
        try { Check(MachineData.IsProtected(shut), "a folder only Administrators and SYSTEM can modify is protected"); }
        finally { shut.Delete(); }
    }

    // ---- Extras

    static void ExtraChecks()
    {
        var broken = new FanCurve("Holes", [new(50, 3000), null!, new(80, 6000)]);
        Check(broken.Validate() is not null, "a null curve point is an invalid curve, not an exception");
        var normalized = new PolicyConfiguration { Curves = [.. FanCurve.Presets, broken], ManualFan = FanSetting.ForCurve("Holes") }.Normalize();
        Check(normalized.FindCurve("Holes") is null && normalized.ManualFan == FanSetting.Auto, "a corrupted curve is dropped and its rule falls back to BIOS auto");

        // A window opened earlier holds an old copy; the CLI then changes another field.
        var store = new MemoryPolicyStore();
        store.Update(c => c with { IntervalSeconds = 5 });
        store.Update(c => c with { LinkWindowsPowerMode = true });
        var final = store.Read();
        Check(final.IntervalSeconds == 5 && final.LinkWindowsPowerMode, "independent edits both survive");
        Check(final.Revision() == PolicyConfiguration.Revision(final.ToJson()), "the revision fingerprint is stable");

        using var big = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2 * 1024 * 1024]) };
        Check(Throws<InvalidDataException>(() => Updater.ReadLimitedAsync(big, 1024 * 1024).GetAwaiter().GetResult()), "oversized update metadata is refused");
        using var small = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) };
        Check(Updater.ReadLimitedAsync(small, 1024).GetAwaiter().GetResult().Length == 100, "metadata within the limit is read");

        var live = new TelemetryViewModel();
        var panel = live.Acquire(detailed: false);
        Check(live.IsSampling && !live.IsDetailed, "the quick panel samples battery only");
        var window = live.Acquire(detailed: false);
        Check(!live.IsDetailed, "Home does not start the detailed counters");
        window.SetDetailed(true);
        Check(live.IsDetailed, "Monitor turns the detailed counters on");
        window.Pause();
        Check(live.IsSampling && !live.IsDetailed, "a minimised window drops detail while the panel keeps the basics");
        panel.Dispose();
        Check(!live.IsSampling, "nothing samples once no view is visible");
        window.Dispose();
        live.Dispose();
    }

    static void ServiceQueryChecks()
    {
        Check(!BackgroundService.Exists("XpsManagerNoSuchService"), "an absent service is not installed");
        Check(BackgroundService.Exists("Winmgmt"), "a running service exists");
        var stopped = System.ServiceProcess.ServiceController.GetServices()
            .FirstOrDefault(s => s.Status == System.ServiceProcess.ServiceControllerStatus.Stopped);
        if (stopped is not null) Check(BackgroundService.Exists(stopped.ServiceName), "a stopped service exists");
    }

    static void IdleStatusChecks()
    {
        var store = new CountingStore(new PolicyConfiguration { LinkWindowsPowerMode = false, ManualFan = FanSetting.Auto });
        var hw = new Firmware { Temp = 60 };
        using var engine = new PolicyEngine("test", store, new Windows { Mode = WindowsPowerMode.Balanced }, new Thermal(), hw, () => true);
        engine.ApplyNow();
        Thread.Sleep(600);
        var writes = store.StatusWrites;
        engine.ApplyNow();
        Thread.Sleep(1200);
        Check(writes == 1 && store.StatusWrites == 1, "one status write, then nothing while nothing changes");
        Check(hw.ReadsStarted == 0, "BIOS auto reads no sensors");
    }

    sealed class CountingStore(PolicyConfiguration config) : IPolicyStore
    {
        readonly MemoryPolicyStore _inner = new(config);
        public int StatusWrites;
        public PolicyConfiguration Read() => _inner.Read();
        public void Write(PolicyConfiguration c) => _inner.Write(c);
        public PolicyConfiguration Update(Func<PolicyConfiguration, PolicyConfiguration> edit) => _inner.Update(edit);
        public PolicyStatus? ReadStatus() => _inner.ReadStatus();
        public void WriteStatus(PolicyStatus status) { Interlocked.Increment(ref StatusWrites); _inner.WriteStatus(status); }
    }

    static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
    }

    /// <summary>Fake EC: tracks whether automatic control is off, and can fail writes, rollbacks and restores.</summary>
    sealed class Firmware : IFanLoopHardware
    {
        int _reads;
        public int? Temp { get; set; }
        public bool Manual { get; private set; }
        public bool Fail { get; set; }
        public bool RollbackFails { get; set; }
        public int RestoreFailures { get; set; }
        public ManualResetEventSlim? BlockReads { get; set; }
        public int ReadsStarted => _reads;
        public List<string> Ops { get; } = [];

        public int? ReadCpuCelsius()
        {
            Interlocked.Increment(ref _reads);
            BlockReads?.Wait();
            return Temp;
        }

        public void ApplyRpm(int rpm, bool enterManual)
        {
            Ops.Add($"Apply:{rpm}:{(enterManual ? "manual" : "update")}");
            if (enterManual) Manual = true;
            if (!Fail) return;
            if (!RollbackFails) Manual = false; // FanController's own rollback
            throw new BiosException("simulated SMM failure");
        }

        public void RestoreAuto()
        {
            Ops.Add("RestoreAuto");
            if (RestoreFailures > 0)
            {
                RestoreFailures--;
                throw new BiosException("simulated restore failure");
            }
            Manual = false;
        }
    }

    sealed class Windows : IWindowsPowerModeClient
    {
        public WindowsPowerMode? Mode { get; set; }
        public WindowsPowerMode? Read() => Mode;
        public WindowsPowerState ReadState() => new(Mode, WindowsPowerMode.BestPerformance, WindowsPowerMode.BestPowerEfficiency, true);
        public void Set(WindowsPowerMode mode) => Mode = mode;
    }

    sealed class Thermal : IThermalProfiles
    {
        public bool Throw { get; set; }
        public (string? Current, IReadOnlyList<string> Available) Read() => Throw
            ? throw new BiosException("simulated thermal provider failure")
            : ("Optimized", ["Optimized", "Quiet", "UltraPerformance"]);
        public void Set(string value) { if (Throw) throw new BiosException("simulated thermal write failure"); }
    }
}
