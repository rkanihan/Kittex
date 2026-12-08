using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public sealed class RemoteCertificateManager
{
    public const int DefaultValidityYears = 3;
    public const string CertSubjectDistinguishedName = "CN=Kittex Remote Control, O=Kittex";
    public const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    private const string DpapiDescription = "KittexRemoteControlCert";

    private static readonly JsonSerializerOptions EnvelopeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly object _gate = new();
    private readonly string _remoteControlDirectory;
    private readonly string _encryptedPfxPath;

    public RemoteCertificateManager(string remoteControlDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteControlDirectory);
        string fullDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(remoteControlDirectory.Trim()));
        if (!Directory.Exists(fullDir) &&
            (fullDir.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
             fullDir.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase)))
        {
            fullDir = Path.GetDirectoryName(fullDir)
                ?? throw new ArgumentException("Invalid remote control directory.", nameof(remoteControlDirectory));
        }

        Directory.CreateDirectory(fullDir);
        _remoteControlDirectory = fullDir;
        _encryptedPfxPath = Path.Combine(_remoteControlDirectory, "remote-cert.pfx.dpapi");
    }

    public string EncryptedPfxPath => _encryptedPfxPath;

    public X509Certificate2 LoadOrCreateServerCertificate(out string fingerprintSha256)
    {
        lock (_gate)
        {
            if (TryLoadExistingCertificateLocked(out var existingCert, out string existingFp) && existingCert is not null)
            {
                fingerprintSha256 = existingFp;
                return existingCert;
            }

            return CreateAndPersistCertificateLocked(out fingerprintSha256);
        }
    }

    public X509Certificate2 RotateServerCertificate(out string fingerprintSha256)
    {
        lock (_gate)
        {
            return CreateAndPersistCertificateLocked(out fingerprintSha256);
        }
    }

    public static string ComputeCertificateFingerprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        byte[] hash = SHA256.HashData(certificate.RawDataMemory.Span);
        return string.Concat("sha256:", Convert.ToHexStringLower(hash));
    }

    private bool TryLoadExistingCertificateLocked(out X509Certificate2? certificate, out string fingerprintSha256)
    {
        certificate = null;
        fingerprintSha256 = "";

        if (!File.Exists(_encryptedPfxPath))
            return false;

        byte[]? decrypted = null;
        byte[]? pfxBytes = null;
        X509Certificate2? loaded = null;
        try
        {
            byte[] encrypted = File.ReadAllBytes(_encryptedPfxPath);
            if (encrypted.Length == 0)
                return false;

            decrypted = RemoteDpapiHelper.Unprotect(encrypted, DpapiDescription);
            var envelope = JsonSerializer.Deserialize<PfxSecretEnvelope>(decrypted, EnvelopeJsonOptions);
            if (envelope is null ||
                string.IsNullOrWhiteSpace(envelope.PfxBase64) ||
                string.IsNullOrEmpty(envelope.Password))
            {
                return false;
            }

            pfxBytes = Convert.FromBase64String(envelope.PfxBase64);
            loaded = LoadRuntimePkcs12(pfxBytes, envelope.Password);

            if (!loaded.HasPrivateKey || loaded.NotAfter.ToUniversalTime() <= DateTime.UtcNow.AddDays(7))
            {
                loaded.Dispose();
                loaded = null;
                return false;
            }

            fingerprintSha256 = ComputeCertificateFingerprint(loaded);
            certificate = loaded;
            loaded = null;
            return true;
        }
        catch
        {
            loaded?.Dispose();
            certificate = null;
            fingerprintSha256 = "";
            return false;
        }
        finally
        {
            if (decrypted is not null)
                CryptographicOperations.ZeroMemory(decrypted);
            if (pfxBytes is not null)
                CryptographicOperations.ZeroMemory(pfxBytes);
        }
    }

    private X509Certificate2 CreateAndPersistCertificateLocked(out string fingerprintSha256)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(CertSubjectDistinguishedName, ecdsa, HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(
                certificateAuthority: false,
                hasPathLengthConstraint: false,
                pathLengthConstraint: 0,
                critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));

        var ekuOids = new OidCollection { new Oid(ServerAuthOid) };
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(ekuOids, critical: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        var seenDns = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost" };
        sanBuilder.AddDnsName("localhost");

        try
        {
            string hostName = Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(hostName) && seenDns.Add(hostName.Trim()))
            {
                sanBuilder.AddDnsName(hostName.Trim());
            }
        }
        catch
        {
        }

        var seenIps = new HashSet<IPAddress>();
        void AddIpOnce(IPAddress ip)
        {
            if (seenIps.Add(ip))
                sanBuilder.AddIpAddress(ip);
        }

        AddIpOnce(IPAddress.Loopback);
        AddIpOnce(IPAddress.IPv6Loopback);
        AddIpOnce(IPAddress.Parse(RemoteControlStore.ExclusiveAuthorizedPeerIp));

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        AddIpOnce(uni.Address);
                    }
                }
            }
        }
        catch
        {
        }

        request.CertificateExtensions.Add(sanBuilder.Build());
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset notBefore = now.AddMinutes(-5);
        DateTimeOffset notAfter = now.AddYears(DefaultValidityYears);

        Span<byte> pwdBytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(pwdBytes);
        string pfxPassword = ConnectorSecretCodec.ToBase64Url(pwdBytes);
        CryptographicOperations.ZeroMemory(pwdBytes);

        byte[]? pfxBytes = null;
        byte[]? envelopeJsonBytes = null;
        try
        {
            using (var ephemeralCert = request.CreateSelfSigned(notBefore, notAfter))
            {
                pfxBytes = ephemeralCert.Export(X509ContentType.Pfx, pfxPassword);
            }

            var envelope = new PfxSecretEnvelope(Convert.ToBase64String(pfxBytes), pfxPassword);
            envelopeJsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, EnvelopeJsonOptions);
            RemoteDpapiHelper.WriteProtectedFileAtomically(_encryptedPfxPath, envelopeJsonBytes, DpapiDescription);

            var runtimeCert = LoadRuntimePkcs12(pfxBytes, pfxPassword);
            fingerprintSha256 = ComputeCertificateFingerprint(runtimeCert);
            return runtimeCert;
        }
        finally
        {
            if (pfxBytes is not null)
                CryptographicOperations.ZeroMemory(pfxBytes);
            if (envelopeJsonBytes is not null)
                CryptographicOperations.ZeroMemory(envelopeJsonBytes);
        }
    }

    private static X509Certificate2 LoadRuntimePkcs12(byte[] pfxBytes, string password)
    {
        X509KeyStorageFlags flags = OperatingSystem.IsWindows()
            ? GetWindowsSchannelKeyStorageFlags()
            : X509KeyStorageFlags.Exportable;
        return X509CertificateLoader.LoadPkcs12(pfxBytes, password, flags);
    }

    [SupportedOSPlatform("windows")]
    private static X509KeyStorageFlags GetWindowsSchannelKeyStorageFlags() =>
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable;

    private sealed record PfxSecretEnvelope(
        [property: JsonPropertyName("pfxBase64")] string PfxBase64,
        [property: JsonPropertyName("password")] string Password);
}
