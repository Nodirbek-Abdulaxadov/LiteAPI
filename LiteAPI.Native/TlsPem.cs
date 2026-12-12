using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LiteAPI.Native;

/// <summary>A certificate and its private key as the PEM the listener reads.</summary>
internal static class TlsPem
{
    /// <summary>
    /// The certificate (then <paramref name="chain"/>, leaf first) and its private key in PKCS#8.
    /// The key must be exportable: load a PFX with <see cref="X509KeyStorageFlags.Exportable"/>,
    /// or PEM files with <see cref="X509Certificate2.CreateFromPemFile(string, string?)"/>.
    /// </summary>
    public static (byte[] Certificate, byte[] Key) Export(X509Certificate2 certificate, X509Certificate2Collection? chain = null)
    {
        if (!certificate.HasPrivateKey)
            throw new InvalidOperationException("The TLS certificate has no private key.");

        var certs = new StringBuilder(certificate.ExportCertificatePem()).Append('\n');
        if (chain is not null)
        {
            foreach (var extra in chain)
                if (!extra.RawDataMemory.Span.SequenceEqual(certificate.RawDataMemory.Span))
                    certs.Append(extra.ExportCertificatePem()).Append('\n');
        }

        string key;
        try
        {
            key = certificate.GetRSAPrivateKey()?.ExportPkcs8PrivateKeyPem()
                ?? certificate.GetECDsaPrivateKey()?.ExportPkcs8PrivateKeyPem()
                ?? throw new InvalidOperationException("The TLS certificate's key is neither RSA nor ECDSA.");
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                "The TLS certificate's private key cannot be exported. Load it with X509KeyStorageFlags.Exportable, " +
                "or from PEM files with X509Certificate2.CreateFromPemFile.", ex);
        }
        return (Encoding.ASCII.GetBytes(certs.ToString()), Encoding.ASCII.GetBytes(key));
    }
}
