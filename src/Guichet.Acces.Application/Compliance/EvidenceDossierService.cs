using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Localization;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Domain.Compliance;

namespace Guichet.Acces.Application.Compliance;

public sealed class EvidenceDossierService(
    IAuditLog audit,
    IAccessRequestRepository requests,
    IRecertificationStore recertifications,
    IEvidenceSigner signer,
    TimeProvider clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<EvidenceDossierPackage> GenerateAsync(
        EvidenceDossierRequest request,
        string actorEmail,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var dossierId = $"DOSSIER-{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        var orgName = string.IsNullOrWhiteSpace(request.OrganizationName)
            ? "Organisation"
            : request.OrganizationName.Trim();

        var chainValid = audit.VerifyChain();
        var auditEntries = await audit.QueryAsync(
            new AuditFilter(From: request.From, ToExclusive: request.To),
            limit: 2000,
            cancellationToken: cancellationToken);

        var allRequests = await requests.ListAsync(cancellationToken);
        var scopedRequests = allRequests
            .Where(r =>
                (string.IsNullOrWhiteSpace(request.RequestId)
                 || r.Id.Equals(request.RequestId.Trim(), StringComparison.OrdinalIgnoreCase))
                && r.SubmittedAt >= request.From
                && r.SubmittedAt <= request.To)
            .ToArray();

        var campaigns = await recertifications.ListCampaignsAsync(cancellationToken);
        var scopedCampaigns = campaigns
            .Where(c =>
                (string.IsNullOrWhiteSpace(request.CampaignId)
                 || c.Id.Equals(request.CampaignId.Trim(), StringComparison.OrdinalIgnoreCase))
                && c.OpenedAt >= request.From
                && c.OpenedAt <= request.To)
            .ToArray();

        var campaignEvidence = new List<object>();
        foreach (var campaign in scopedCampaigns)
        {
            var items = await recertifications.ListItemsAsync(campaign.Id, cancellationToken);
            campaignEvidence.Add(new
            {
                campaign.Id,
                campaign.Name,
                campaign.ScopePattern,
                campaign.OpenedAt,
                campaign.DueAt,
                campaign.ExpiryAction,
                campaign.Status,
                campaign.CompletedAt,
                TotalItems = items.Count,
                Maintained = items.Count(i => i.Decision == RecertificationDecision.Maintenir),
                Revoked = items.Count(i => i.Decision == RecertificationDecision.Revoquer),
                Pending = items.Count(i => i.Decision == RecertificationDecision.Pending),
                Items = items
            });
        }

        var manifestObject = new
        {
            DossierId = dossierId,
            GeneratedAtUtc = now,
            GeneratedBy = actorEmail,
            Organization = orgName,
            Period = new { request.From, request.To },
            ComplianceStandards = new[] { "ISO 27001", "SOC 2", "Loi 25" },
            AuditIntegrity = new
            {
                ChainVerified = chainValid,
                EntriesInPeriod = auditEntries.Count
            },
            Summary = new
            {
                RequestsCount = scopedRequests.Length,
                MultiLevelRequestsCount = scopedRequests.Count(r => r.IsMultiLevel),
                SodWarningsCount = scopedRequests.Sum(r => r.SodWarnings.Count),
                ItsmLinkedCount = scopedRequests.Count(r => !string.IsNullOrWhiteSpace(r.TicketNumber)),
                RecertificationCampaignsCount = scopedCampaigns.Length
            },
            Requests = scopedRequests.Select(r => new
            {
                r.Id,
                r.Scope,
                r.RequesterEmail,
                r.Status,
                r.Risk,
                r.TicketNumber,
                r.SubmittedAt,
                r.DecidedBy,
                r.DecidedAt,
                r.ProvisioningState,
                r.ApprovalSteps,
                r.SodWarnings
            }),
            RecertificationCampaigns = campaignEvidence,
            AuditEntries = auditEntries
        };

        var manifestJson = JsonSerializer.Serialize(manifestObject, JsonOptions);
        var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        var manifestSha256 = EvidenceDossierPackage.ComputeSha256Hex(manifestBytes);

        var lang = GuichetLocalizer.Normalize(request.Language);
        var pdfLines = new List<string>
        {
            GuichetLocalizer.Get("dossier.pdf.org", lang, orgName),
            GuichetLocalizer.Get("dossier.pdf.id", lang, dossierId),
            GuichetLocalizer.Get("dossier.pdf.generated", lang, $"{now:yyyy-MM-dd HH:mm:ss}Z", actorEmail),
            GuichetLocalizer.Get("dossier.pdf.period", lang, $"{request.From:yyyy-MM-dd}", $"{request.To:yyyy-MM-dd}"),
            "ISO 27001 / SOC 2 / Loi 25",
            "",
            GuichetLocalizer.Get(chainValid ? "dossier.pdf.chain.ok" : "dossier.pdf.chain.fail", lang),
            GuichetLocalizer.Get("dossier.pdf.entries", lang, auditEntries.Count),
            GuichetLocalizer.Get(
                "dossier.pdf.requests",
                lang,
                scopedRequests.Length,
                scopedRequests.Count(r => r.IsMultiLevel),
                scopedRequests.Count(r => !string.IsNullOrWhiteSpace(r.TicketNumber))),
            GuichetLocalizer.Get("dossier.pdf.sod", lang, scopedRequests.Sum(r => r.SodWarnings.Count)),
            GuichetLocalizer.Get("dossier.pdf.recert", lang, scopedCampaigns.Length),
            "",
            GuichetLocalizer.Get("dossier.pdf.manifest_hash", lang),
            manifestSha256
        };

        foreach (var req in scopedRequests.Take(20))
        {
            pdfLines.Add(
                $"- {req.Id} | {req.Scope} | {req.RequesterEmail} | {req.Status} | ITSM: {req.TicketNumber ?? "n/a"} | Steps: {req.ApprovalSteps.Count}");
        }

        var pdfBytes = MinimalPdfBuilder.Build(
            GuichetLocalizer.Get("dossier.pdf.title", lang, orgName),
            pdfLines);
        var pdfSha256 = EvidenceDossierPackage.ComputeSha256Hex(pdfBytes);
        var packageSha256 = EvidenceDossierPackage.ComputePackageSha256(manifestSha256, pdfSha256);

        EvidenceSignature? signature = signer.IsEnabled ? signer.SignDetached(manifestBytes) : null;

        await audit.AppendAsync(
            new AuditDraft(
                Actor: actorEmail,
                Action: "Export dossier de preuves",
                GroupName: request.CampaignId ?? request.RequestId ?? "*",
                GroupDistinguishedName: null,
                Target: dossierId,
                TargetDistinguishedName: null,
                Before: "Journal d'audit",
                After: signature is null ? "Dossier PDF+JSON+SHA-256" : "Dossier PDF+JSON+SHA-256+X.509",
                Reason: $"Export conformité ({request.From:yyyy-MM-dd}..{request.To:yyyy-MM-dd})",
                Result: "Succès",
                Detail: $"PackageSHA256={packageSha256}"),
            cancellationToken);

        return new EvidenceDossierPackage(
            dossierId,
            now,
            orgName,
            chainValid,
            manifestJson,
            pdfBytes,
            manifestSha256,
            pdfSha256,
            packageSha256,
            signature?.SignatureCmsBase64,
            signature?.SignerSubject,
            signature?.SignerThumbprint);
    }

    public EvidenceVerificationResult Verify(
        EvidenceDossierPackage package,
        string? expectedSignerThumbprint = null)
    {
        var manifestBytes = Encoding.UTF8.GetBytes(package.ManifestJson);
        var computedManifestSha = EvidenceDossierPackage.ComputeSha256Hex(manifestBytes);
        var computedPdfSha = EvidenceDossierPackage.ComputeSha256Hex(package.PdfBytes);
        var computedPackageSha = EvidenceDossierPackage.ComputePackageSha256(computedManifestSha, computedPdfSha);

        var manifestOk = computedManifestSha.Equals(package.ManifestSha256, StringComparison.OrdinalIgnoreCase);
        var pdfOk = computedPdfSha.Equals(package.PdfSha256, StringComparison.OrdinalIgnoreCase);
        var packageOk = computedPackageSha.Equals(package.PackageSha256, StringComparison.OrdinalIgnoreCase);

        bool? sigOk = null;
        if (!string.IsNullOrWhiteSpace(package.SignatureCmsBase64))
        {
            sigOk = signer.VerifyDetached(manifestBytes, package.SignatureCmsBase64, expectedSignerThumbprint);
        }
        else if (!string.IsNullOrWhiteSpace(expectedSignerThumbprint))
        {
            sigOk = false;
        }

        var valid = manifestOk && pdfOk && packageOk && (sigOk ?? true);
        var summary = valid
            ? "Intégrité cryptographique du dossier vérifiée."
            : "Altération détectée : les empreintes ou la signature du dossier ne correspondent pas.";

        return new EvidenceVerificationResult(valid, manifestOk, pdfOk, packageOk, sigOk, summary);
    }
}
