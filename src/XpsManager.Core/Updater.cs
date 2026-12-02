using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace XpsManager.Core;

public enum InstallKind
{
    /// <summary>Installed by the MSI into Program Files: updates install the next MSI.</summary>
    Msi,
    /// <summary>The portable single-file EXE: updates replace the EXE in place.</summary>
    Portable,
}

public sealed record ReleaseAsset(string Name, Uri Url, long Size);

public sealed record AvailableUpdate(Version Version, string Tag, Uri Page, string Notes, ReleaseAsset Payload, ReleaseAsset Checksums);

/// <summary>
/// Checks the project's GitHub releases and installs a newer version. Downloads go to the protected
/// %ProgramData%\XpsManager\Updates folder and must match the release's SHA256SUMS.txt. When the running
/// build is Authenticode-signed, the update must be signed by the same certificate.
/// </summary>
public sealed class Updater(HttpClient http)
{
    public const string Repository = "dklasens/XPSManager";
    static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");
    const long MaxPayloadBytes = 200L * 1024 * 1024;

    public static Version CurrentVersion { get; } = ParseVersion(typeof(Updater).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion)
        ?? typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);

    public static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { Timeout = TimeSpan.FromMinutes(5) };
        // GitHub requires a User-Agent; keep it generic.
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("XpsManager-Updater", CurrentVersion.ToString(3)));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    /// <summary>MSI installs live in Program Files and are recorded by the installer.</summary>
    public static InstallKind DetectInstallKind()
    {
        var exe = Environment.ProcessPath ?? "";
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (exe.StartsWith(programFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && MsiManaged())
            return InstallKind.Msi;
        return InstallKind.Portable;
    }

    static bool MsiManaged()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(@"SOFTWARE\XpsManager\Installer");
            return key?.GetValue("Managed") is int managed && managed == 1;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return false; }
    }

    public async Task<AvailableUpdate?> CheckAsync(InstallKind kind, CancellationToken cancel = default)
    {
        using var response = await http.GetAsync(LatestRelease, cancel);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(await response.Content.ReadAsStreamAsync(cancel), cancellationToken: cancel)
            ?? throw new InvalidDataException("GitHub returned an empty release.");
        return Evaluate(release, kind, CurrentVersion);
    }

    /// <summary>Pure release selection, unit-tested with fixtures.</summary>
    public static AvailableUpdate? Evaluate(GitHubRelease release, InstallKind kind, Version current)
    {
        if (release.Draft || release.Prerelease) return null;
        if (ParseVersion(release.TagName) is not { } version || version <= current) return null;
        var assets = release.Assets ?? [];
        ReleaseAsset? Find(Func<string, bool> match) => assets
            .Where(a => a.Name is not null && match(a.Name) && Uri.TryCreate(a.Url, UriKind.Absolute, out var u) && IsGitHub(u))
            .Select(a => new ReleaseAsset(a.Name!, new Uri(a.Url!), a.Size))
            .FirstOrDefault();
        var v = version.ToString(3);
        var payload = kind == InstallKind.Msi
            ? Find(n => string.Equals(n, $"XpsManager-{v}-win-x64.msi", StringComparison.OrdinalIgnoreCase))
            : Find(n => string.Equals(n, "XpsManager.exe", StringComparison.OrdinalIgnoreCase));
        var sums = Find(n => string.Equals(n, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
        if (payload is null || sums is null) return null;
        var page = Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var p) && IsGitHub(p) ? p : new Uri($"https://github.com/{Repository}/releases");
        return new AvailableUpdate(version, release.TagName!, page, release.Body ?? "", payload, sums);
    }

    static bool IsGitHub(Uri uri) => uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase));

    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().TrimStart('v', 'V').Split('+', '-')[0];
        return Version.TryParse(core, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    /// <summary>Downloads and verifies the update; returns the verified local file in the protected updates folder.</summary>
    public async Task<string> DownloadAsync(AvailableUpdate update, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        if (update.Payload.Size is <= 0 or > MaxPayloadBytes) throw new InvalidDataException("The update has an unexpected size.");
        var dir = MachineData.SecureDirectory("Updates")
            ?? throw new UnauthorizedAccessException("The protected updates folder is unavailable. Run XPS Manager as administrator.");
        foreach (var old in Directory.EnumerateFiles(dir)) TryDelete(old);

        var sums = await http.GetStringAsync(update.Checksums.Url, cancel);
        var expected = ExpectedHash(sums, update.Payload.Name)
            ?? throw new InvalidDataException($"SHA256SUMS.txt has no entry for {update.Payload.Name}.");

        var path = Path.Combine(dir, update.Payload.Name);
        using (var response = await http.GetAsync(update.Payload.Url, HttpCompletionOption.ResponseHeadersRead, cancel))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cancel);
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancel)) > 0)
            {
                total += read;
                if (total > MaxPayloadBytes) throw new InvalidDataException("The update is larger than expected.");
                await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                progress?.Report((double)total / update.Payload.Size);
            }
        }

        try
        {
            string actual;
            await using (var file = File.OpenRead(path))
                actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancel));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded update does not match its published checksum.");
            VerifySignerMatchesRunningBuild(path);
            return path;
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    /// <summary>Parses "hash␠␠name" lines (GNU sha256sum format).</summary>
    public static string? ExpectedHash(string sums, string name)
    {
        foreach (var raw in sums.Split('\n'))
        {
            var line = raw.Trim();
            var space = line.IndexOf(' ');
            if (space != 64) continue;
            var file = line[space..].Trim().TrimStart('*');
            if (string.Equals(file, name, StringComparison.Ordinal) && line[..64].All(Uri.IsHexDigit))
                return line[..64].ToLowerInvariant();
        }
        return null;
    }

    /// <summary>
    /// When this build is signed, the update must carry a certificate with the same subject and public key. An unsigned
    /// running build accepts the checksum alone; code signing is planned (docs/SECURITY.md).
    /// </summary>
    static void VerifySignerMatchesRunningBuild(string path)
    {
        var running = SignerOf(Environment.ProcessPath);
        if (running is null) return;
        var candidate = SignerOf(path) ?? throw new InvalidDataException("This build is signed, but the update is not.");
        if (!string.Equals(running.Subject, candidate.Subject, StringComparison.Ordinal) ||
            !running.GetPublicKey().AsSpan().SequenceEqual(candidate.GetPublicKey()))
            throw new InvalidDataException("The update is signed by a different publisher.");
    }

    static X509Certificate2? SignerOf(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
#pragma warning disable SYSLIB0057 // Reading the Authenticode signer has no X509CertificateLoader equivalent.
            return new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    /// <summary>
    /// Starts the installation and returns; the caller exits so files can be replaced. The app relaunches afterwards.
    /// </summary>
    public static void Install(string verifiedFile, InstallKind kind)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var cmd = Path.Combine(system, "cmd.exe");
        if (kind == InstallKind.Msi)
        {
            var msiexec = Path.Combine(system, "msiexec.exe");
            var app = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "XPS Manager", "XpsManager.exe");
            RequireSafePath(verifiedFile);
            // cmd /c strips the outer quotes; the inner quotes protect paths with spaces.
            var command = $"/d /c \"\"{msiexec}\" /i \"{verifiedFile}\" /passive /norestart & start \"\" \"{app}\"\"";
            Process.Start(new ProcessStartInfo(cmd, command) { UseShellExecute = false, CreateNoWindow = true });
            return;
        }

        var current = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the running executable.");
        RequireSafePath(verifiedFile);
        RequireSafePath(current);
        var backup = current + ".old";
        TryDelete(backup);
        // A running EXE can be renamed but not overwritten.
        File.Move(current, backup);
        try { File.Copy(verifiedFile, current, overwrite: false); }
        catch { File.Move(backup, current); throw; }
        var restart = $"/d /c \"ping -n 3 127.0.0.1 >nul & start \"\" \"{current}\"\"";
        Process.Start(new ProcessStartInfo(cmd, restart) { UseShellExecute = false, CreateNoWindow = true });
    }

    /// <summary>Removes the backup a portable update leaves behind.</summary>
    public static void CleanUpPortableBackup()
    {
        if (Environment.ProcessPath is { } exe) TryDelete(exe + ".old");
    }

    static void RequireSafePath(string path)
    {
        if (path.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!', '\r', '\n']) >= 0)
            throw new InvalidOperationException("The install path contains characters that cannot be passed safely to the installer.");
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("assets")] public List<GitHubAsset>? Assets { get; set; }
}

public sealed class GitHubAsset
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("browser_download_url")] public string? Url { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
}
