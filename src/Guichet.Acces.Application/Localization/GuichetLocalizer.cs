using System.Globalization;

namespace Guichet.Acces.Application.Localization;

public interface IPortalLanguageProvider
{
    string CurrentLanguage { get; }
}

public static class GuichetLocalizer
{
    public const string DefaultLanguage = "fr";

    public static readonly IReadOnlyList<string> SupportedLanguages = ["fr", "en", "es"];

    private static readonly Dictionary<string, (string Fr, string En, string Es)> Catalog =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["portal.title"] = ("Guichet des accès", "Access Portal", "Portal de accesos"),
            ["portal.welcome"] = (
                "Plateforme de gouvernance des accès délégués et auditables.",
                "Delegated and auditable access governance platform.",
                "Plataforma de gobernanza de accesos delegados y auditables."),
            ["portal.footer"] = (
                "Guichet des accès — Gouvernance des identités et des accès",
                "Access Portal — Identity and Access Governance",
                "Portal de accesos — Gobernanza de identidades y accesos"),
            ["notif.submitted.title"] = (
                "Nouvelle demande d'accès · {0}",
                "New access request · {0}",
                "Nueva solicitud de acceso · {0}"),
            ["notif.approved.title"] = (
                "Demande d'accès approuvée · {0}",
                "Access request approved · {0}",
                "Solicitud de acceso aprobada · {0}"),
            ["notif.refused.title"] = (
                "Demande d'accès refusée · {0}",
                "Access request refused · {0}",
                "Solicitud de acceso rechazada · {0}"),
            ["notif.escalated.title"] = (
                "Escalade d'approbation · {0}",
                "Approval escalation · {0}",
                "Escalamiento de aprobación · {0}"),
            ["notif.recert.open.title"] = (
                "Campagne de recertification ouverte · {0}",
                "Recertification campaign opened · {0}",
                "Campaña de recertificación abierta · {0}"),
            ["sod.blocked"] = (
                "Demande bloquée par la séparation des tâches (SoD) : {0}.",
                "Request blocked by Segregation of Duties (SoD): {0}.",
                "Solicitud bloqueada por segregación de funciones (SoD): {0}."),
            ["sod.warning.short"] = (
                "Avertissement SoD détecté : une justification renforcée d'au moins {0} caractères est requise.",
                "SoD warning detected: a reinforced justification of at least {0} characters is required.",
                "Advertencia SoD detectada: se requiere una justificación reforzada de al menos {0} caracteres."),
            ["itsm.ticket.required"] = (
                "Un billet ITSM valide est requis pour demander l'accès à cette ressource.",
                "A valid ITSM ticket is required to request access to this resource.",
                "Se requiere un ticket ITSM válido para solicitar acceso a este recurso."),
            ["dossier.pdf.title"] = (
                "Dossier de preuves d'audit - {0}",
                "Audit Evidence Dossier - {0}",
                "Expediente de evidencias de auditoría - {0}"),
            ["dossier.pdf.org"] = ("Organisation : {0}", "Organization: {0}", "Organización: {0}"),
            ["dossier.pdf.id"] = ("Identifiant du dossier : {0}", "Dossier ID: {0}", "Identificador del expediente: {0}"),
            ["dossier.pdf.generated"] = (
                "Genere le (UTC) : {0} par {1}",
                "Generated at (UTC): {0} by {1}",
                "Generado el (UTC): {0} por {1}"),
            ["dossier.pdf.period"] = (
                "Periode couverte : {0} au {1}",
                "Covered period: {0} to {1}",
                "Período cubierto: {0} al {1}"),
            ["dossier.pdf.chain.ok"] = (
                "Integrite de la chaine SHA-256 audit_entries : VERIFIEE",
                "SHA-256 audit_entries chain integrity: VERIFIED",
                "Integridad de la cadena SHA-256 audit_entries: VERIFICADA"),
            ["dossier.pdf.chain.fail"] = (
                "Integrite de la chaine SHA-256 audit_entries : ALERTE - INTEGRITE COMPROMISE",
                "SHA-256 audit_entries chain integrity: ALERT - COMPROMISED",
                "Integridad de la cadena SHA-256 audit_entries: ALERTA - COMPROMETIDA"),
            ["dossier.pdf.entries"] = (
                "Entrees d'audit sur la periode : {0}",
                "Audit entries in period: {0}",
                "Entradas de auditoría en el período: {0}"),
            ["dossier.pdf.requests"] = (
                "Demandes d'acces : {0} (dont {1} multiniveau, {2} liees ITSM)",
                "Access requests: {0} ({1} multi-level, {2} ITSM-linked)",
                "Solicitudes de acceso: {0} ({1} multinivel, {2} vinculadas a ITSM)"),
            ["dossier.pdf.sod"] = (
                "Avertissements SoD consignes : {0}",
                "Recorded SoD warnings: {0}",
                "Advertencias SoD registradas: {0}"),
            ["dossier.pdf.recert"] = (
                "Campagnes de recertification : {0}",
                "Recertification campaigns: {0}",
                "Campañas de recertificación: {0}"),
            ["dossier.pdf.manifest_hash"] = (
                "Empreinte SHA-256 du manifeste JSON :",
                "JSON manifest SHA-256 digest:",
                "Huella SHA-256 del manifiesto JSON:")
        };

    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return DefaultLanguage;
        }

        var trimmed = code.Trim().ToLowerInvariant();
        if (trimmed.StartsWith("en", StringComparison.Ordinal))
        {
            return "en";
        }

        if (trimmed.StartsWith("es", StringComparison.Ordinal))
        {
            return "es";
        }

        return DefaultLanguage;
    }

    public static string Get(string key, string? language, params object[] args)
    {
        var lang = Normalize(language);
        if (!Catalog.TryGetValue(key, out var entry))
        {
            return key;
        }

        var template = lang switch
        {
            "en" => entry.En,
            "es" => entry.Es,
            _ => entry.Fr
        };

        return args.Length == 0
            ? template
            : string.Format(CultureInfo.InvariantCulture, template, args);
    }
}
