using Guichet.Acces.Application.Auditing;

namespace Guichet.Acces.Web.Testing;

public static class AuditSeed
{
    public static IReadOnlyList<AuditDraft> Create() =>
    [
        new(
            "Sophie Gagnon",
            "Ajout d'adhésion",
            "APP-Portail-Web-Éditeurs",
            "CN=APP-Portail-Web-Éditeurs,OU=Groupes,DC=guichet,DC=local",
            "Thomas Bergeron",
            "CN=Thomas Bergeron,OU=Utilisateurs,DC=guichet,DC=local",
            "absent",
            "membre",
            "D-2026-0001 · Besoin éditorial du portail web",
            "Succès",
            "Adhésion ajoutée depuis la demande approuvée."),
        new(
            "Marie-Claude Boisvert",
            "Décision d'approbation",
            "APP-Portail-Web-Éditeurs",
            "CN=APP-Portail-Web-Éditeurs,OU=Groupes,DC=guichet,DC=local",
            "D-2026-0001",
            null,
            "En attente",
            "Approuvée",
            "Revue du propriétaire et séparation des fonctions validées.",
            "Succès",
            "Décision enregistrée avec échéance de 90 jours."),
        new(
            "Sophie Gagnon",
            "Ajout d'adhésion",
            "APP-Intranet-Auteurs",
            "CN=APP-Intranet-Auteurs,OU=Groupes,DC=guichet,DC=local",
            "Chloé Bouchard",
            "CN=Chloé Bouchard,OU=Utilisateurs,DC=guichet,DC=local",
            "absent",
            "membre",
            "D-2026-0002 · Contribution au comité éditorial",
            "Succès",
            "Adhésion temporaire ajoutée pour 90 jours."),
        new(
            "Tâche d'expiration",
            "Planification d'expiration",
            "APP-Intranet-Auteurs",
            "CN=APP-Intranet-Auteurs,OU=Groupes,DC=guichet,DC=local",
            "Chloé Bouchard",
            "CN=Chloé Bouchard,OU=Utilisateurs,DC=guichet,DC=local",
            "membre",
            "membre · échéance planifiée",
            "Adhésion temporaire arrivant à échéance.",
            "Succès",
            "Échéance planifiée par le propriétaire du groupe."),
        new(
            "Import CSV",
            "Import d'adhésions",
            "APP-Portail-Web-Éditeurs",
            "CN=APP-Portail-Web-Éditeurs,OU=Groupes,DC=guichet,DC=local",
            "Lot IMP-2026-0007",
            null,
            "0 adhésion",
            "2 adhésions",
            "Chargement mensuel validé par la gouvernance.",
            "Succès",
            "2 ajouts, 0 retrait, 0 rejet.")
    ];
}
