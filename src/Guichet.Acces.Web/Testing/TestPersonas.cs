using Guichet.Acces.Application.Security;

namespace Guichet.Acces.Web.Testing;

public sealed record TestPersona(
    string Key,
    string RoleLabel,
    string DisplayName,
    string Email,
    string Initials,
    string Description);

public static class TestPersonas
{
    public static IReadOnlyList<TestPersona> All { get; } =
    [
        new(
            "approbateur",
            AppRoles.Label(AppRoles.Approver),
            "Marie-Claude Boisvert",
            "marie-claude.boisvert@exemple.org",
            "MC",
            "Approbatrice de tous les groupes de son périmètre"),
        new(
            "demandeur",
            AppRoles.Label(AppRoles.Requester),
            "Amina Benali",
            "amina.benali@exemple.org",
            "AB",
            "Demandeuse d'accès au portail web"),
        new(
            "proprietaire",
            AppRoles.Label(AppRoles.Owner),
            "Sophie Gagnon",
            "sophie.gagnon@exemple.org",
            "SG",
            "Propriétaire du groupe Portail web uniquement"),
        new(
            "auditeur",
            AppRoles.Label(AppRoles.Auditor),
            "Jean Lavoie",
            "jean.lavoie@exemple.org",
            "JL",
            "Consultation de tous les dossiers, sans décision"),
        new(
            "sans-role",
            "Sans rôle",
            "Invité",
            "invite@exemple.org",
            "IN",
            "Compte authentifié sans rôle applicatif")
    ];

    public static TestPersona? Find(string key) =>
        All.FirstOrDefault(persona => persona.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}
