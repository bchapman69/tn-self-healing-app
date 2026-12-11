using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Windows.Tests;

/// <summary>
/// Two code-signing certificates. The first is trusted on this machine (LocalMachine Root and
/// TrustedPublisher, which needs an elevated runner); the second is never trusted. Everything is
/// removed again on dispose.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SigningFixture : IDisposable
{
    private const string CodeSigningUsage = "1.3.6.1.5.5.7.3.3";

    private readonly string _dir = Directory.CreateTempSubdirectory("tnsh-sign-").FullName;
    private readonly string _trustedPfx;
    private readonly string _untrustedPfx;

    public SigningFixture()
    {
        using var trusted = CreateCertificate("TN Self Healing test publisher");
        using var untrusted = CreateCertificate("TN Self Healing untrusted publisher");
        TrustedThumbprint = trusted.Thumbprint;
        UntrustedThumbprint = untrusted.Thumbprint;
        _trustedPfx = Path.Combine(_dir, "trusted.pfx");
        _untrustedPfx = Path.Combine(_dir, "untrusted.pfx");
        File.WriteAllBytes(_trustedPfx, trusted.Export(X509ContentType.Pfx));
        File.WriteAllBytes(_untrustedPfx, untrusted.Export(X509ContentType.Pfx));

        // Public part only: the private key never enters a machine store.
        using var publicPart = new X509Certificate2(trusted.RawData);
        foreach (var storeName in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            store.Add(publicPart);
        }
    }

    public string TrustedThumbprint { get; }

    public string UntrustedThumbprint { get; }

    public string NewScriptPath(string name) => Path.Combine(_dir, name);

    public string SignWithTrusted(string path) => Sign(path, _trustedPfx);

    public string SignWithUntrusted(string path) => Sign(path, _untrustedPfx);

    public void Dispose()
    {
        foreach (var storeName in new[] { StoreName.Root, StoreName.TrustedPublisher })
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            foreach (var found in store.Certificates.Find(X509FindType.FindByThumbprint, TrustedThumbprint, validOnly: false))
            {
                store.Remove(found);
                found.Dispose();
            }
        }

        Directory.Delete(_dir, recursive: true);
    }

    private static X509Certificate2 CreateCertificate(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(CodeSigningUsage)], true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
    }

    /// <summary>
    /// Signs with the real Set-AuthenticodeSignature, the way the playbook scripts are signed.
    /// The key container PowerShell creates for the imported PFX is deleted afterwards.
    /// </summary>
    private static string Sign(string path, string pfx)
    {
        const string Command = """
            $ErrorActionPreference = 'Stop'
            $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($env:TNSH_PFX, '')
            try {
                $result = Set-AuthenticodeSignature -Certificate $cert -FilePath $env:TNSH_SCRIPT
                if ($null -eq $result.SignerCertificate) { throw "not signed: $($result.StatusMessage)" }
            } finally {
                $key = $cert.PrivateKey
                if ($key -is [System.Security.Cryptography.RSACryptoServiceProvider]) {
                    $key.PersistKeyInCsp = $false
                    $key.Clear()
                }
            }
            """;

        var startInfo = new ProcessStartInfo(PowerShellPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", Command })
        {
            startInfo.ArgumentList.Add(argument);
        }

        // A test host started from pwsh 7 hands down its PSModulePath, and Windows PowerShell 5.1 then
        // fails to load its own Security module from the 7.x copy. Without it, 5.1 uses its defaults.
        startInfo.Environment.Remove("PSModulePath");
        startInfo.Environment["TNSH_PFX"] = pfx;
        startInfo.Environment["TNSH_SCRIPT"] = path;
        using var process = Process.Start(startInfo)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"Signing failed: {output}{errors.Result}");
        return path;
    }

    public static string PowerShellPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>Flips one byte of the marker text so the file no longer matches its signed hash.</summary>
    public static void TamperWith(string path, string marker)
    {
        var bytes = File.ReadAllBytes(path);
        var at = Encoding.ASCII.GetString(bytes).IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at >= 0, "The marker text is not in the file.");
        bytes[at] ^= 0x01;
        File.WriteAllBytes(path, bytes);
    }
}
