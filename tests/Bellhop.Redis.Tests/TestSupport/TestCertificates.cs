using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A throwaway certificate authority and a server certificate it issued, for 127.0.0.1 and localhost, written as PEM files
/// to a temporary directory for the servers' containers to copy; disposing it removes the directory. Every server of a
/// run uses the one server certificate, also as the client certificate it presents to the others.
/// </summary>
internal sealed class TestCertificates : IDisposable
{
    /// <summary>The name of the authority's certificate in <see cref="Directory"/>.</summary>
    public const string AuthorityFile = "ca.crt";

    /// <summary>The name of the server's certificate in <see cref="Directory"/>.</summary>
    public const string CertificateFile = "server.crt";

    /// <summary>The name of the server's private key in <see cref="Directory"/>.</summary>
    public const string KeyFile = "server.key";

    private TestCertificates(string directory, X509Certificate2 authority)
    {
        Directory = directory;
        Authority = authority;
    }

    /// <summary>The directory that holds the PEM files.</summary>
    public string Directory { get; }

    /// <summary>The authority's certificate, without its key.</summary>
    public X509Certificate2 Authority { get; }

    /// <summary>The path of the authority's certificate.</summary>
    public string AuthorityPath => Path.Combine(Directory, AuthorityFile);

    /// <summary>Issues the certificates, valid for two days from a day ago, and writes them.</summary>
    public static TestCertificates Create()
    {
        var now = DateTimeOffset.UtcNow;
        using var authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var authorityRequest = new CertificateRequest("CN=Bellhop tests throwaway CA", authorityKey, HashAlgorithmName.SHA256);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, pathLengthConstraint: 0, critical: true));
        authorityRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        authorityRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(authorityRequest.PublicKey, critical: false));
        using var authority = authorityRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(2));

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256);
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));

        // The servers also present it as clients, to each other for replication and on the Cluster bus.
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, includeKeyIdentifier: true, includeIssuerAndSerial: false));
        using var server = serverRequest.Create(authority, now.AddDays(-1), now.AddDays(2), RandomNumberGenerator.GetBytes(16));

        var directory = Path.Combine(Path.GetTempPath(), $"bellhop-tests-tls-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, AuthorityFile), authority.ExportCertificatePem());
            File.WriteAllText(Path.Combine(directory, CertificateFile), server.ExportCertificatePem());
            File.WriteAllText(Path.Combine(directory, KeyFile), serverKey.ExportPkcs8PrivateKeyPem());
            return new TestCertificates(directory, X509CertificateLoader.LoadCertificate(authority.RawData));
        }
        catch
        {
            System.IO.Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    /// <summary>
    /// Accepts a server's certificate only when it names the host and chains to <see cref="Authority"/>, as a client that
    /// trusts the authority alone does; for a connection of the suite's own that StackExchange.Redis does not make.
    /// </summary>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        using var own = new X509Chain();
        own.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        own.ChainPolicy.CustomTrustStore.Add(Authority);
        own.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var presented = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return own.Build(presented);
    }

    public void Dispose()
    {
        Authority.Dispose();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // Already gone.
        }
    }
}
