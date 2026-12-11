using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Infrastructure.Persistence;

public static class AccessRequestSeed
{
    public static IReadOnlyList<AccessRequest> Create(DateTimeOffset now)
    {
        var requests = new List<AccessRequest>
        {
            new()
            {
                Id = "D-2026-0148",
                Kind = RequestKind.Group,
                Title = "Accès au groupe",
                Scope = "APP-Portail-Web-Éditeurs",
                RequesterName = "Amina Benali",
                RequesterInitials = "AB",
                RequesterRole = "Conseillère en communication",
                RequesterEmail = "amina.benali@exemple.org",
                TypeLabel = "Groupe AD · Portail web",
                Duration = "90 jours",
                DueAt = now.AddHours(26),
                Risk = RequestRisk.Medium,
                Justification = "Je dois publier les publications officielles pour la semaine du 27 octobre. Le groupe donne le droit d'édition sur le portail.",
                SubmittedAt = now.AddHours(-22),
                Checks =
                [
                    "Propriétaire du groupe confirmé",
                    "Compte actif et non expiré",
                    "MFA satisfait aujourd'hui",
                    "Séparation des fonctions respectée"
                ],
                Timeline =
                [
                    new(now.AddHours(-22), "Soumis par Amina Benali"),
                    new(now.AddHours(-22).AddMinutes(1), "Propriétaire confirmé : Sophie Gagnon"),
                    new(now.AddHours(-22).AddMinutes(1), "En attente de votre décision")
                ]
            },
            new()
            {
                Id = "D-2026-0147",
                Kind = RequestKind.Role,
                Title = "Rôle Entra",
                Scope = "Lecteur de sécurité",
                RequesterName = "Marc-Olivier Tremblay",
                RequesterInitials = "MT",
                RequesterRole = "Analyste SOC",
                RequesterEmail = "mo.tremblay@exemple.org",
                TypeLabel = "Rôle Entra · PIM",
                Duration = "8 heures",
                DueAt = now.AddHours(-2),
                Risk = RequestRisk.High,
                Justification = "Investigation sur un signal Sentinel : besoin de lecture des journaux d'annuaire pour la journée, sans modification.",
                SubmittedAt = now.AddHours(-50),
                Checks =
                [
                    "Éligibilité PIM confirmée",
                    "MFA satisfait aujourd'hui",
                    "Approbation du PRA requise",
                    "Durée limitée à 8 h"
                ],
                Timeline =
                [
                    new(now.AddHours(-50), "Soumis par Marc-Olivier Tremblay"),
                    new(now.AddHours(-50).AddMinutes(1), "Éligibilité PIM vérifiée"),
                    new(now.AddHours(-50).AddMinutes(1), "En attente de votre décision")
                ]
            },
            new()
            {
                Id = "D-2026-0146",
                Kind = RequestKind.Group,
                Title = "Accès au groupe",
                Scope = "APP-Finance-Validation",
                RequesterName = "Sophie Gagnon",
                RequesterInitials = "SG",
                RequesterRole = "Chef d'équipe, Finances",
                RequesterEmail = "sophie.gagnon@exemple.org",
                TypeLabel = "Groupe AD · Finance",
                Duration = "30 jours",
                DueAt = now.AddHours(29),
                Risk = RequestRisk.High,
                Justification = "Remplacement temporaire de la validation des bons de commande pendant les vacances de la titulaire.",
                SubmittedAt = now.AddHours(-19),
                Checks =
                [
                    "Propriétaire du groupe confirmé",
                    "Compte actif et non expiré",
                    "MFA satisfait aujourd'hui",
                    "Séparation des fonctions respectée"
                ],
                Timeline =
                [
                    new(now.AddHours(-19), "Soumis par Sophie Gagnon"),
                    new(now.AddHours(-19).AddMinutes(1), "Propriétaire confirmé : Jean Lavoie"),
                    new(now.AddHours(-19).AddMinutes(1), "En attente de votre décision")
                ]
            },
            new()
            {
                Id = "D-2026-0145",
                Kind = RequestKind.Package,
                Title = "Paquet d'accès",
                Scope = "Tableau de bord DG",
                RequesterName = "Louis-Philippe Roy",
                RequesterInitials = "LR",
                RequesterRole = "Analyste, Cabinet du DG",
                RequesterEmail = "lp.roy@exemple.org",
                TypeLabel = "Entitlement Management",
                Duration = "Permanent",
                DueAt = now.AddHours(44),
                Risk = RequestRisk.Low,
                Justification = "Consultation des indicateurs trimestriels pour préparer le comité de direction du 30 octobre.",
                SubmittedAt = now.AddHours(-4),
                Checks =
                [
                    "Politique du paquet respectée",
                    "Compte actif et non expiré",
                    "MFA satisfait aujourd'hui",
                    "Aucun conflit de rôle détecté"
                ],
                Timeline =
                [
                    new(now.AddHours(-4), "Soumis par Louis-Philippe Roy"),
                    new(now.AddHours(-4).AddMinutes(1), "Politique du paquet validée"),
                    new(now.AddHours(-4).AddMinutes(1), "En attente de votre décision")
                ]
            },
            new()
            {
                Id = "D-2026-0144",
                Kind = RequestKind.Group,
                Title = "Accès au groupe",
                Scope = "APP-RH-Consultation",
                RequesterName = "Émilie Côté",
                RequesterInitials = "EC",
                RequesterRole = "Conseillère RH",
                RequesterEmail = "emilie.cote@exemple.org",
                TypeLabel = "Groupe AD · RH",
                Duration = "Permanent",
                DueAt = now.AddDays(-2),
                Risk = RequestRisk.Low,
                Justification = "Consultation du dossier RH pour le suivi des dossiers de formation.",
                SubmittedAt = now.AddDays(-5),
                Checks =
                [
                    "Propriétaire du groupe confirmé",
                    "Compte actif et non expiré",
                    "MFA satisfait aujourd'hui",
                    "Séparation des fonctions respectée"
                ],
                Timeline =
                [
                    new(now.AddDays(-5), "Soumis par Émilie Côté"),
                    new(now.AddDays(-5).AddMinutes(1), "Propriétaire confirmé : Nathalie Fortin"),
                    new(now.AddDays(-3), "Approuvé par marie-claude.boisvert@exemple.org")
                ],
                Status = RequestStatus.Approved,
                DecisionReason = "Accès nécessaire à la consultation du dossier RH.",
                DecidedBy = "marie-claude.boisvert@exemple.org",
                DecidedAt = now.AddDays(-3)
            },
            new()
            {
                Id = "D-2026-0143",
                Kind = RequestKind.Group,
                Title = "Accès au groupe",
                Scope = "APP-Approvisionnement-Lecture",
                RequesterName = "Karim Haddad",
                RequesterInitials = "KH",
                RequesterRole = "Agent d'approvisionnement",
                RequesterEmail = "karim.haddad@exemple.org",
                TypeLabel = "Groupe AD · Approvisionnement",
                Duration = "30 jours",
                DueAt = now.AddDays(-1),
                Risk = RequestRisk.Medium,
                Justification = "Consultation des engagements pour préparer le rapport mensuel.",
                SubmittedAt = now.AddDays(-4),
                Checks =
                [
                    "Propriétaire du groupe confirmé",
                    "Compte actif et non expiré",
                    "MFA satisfait aujourd'hui",
                    "Séparation des fonctions respectée"
                ],
                Timeline =
                [
                    new(now.AddDays(-4), "Soumis par Karim Haddad"),
                    new(now.AddDays(-4).AddMinutes(1), "Propriétaire confirmé : Luc Bergeron"),
                    new(now.AddDays(-2), "Refusé par marie-claude.boisvert@exemple.org")
                ],
                Status = RequestStatus.Refused,
                DecisionReason = "Le groupe donne un accès en écriture, incompatible avec le besoin de consultation.",
                DecidedBy = "marie-claude.boisvert@exemple.org",
                DecidedAt = now.AddDays(-2)
            }
        };

        return requests;
    }
}
