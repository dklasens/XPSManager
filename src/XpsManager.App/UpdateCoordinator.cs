using System.Net.Http;
using System.Windows.Threading;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>Checks GitHub releases daily (opt-out), surfaces a newer version and installs it on request.</summary>
public sealed class UpdateCoordinator : Observable, IDisposable
{
    static readonly TimeSpan CheckEvery = TimeSpan.FromHours(24);
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(1) };
    readonly HttpClient _http = Updater.CreateClient();
    readonly Updater _updater;
    readonly InstallKind _kind = Updater.DetectInstallKind();
    AvailableUpdate? _available;
    string _status = "";
    bool _busy;
    double _progress;

    public UpdateCoordinator()
    {
        _updater = new Updater(_http);
        _timer.Tick += async (_, _) => await CheckIfDueAsync();
    }

    public event Action<AvailableUpdate>? Found;

    public string CurrentVersion => Updater.DisplayVersion(Updater.CurrentVersion);
    public InstallKind Kind => _kind;
    public AvailableUpdate? Available { get => _available; private set { if (Set(ref _available, value)) Raise(); } }
    public bool HasUpdate => _available is not null;
    public string UpdateTitle => _available is { } u ? $"XPS Manager {u.Tag} is available" : "";
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) Raise(); } }
    public bool CanCheck => !IsBusy;
    public bool Installing { get; private set; }
    public bool CanInstall => _available is { CanInstall: true } && !IsBusy;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    public bool AutoCheck
    {
        get => AppSettings.CheckForUpdates;
        set { AppSettings.CheckForUpdates = value; OnPropertyChanged(); if (value) _ = CheckIfDueAsync(); }
    }

    void Raise()
    {
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(UpdateTitle));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanInstall));
    }

    public void Start()
    {
        Updater.CleanUpPortableBackup();
        _timer.Start();
        // Give sign-in a moment before touching the network.
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        first.Tick += async (_, _) => { first.Stop(); await CheckIfDueAsync(); };
        first.Start();
    }

    async Task CheckIfDueAsync()
    {
        if (!AppSettings.CheckForUpdates || IsBusy) return;
        if (AppSettings.LastUpdateCheck is { } last && DateTimeOffset.Now - last < CheckEvery) return;
        await CheckAsync(userInitiated: false);
    }

    public async Task CheckAsync(bool userInitiated = true)
    {
        if (IsBusy) return;
        IsBusy = true;
        Status = "Checking GitHub for updates…";
        try
        {
            var update = await _updater.CheckAsync(_kind);
            AppSettings.LastUpdateCheck = DateTimeOffset.Now;
            if (update is not null && !userInitiated && AppSettings.SkippedVersion == update.Tag) update = null;
            Available = update;
            Status = update switch
            {
                null => $"XPS Manager {CurrentVersion} is up to date.",
                { CanInstall: true } => $"{update.Tag} is ready to install.",
                _ => $"{update.Tag} is available. This build cannot verify updates itself; download it from the release page.",
            };
            if (update is not null) Found?.Invoke(update);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException)
        {
            Status = userInitiated ? "Could not check for updates: " + e.Message : "";
            AppLog.Info("Update check failed: " + e.Message);
        }
        finally { IsBusy = false; }
    }

    public void Skip()
    {
        if (_available is { } u) AppSettings.SkippedVersion = u.Tag;
        Available = null;
        Status = "";
    }

    /// <summary>Downloads, verifies and launches the installer. Returns true when the app should exit now.</summary>
    public async Task<bool> InstallAsync()
    {
        if (_available is not { } update || IsBusy) return false;
        IsBusy = true;
        Progress = 0;
        try
        {
            Status = $"Downloading {update.Payload.Name}…";
            var progress = new Progress<double>(p => Progress = p);
            var file = await Task.Run(() => _updater.DownloadAsync(update, progress));
            Installing = true;
            Status = "Verified. Installing…";
            await Task.Run(() =>
            {
                AppLog.Info($"Installing update {update.Tag} ({_kind}).");
                Updater.Install(file, _kind);
            });
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or IOException
            or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Status = "Update failed: " + e.Message;
            AppLog.Error("Update failed: " + e.Message);
            return false;
        }
        finally { Installing = false; IsBusy = false; }
    }

    public void Dispose()
    {
        _timer.Stop();
        _http.Dispose();
    }
}
