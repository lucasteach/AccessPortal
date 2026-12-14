using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Guichet.Acces.Application.Compliance;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Compliance;

public sealed class LocalX509EvidenceSigner : IEvidenceSigner
{
    private readonly EvidenceSigningOptions _options;
    private readonly X509Certificate2? _injectedCertificate;

    public LocalX509EvidenceSigner(IOptions<EvidenceSigningOptions> options)
    {
        _options = options.Value;
    }

    /// <summary>
    /// Constructeur interne/tests permettant d'injecter un certificat X.509 local déjà chargé.
    /// </summary>
    public LocalX509EvidenceSigner(X509Certificate2 certificate)
    {
        _injectedCertificate = certificate;
        _options = new EvidenceSigningOptions { Enabled = true };
    }

    public bool IsEnabled => _injectedCertificate is not null || _options.Enabled;

    public EvidenceSignature? SignDetached(byte[] payload)
    {
        if (!IsEnabled)
        {
            return null;
        }

        var cert = _injectedCertificate ?? LoadConfiguredCertificate();
        var shouldDispose = _injectedCertificate is null;
        try
        {
            var contentInfo = new ContentInfo(payload);
            var signedCms = new SignedCms(contentInfo, detached: true);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, cert)
            {
                IncludeOption = X509IncludeOption.EndCertOnly
            };
            signedCms.ComputeSignature(signer);

            return new EvidenceSignature(
                Convert.ToBase64String(signedCms.Encode()),
                cert.Subject,
                cert.Thumbprint);
        }
        finally
        {
            if (shouldDispose)
            {
                cert.Dispose();
            }
        }
    }

    public bool VerifyDetached(byte[] payload, string signatureCmsBase64, string? expectedThumbprint = null)
    {
        try
        {
            var cmsBytes = Convert.FromBase64String(signatureCmsBase64);
            var signedCms = new SignedCms(new ContentInfo(payload), detached: true);
            signedCms.Decode(cmsBytes);
            signedCms.CheckSignature(verifySignatureOnly: true);

            if (!string.IsNullOrWhiteSpace(expectedThumbprint))
            {
                var signerCert = signedCms.SignerInfos.Count > 0 ? signedCms.SignerInfos[0].Certificate : null;
                if (signerCert is null
                    || !signerCert.Thumbprint.Equals(expectedThumbprint.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private X509Certificate2 LoadConfiguredCertificate()
    {
        if (!string.IsNullOrWhiteSpace(_options.PfxPath))
        {
            var flags = OperatingSystem.IsMacOS()
                ? X509KeyStorageFlags.DefaultKeySet
                : X509KeyStorageFlags.EphemeralKeySet;
            return X509CertificateLoader.LoadPkcs12FromFile(
                _options.PfxPath.Trim(),
                _options.PfxPassword,
                flags);
        }

        if (!string.IsNullOrWhiteSpace(_options.StoreThumbprint))
        {
            var thumb = _options.StoreThumbprint.Replace(" ", "", StringComparison.Ordinal).Trim();
            foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
            {
                using var store = new X509Store(StoreName.My, location);
                store.Open(OpenFlags.ReadOnly);
                var matches = store.Certificates.Find(X509FindType.FindByThumbprint, thumb, validOnly: false);
                if (matches.Count > 0)
                {
                    return matches[0];
                }
            }
        }

        throw new InvalidOperationException(
            "Aucun certificat X.509 local trouvé pour signer le dossier de preuves.");
    }
}
