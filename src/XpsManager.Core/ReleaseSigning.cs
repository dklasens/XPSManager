using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace XpsManager.Core;

/// <summary>
/// Release authenticity independent of GitHub. Each release's SHA256SUMS.txt is signed offline by the maintainer with
/// an ECDSA P-256 key that never goes to CI or GitHub; the public half is compiled in below. The signature also covers
/// the version, so an older signed release cannot be replayed as a newer one. See docs/RELEASING.md.
/// </summary>
public static class ReleaseSigning
{
    public const string SignatureAsset = "SHA256SUMS.txt.sig";

    /// <summary>
    /// SubjectPublicKeyInfo (base64) of the release signing keys. More than one allows a key rotation.
    /// Written by tools/New-ReleaseSigningKey.ps1. While empty, updates are found but never installed automatically.
    /// </summary>
    public static IReadOnlyList<string> PublicKeys { get; } =
    [
        // RELEASE-KEYS-BEGIN
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE4loe6opnbyvbfzKDo0BUth0rDLQ/Pu1cde25HRalsZnwA5+yvU+QQ/zE2K08czvJuaHR8Vo+83L+c/6pZyXsFw==",
        // RELEASE-KEYS-END
    ];

    public static bool HasTrustedKey => PublicKeys.Count > 0;

    /// <summary>The exact bytes that are signed: a version line, then SHA256SUMS.txt as published.</summary>
    public static byte[] SignedMessage(Version version, ReadOnlySpan<byte> sums)
    {
        var header = Encoding.ASCII.GetBytes($"XPS Manager release v{version.ToString(3)}\n");
        var message = new byte[header.Length + sums.Length];
        header.CopyTo(message, 0);
        sums.CopyTo(message.AsSpan(header.Length));
        return message;
    }

    /// <summary>True when <paramref name="signature"/> (base64 DER) is a valid signature by one of <paramref name="keys"/>.</summary>
    public static bool Verify(Version version, ReadOnlySpan<byte> sums, string signature, IEnumerable<string> keys)
    {
        byte[] sig;
        try { sig = Convert.FromBase64String(signature.Trim()); }
        catch (FormatException) { return false; }
        var message = SignedMessage(version, sums);
        foreach (var key in keys)
        {
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
                if (ecdsa.KeySize == 256 && ecdsa.VerifyData(message, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                    return true;
            }
            catch (Exception e) when (e is CryptographicException or FormatException) { }
        }
        return false;
    }

    /// <summary>Signs a release (used by tools/Sign-Release.ps1 and the tests).</summary>
    public static string Sign(Version version, ReadOnlySpan<byte> sums, ECDsa key) =>
        Convert.ToBase64String(key.SignData(SignedMessage(version, sums), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
}

/// <summary>Authenticode verification through WinVerifyTrust: the signature must be valid for the file's own bytes.</summary>
public static class Authenticode
{
    /// <summary>
    /// The signer's certificate when <paramref name="path"/> carries a valid, trusted Authenticode signature; otherwise
    /// null. Extracting a certificate alone proves nothing, so the file is verified first.
    /// </summary>
    public static X509Certificate2? TrustedSigner(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || !IsTrusted(path)) return null;
        try
        {
#pragma warning disable SYSLIB0057 // Reading the Authenticode signer has no X509CertificateLoader equivalent.
            return new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        }
        catch (CryptographicException) { return null; }
    }

    public static bool IsTrusted(string path)
    {
        var file = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = path };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(file, filePtr, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,            // WTD_UI_NONE
                fdwRevocationChecks = 1,   // WTD_REVOKE_WHOLECHAIN
                dwUnionChoice = 1,         // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,         // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x80,        // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            var action = GenericVerifyV2;
            var result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = 2;        // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return result == 0;
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WinTrustFileInfo
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WinTrustData data);
}
