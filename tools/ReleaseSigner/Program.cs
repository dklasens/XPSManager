using System.Security.Cryptography;
using System.Text;
using XpsManager.Core;

// Offline release signing for XPS Manager (docs/RELEASING.md).
//   ReleaseSigner keygen <private-key.pem> [--source <ReleaseSigning.cs>]
//   ReleaseSigner sign   <private-key.pem> <version> <SHA256SUMS.txt> <SHA256SUMS.txt.sig>
//   ReleaseSigner verify <version> <SHA256SUMS.txt> <SHA256SUMS.txt.sig>
//   ReleaseSigner password <private-key.pem>   (same key, new password)
// The private key is an ECDSA P-256 key in encrypted PKCS#8 PEM. Passwords are typed at the console, never passed
// as arguments or environment variables.

try
{
    switch (args)
    {
        case ["keygen", var keyFile, .. var rest]:
            return KeyGen(keyFile, rest is ["--source", var source] ? source : null);
        case ["sign", var keyFile, var version, var sums, var output]:
            return Sign(keyFile, ParseVersion(version), sums, output);
        case ["verify", var version, var sums, var signature]:
            return Verify(ParseVersion(version), sums, signature);
        case ["password", var keyFile]:
            return ChangePassword(keyFile);
        default:
            Console.Error.WriteLine("usage: ReleaseSigner keygen <key.pem> [--source <ReleaseSigning.cs>] | sign <key.pem> <version> <sums> <sig> | verify <version> <sums> <sig> | password <key.pem>");
            return 2;
    }
}
catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 1;
}

static int KeyGen(string keyFile, string? source)
{
    if (File.Exists(keyFile)) throw new IOException($"{keyFile} already exists. Move it away first; a release key is not replaced lightly.");
    var password = ReadPassword("New key password: ");
    if (password.Length < 12) throw new ArgumentException("Use a password of at least 12 characters.");
    if (ReadPassword("Repeat the password: ") != password) throw new ArgumentException("The passwords differ.");

    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var pem = key.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyFile))!);
    File.WriteAllText(keyFile, pem, Encoding.ASCII);
    var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    Console.WriteLine($"Private key written to {Path.GetFullPath(keyFile)}. Back it up offline; it is never needed by CI.");
    Console.WriteLine("Public key: " + publicKey);

    if (source is not null)
    {
        var text = File.ReadAllText(source);
        const string end = "        // RELEASE-KEYS-END";
        if (!text.Contains(end, StringComparison.Ordinal)) throw new InvalidDataException($"No RELEASE-KEYS-END marker in {source}.");
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var updated = text.Replace(end, $"        \"{publicKey}\",{newline}{end}", StringComparison.Ordinal);
        File.WriteAllText(source, updated);
        Console.WriteLine($"Added the public key to {source}. Commit it; builds from then on verify releases signed with this key.");
    }
    return 0;
}

static int Sign(string keyFile, Version version, string sumsFile, string output)
{
    var sums = File.ReadAllBytes(sumsFile);
    if (sums.Length > 64 * 1024) throw new InvalidDataException("SHA256SUMS.txt is unexpectedly large.");
    using var key = ECDsa.Create();
    key.ImportFromEncryptedPem(File.ReadAllText(keyFile), ReadPassword($"Password for {Path.GetFileName(keyFile)}: "));
    if (key.KeySize != 256) throw new CryptographicException("The release key must be ECDSA P-256.");
    var signature = ReleaseSigning.Sign(version, sums, key);
    var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    if (!ReleaseSigning.Verify(version, sums, signature, [publicKey])) throw new CryptographicException("The new signature does not verify.");
    File.WriteAllText(output, signature + "\n", Encoding.ASCII);
    Console.WriteLine($"Signed v{version.ToString(3)} checksums → {output}");
    if (!ReleaseSigning.PublicKeys.Contains(publicKey))
        Console.Error.WriteLine("warning: this key is not compiled into this build of XPS Manager. Installed copies will only accept it once a build containing it is installed.");
    return 0;
}

/// <summary>
/// Re-encrypts the same private key with a new password. The public key, and so every installed copy's trust, is
/// unchanged. The file is replaced only after the new copy has been read back with the new password.
/// </summary>
static int ChangePassword(string keyFile)
{
    var full = Path.GetFullPath(keyFile);
    using var key = ECDsa.Create();
    key.ImportFromEncryptedPem(File.ReadAllText(full), ReadPassword("Current password: "));
    var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    var password = ReadPassword("New password: ");
    if (password.Length < 12) throw new ArgumentException("Use a password of at least 12 characters.");
    if (ReadPassword("Repeat the new password: ") != password) throw new ArgumentException("The passwords differ.");

    var pem = key.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
    using (var check = ECDsa.Create())
    {
        check.ImportFromEncryptedPem(pem, password);
        if (Convert.ToBase64String(check.ExportSubjectPublicKeyInfo()) != publicKey)
            throw new CryptographicException("The re-encrypted key does not match; nothing was changed.");
    }
    var temporary = full + ".new";
    File.WriteAllText(temporary, pem, Encoding.ASCII);
    File.Move(temporary, full, overwrite: true); // No copy under the old password is kept.
    Console.WriteLine($"Password changed for {full}. The key itself is unchanged{(ReleaseSigning.PublicKeys.Contains(publicKey) ? " and matches the key built into XPS Manager" : "")}.");
    Console.WriteLine("Replace any backups of the key file: they are still protected by the old password.");
    return 0;
}

static int Verify(Version version, string sumsFile, string signatureFile)
{
    var ok = ReleaseSigning.Verify(version, File.ReadAllBytes(sumsFile), File.ReadAllText(signatureFile), ReleaseSigning.PublicKeys);
    Console.WriteLine(ok ? "valid: signed by a compiled-in release key" : "INVALID: not signed by a compiled-in release key");
    return ok ? 0 : 1;
}

static Version ParseVersion(string text) =>
    Updater.ParseVersion(text) ?? throw new ArgumentException($"'{text}' is not a version like 3.0.1.");

static string ReadPassword(string prompt)
{
    if (Console.IsInputRedirected) throw new IOException("Type the password at an interactive console.");
    Console.Write(prompt);
    var password = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (password.Length > 0) password.Length--; continue; }
        if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
    }
    Console.WriteLine();
    return password.ToString();
}
