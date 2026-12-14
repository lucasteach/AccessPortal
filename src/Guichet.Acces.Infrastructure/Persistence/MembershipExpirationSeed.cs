using Guichet.Acces.Application.Expirations;

namespace Guichet.Acces.Infrastructure.Persistence;

public static class MembershipExpirationSeed
{
    public static IReadOnlyList<MembershipExpiration> Create(DateTimeOffset now) =>
    [
        new(
            "EXP-2026-0001",
            "APP-Portail-Web-Éditeurs",
            "thomas.bergeron",
            "Thomas Bergeron",
            now.AddDays(5).AddHours(1),
            "Fin du mandat de webmestre.",
            MembershipExpirationStatus.Scheduled,
            now.AddDays(-25),
            null,
            null,
            null),
        new(
            "EXP-2026-0002",
            "APP-Portail-Web-Éditeurs",
            "nadia.cisse",
            "Nadia Cissé",
            now.AddDays(12).AddHours(2),
            "Accès temporaire pour la refonte du portail.",
            MembershipExpirationStatus.Scheduled,
            now.AddDays(-18),
            null,
            null,
            null),
        new(
            "EXP-2026-0003",
            "APP-Intranet-Auteurs",
            "chloe.bouchard",
            "Chloé Bouchard",
            now.AddDays(28),
            "Revue annuelle des accès de publication.",
            MembershipExpirationStatus.Scheduled,
            now.AddDays(-2),
            null,
            null,
            null)
    ];
}
