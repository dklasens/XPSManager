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

public sealed record AvailableUpdate(Version Version, string Tag, Uri Page, string Notes, ReleaseAsset Payload, ReleaseAsset Checksums, ReleaseAsset Signature)
{
    /// <summary>False when this build has no release signing key: the update is shown, but installs from the release page.</summary>
    public bool CanInstall => ReleaseSigning.HasTrustedKey;
}

/// <summary>
/// Checks the project's GitHub releases and installs a newer version. A release is trusted only when its
/// SHA256SUMS.txt carries a valid signature from the offline release key compiled into this build
/// (<see cref="ReleaseSigning"/>); GitHub alone is not trusted. The payload must match its signed checksum, and when the
/// running build is Authenticode-signed the payload must carry a valid signature from the same publisher. Downloads go
/// to the protected %ProgramData%\XpsManager\Updates folder and are re-checked immediately before they run.
/// </summary>
/// <param name="trustedKeys">Release keys to trust; defaults to the compiled-in <see cref="ReleaseSigning.PublicKeys"/> (tests pass their own).</param>
/// <param name="stagingDirectory">Where downloads go; defaults to the protected Updates folder under ProgramData (tests pass a temporary folder).</param>
public sealed class Updater(HttpClient http, IReadOnlyList<string>? trustedKeys = null, string? stagingDirectory = null)
{
    public const string Repository = "dklasens/XPSManager";
    static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");
    const long MaxPayloadBytes = 200L * 1024 * 1024;
    const int MaxReleaseJsonBytes = 1024 * 1024;
    const int MaxChecksumBytes = 64 * 1024;
    const int MaxSignatureBytes = 4 * 1024;

