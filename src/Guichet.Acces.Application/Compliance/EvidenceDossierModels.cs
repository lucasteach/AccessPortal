using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Guichet.Acces.Application.Compliance;

public sealed class EvidenceSigningOptions
{
    public bool Enabled { get; set; }

    public string? PfxPath { get; set; }

    public string? PfxPassword { get; set; }

    public string? StoreThumbprint { get; set; }

    public IReadOnlyList<string> Validate()
    {
        if (!Enabled)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(PfxPath) && string.IsNullOrWhiteSpace(StoreThumbprint))
        {
            return
            [
                "Guichet:EvidenceSigning:PfxPath ou StoreThumbprint est requis lorsque la signature X.509 locale est activée."
            ];
        }

        return [];
    }
}

public sealed record EvidenceSignature(
    string SignatureCmsBase64,
    string SignerSubject,
    string SignerThumbprint);

public interface IEvidenceSigner
{
    bool IsEnabled { get; }

    EvidenceSignature? SignDetached(byte[] payload);

    bool VerifyDetached(byte[] payload, string signatureCmsBase64, string? expectedThumbprint = null);
}

public sealed record EvidenceDossierRequest(
    DateTimeOffset From,
    DateTimeOffset To,
    string? CampaignId = null,
    string? RequestId = null,
    string? OrganizationName = null,
    string Language = "fr");

public sealed record EvidenceDossierPackage(
    string DossierId,
    DateTimeOffset GeneratedAtUtc,
    string OrganizationName,
    bool AuditChainValid,
    string ManifestJson,
    byte[] PdfBytes,
    string ManifestSha256,
    string PdfSha256,
    string PackageSha256,
    string? SignatureCmsBase64,
    string? SignerSubject,
    string? SignerThumbprint)
{
    public static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string ComputePackageSha256(string manifestSha256, string pdfSha256) =>
        ComputeSha256Hex(Encoding.UTF8.GetBytes($"{manifestSha256}|{pdfSha256}"));

    public byte[] BuildZipArchive()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "dossier-audit.pdf", PdfBytes);
            WriteEntry(zip, "manifest.json", Encoding.UTF8.GetBytes(ManifestJson));

            var sums = new StringBuilder();
            sums.AppendLine($"{PdfSha256}  dossier-audit.pdf");
            sums.AppendLine($"{ManifestSha256}  manifest.json");
            sums.AppendLine($"# package-sha256: {PackageSha256}");
            if (!string.IsNullOrWhiteSpace(SignerThumbprint))
            {
                sums.AppendLine($"# x509-signer: {SignerSubject} ({SignerThumbprint})");
            }

            WriteEntry(zip, "SHA256SUMS.txt", Encoding.UTF8.GetBytes(sums.ToString()));

            if (!string.IsNullOrWhiteSpace(SignatureCmsBase64))
            {
                WriteEntry(zip, "manifest.json.p7s", Convert.FromBase64String(SignatureCmsBase64));
            }
        }

        return ms.ToArray();
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(content, 0, content.Length);
    }
}

public sealed record EvidenceVerificationResult(
    bool IsValid,
    bool ManifestHashValid,
    bool PdfHashValid,
    bool PackageHashValid,
    bool? SignatureValid,
    string Summary);