    public static Version CurrentVersion { get; } = ParseVersion(typeof(Updater).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion)
        ?? typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>The version as people see it: "v3.1", or "v3.1.2" for a patch release.</summary>
    public static string DisplayVersion(Version version) => "v" + version.ToString(version.Build > 0 ? 3 : 2);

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
        using var response = await http.GetAsync(LatestRelease, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var body = await ReadLimitedAsync(response, MaxReleaseJsonBytes, cancel);
        var release = JsonSerializer.Deserialize<GitHubRelease>(body)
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
        var signature = Find(n => string.Equals(n, ReleaseSigning.SignatureAsset, StringComparison.OrdinalIgnoreCase));
        if (payload is null || sums is null || signature is null) return null; // Unsigned releases are never offered.
        var page = Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var p) && IsGitHub(p) ? p : new Uri($"https://github.com/{Repository}/releases");
        return new AvailableUpdate(version, release.TagName!, page, release.Body ?? "", payload, sums, signature);
    }

    static bool IsGitHub(Uri uri) => uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase));

    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().TrimStart('v', 'V').Split('+', '-')[0];
        return Version.TryParse(core, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    /// <summary>
    /// Downloads and verifies the update: the checksum file's signature against the compiled-in release key, the payload
    /// against its signed checksum, and the publisher when this build is signed. Returns the verified file in the
    /// protected updates folder.
    /// </summary>
    public async Task<VerifiedUpdate> DownloadAsync(AvailableUpdate update, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var keys = trustedKeys ?? ReleaseSigning.PublicKeys;
        if (keys.Count == 0) throw new InvalidOperationException("This build has no release signing key. Download the update from the release page.");
        if (update.Payload.Size is <= 0 or > MaxPayloadBytes) throw new InvalidDataException("The update has an unexpected size.");
        var dir = stagingDirectory ?? MachineData.SecureDirectory("Updates")
            ?? throw new UnauthorizedAccessException("The protected updates folder is unavailable. Run XPS Manager as administrator.");
        foreach (var old in Directory.EnumerateFiles(dir)) TryDelete(old);

        var sums = await GetLimitedAsync(update.Checksums.Url, MaxChecksumBytes, cancel);
        var signature = System.Text.Encoding.ASCII.GetString(await GetLimitedAsync(update.Signature.Url, MaxSignatureBytes, cancel));
        if (!ReleaseSigning.Verify(update.Version, sums, signature, keys))
            throw new InvalidDataException("The release checksums are not signed by the XPS Manager release key. The update was not installed.");
        var expected = ExpectedHash(System.Text.Encoding.ASCII.GetString(sums), update.Payload.Name)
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
            var verified = new VerifiedUpdate(path, expected);
            using (verified.Check()) { }
            return verified;
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    async Task<byte[]> GetLimitedAsync(Uri url, int limit, CancellationToken cancel)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        return await ReadLimitedAsync(response, limit, cancel);
    }

    /// <summary>Reads a response body, refusing one larger than <paramref name="limit"/> before buffering it.</summary>
    public static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken cancel = default)
    {
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("The update metadata is larger than expected.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancel);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException("The update metadata is larger than expected.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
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
    /// When this build carries a valid Authenticode signature, the update must carry a valid signature from the same
    /// publisher (same certificate subject and public key). An unsigned build relies on the signed checksums.
    /// </summary>
    public static void VerifyPublisher(string path, string? runningExe)
    {
        if (Authenticode.TrustedSigner(runningExe) is not { } running) return;
        using (running)
        {
            using var candidate = Authenticode.TrustedSigner(path)
                ?? throw new InvalidDataException("This build is signed, but the update has no valid signature.");
            if (!string.Equals(running.Subject, candidate.Subject, StringComparison.Ordinal) ||
                !running.GetPublicKey().AsSpan().SequenceEqual(candidate.GetPublicKey()))
                throw new InvalidDataException("The update is signed by a different publisher.");
        }
    }

    /// <summary>
    /// Starts the installation and returns; the caller exits so files can be replaced. The app relaunches afterwards.
    /// The file is re-verified while held open against writes, immediately before the installer starts.
    /// </summary>
    public static void Install(VerifiedUpdate update, InstallKind kind)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        using var hold = update.Check();
        if (kind == InstallKind.Msi)
        {
            var cmd = Path.Combine(system, "cmd.exe");
            var msiexec = Path.Combine(system, "msiexec.exe");
            var app = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "XPS Manager", "XpsManager.exe");
            RequireSafePath(update.Path);
            // Every program is named by absolute path (start is a cmd built-in), and the working directory is System32,
            // so nothing is looked up in a user-writable folder. cmd /c strips the outer quotes.
            var command = $"/d /c \"\"{msiexec}\" /i \"{update.Path}\" /passive /norestart & start \"\" \"{app}\"\"";
            Process.Start(new ProcessStartInfo(cmd, command) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = system });
            return;
        }

        var current = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the running executable.");
        var backup = current + ".old";
        TryDelete(backup);
        // A running EXE can be renamed but not overwritten.
        File.Move(current, backup);
        try
        {
            using (var target = new FileStream(current, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                hold.Position = 0;
                hold.CopyTo(target);
            }
        }
        catch { TryDelete(current); File.Move(backup, current); throw; }
        // The new copy waits for this process to exit itself; no shell or helper program is involved.
        var start = new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(current)! };
        start.ArgumentList.Add(AfterUpdateArgument);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Process.Start(start);
    }

    /// <summary>Passed to the new portable copy with this process's ID, so it starts once the old copy has exited.</summary>
    public const string AfterUpdateArgument = "--after-update";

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

/// <summary>A downloaded update in the protected folder and the signed checksum it was verified against.</summary>
public sealed class VerifiedUpdate(string path, string sha256)
{
    public string Path => path;
    public string Sha256 => sha256;

    /// <summary>
    /// Re-verifies the file (checksum and publisher) and returns it open for reading with writes and deletion blocked,
    /// so what was checked is what gets installed. Dispose the stream to release it.
    /// </summary>
    public FileStream Check()
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded update does not match its signed checksum.");
            Updater.VerifyPublisher(path, Environment.ProcessPath);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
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
