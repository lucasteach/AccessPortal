using Guichet.Acces.Application.Directory;

namespace Guichet.Acces.Infrastructure.Directory;

public sealed class DemoDirectoryStore
{
    private const string Domain = "DC=exemple,DC=local";
    private const string GroupsRoot = "OU=Groupes," + Domain;

    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private readonly List<DirectoryGroupDetails> _groups;
    private readonly Dictionary<string, DirectoryMember> _users =
        new(StringComparer.OrdinalIgnoreCase);

    public DemoDirectoryStore(TimeProvider clock)
    {
        _clock = clock;
        _groups = Build(clock.GetUtcNow()).ToList();

        foreach (var member in _groups.SelectMany(group => group.Members))
        {
            _users[member.DistinguishedName] = member;
        }
    }

    public DirectorySnapshot Snapshot()
    {
        lock (_sync)
        {
            return new DirectorySnapshot(
                _groups.Select(group => group.Group).ToArray(),
                _clock.GetUtcNow());
        }
    }

    public DirectoryGroupDetails? GetGroup(string name)
    {
        lock (_sync)
        {
            return _groups.FirstOrDefault(details =>
                details.Group.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public DirectoryMember? FindMember(string identity)
    {
        lock (_sync)
        {
            return _users.Values.FirstOrDefault(member => Matches(member, identity));
        }
    }

    public bool ContainsMember(string groupName, string distinguishedName)
    {
        lock (_sync)
        {
            var details = FindGroup(groupName);
            return details?.Members.Any(member =>
                member.DistinguishedName.Equals(distinguishedName, StringComparison.OrdinalIgnoreCase)) == true;
        }
    }

    public bool TryAddMember(string groupName, DirectoryMember member)
    {
        lock (_sync)
        {
            var index = IndexOf(groupName);
            if (index < 0)
            {
                return false;
            }

            var details = _groups[index];
            if (details.Members.Any(existing =>
                    existing.DistinguishedName.Equals(member.DistinguishedName, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var members = details.Members
                .Append(member)
                .OrderBy(existing => existing.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            _users[member.DistinguishedName] = member;
            _groups[index] = Update(details, members);
            return true;
        }
    }

    public bool TryRemoveMember(string groupName, string distinguishedName, out DirectoryMember? removed)
    {
        lock (_sync)
        {
            removed = null;
            var index = IndexOf(groupName);
            if (index < 0)
            {
                return false;
            }

            var details = _groups[index];
            var target = details.Members.FirstOrDefault(member =>
                member.DistinguishedName.Equals(distinguishedName, StringComparison.OrdinalIgnoreCase));

            removed = target;
            if (target is null)
            {
                return false;
            }

            var members = details.Members
                .Where(member => !ReferenceEquals(member, target))
                .ToArray();

            _groups[index] = Update(details, members);
            return true;
        }
    }

    private DirectoryGroupDetails Update(DirectoryGroupDetails details, IReadOnlyList<DirectoryMember> members)
    {
        var now = _clock.GetUtcNow();
        var summary = details.Group with
        {
            MemberCount = members.Count,
            ChangedAt = now
        };

        return new DirectoryGroupDetails(summary, members, now);
    }

    private DirectoryGroupDetails? FindGroup(string name) =>
        _groups.FirstOrDefault(details =>
            details.Group.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private int IndexOf(string name) =>
        _groups.FindIndex(details =>
            details.Group.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool Matches(DirectoryMember member, string identity)
    {
        var value = identity.Trim();
        return member.AccountName.Equals(value, StringComparison.OrdinalIgnoreCase)
               || member.DisplayName.Equals(value, StringComparison.OrdinalIgnoreCase)
               || member.DistinguishedName.Equals(value, StringComparison.OrdinalIgnoreCase)
               || (member.Email?.Equals(value, StringComparison.OrdinalIgnoreCase) ?? false)
               || LocalPart(member.Email).Equals(LocalPart(value), StringComparison.OrdinalIgnoreCase);
    }

    private static string LocalPart(string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity))
        {
            return "";
        }

        var value = identity.Trim();
        var separator = value.LastIndexOf('\\');
        if (separator >= 0)
        {
            value = value[(separator + 1)..];
        }

        var at = value.IndexOf('@');
        return at >= 0 ? value[..at] : value;
    }

    private static IReadOnlyList<DirectoryGroupDetails> Build(DateTimeOffset now) =>
    [
        Group(
            "APP-Portail-Web-Éditeurs",
            "Publication et édition du portail web",
            "Collaboration",
            "Sophie Gagnon",
            "sophie.gagnon",
            now.AddDays(-2),
            [
                ("Amina Benali", "amina.benali", "Conseillère en communication"),
                ("Sophie Gagnon", "sophie.gagnon", "Cheffe d'équipe, Communications"),
                ("Élodie Fortin", "elodie.fortin", "Agente de communication"),
                ("Thomas Bergeron", "thomas.bergeron", "Webmestre"),
                ("Nadia Cissé", "nadia.cisse", "Conseillère en contenu")
            ]),
        Group(
            "APP-Finance-Validation",
            "Validation des bons de commande et engagements",
            "Finance",
            "Jean Lavoie",
            "jean.lavoie",
            now.AddDays(-4),
            [
                ("Jean Lavoie", "jean.lavoie", "Chef d'équipe, Finances"),
                ("Sophie Gagnon", "sophie.gagnon", "Cheffe d'équipe, Finances"),
                ("Martin Ouellet", "martin.ouellet", "Analyste financier"),
                ("Pascale Leclerc", "pascale.leclerc", "Agente de contrôle")
            ]),
        Group(
            "APP-RH-Consultation",
            "Consultation des dossiers RH et de formation",
            "Ressources humaines",
            "Nathalie Fortin",
            "nathalie.fortin",
            now.AddDays(-7),
            [
                ("Émilie Côté", "emilie.cote", "Conseillère RH"),
                ("Nathalie Fortin", "nathalie.fortin", "Directrice adjointe, RH"),
                ("Youssef Amrani", "youssef.amrani", "Technicien RH")
            ]),
        Group(
            "APP-Approvisionnement-Lecture",
            "Consultation des engagements et contrats",
            "Approvisionnement",
            "Luc Bergeron",
            "luc.bergeron",
            now.AddDays(-11),
            [
                ("Karim Haddad", "karim.haddad", "Agent d'approvisionnement"),
                ("Luc Bergeron", "luc.bergeron", "Chef, Approvisionnement"),
                ("Isabelle Roy", "isabelle.roy", "Analyste en contrats"),
                ("Samuel Gagné", "samuel.gagne", "Agent de conformité")
            ]),
        Group(
            "APP-Intranet-Auteurs",
            "Rédaction et publication sur l'intranet interne",
            "Collaboration",
            "Sophie Gagnon",
            "sophie.gagnon",
            now.AddDays(-16),
            [
                ("Chloé Bouchard", "chloe.bouchard", "Conseillère en communication"),
                ("Sophie Gagnon", "sophie.gagnon", "Cheffe d'équipe, Communications")
            ]),
        Group(
            "APP-SOC-Lecture",
            "Lecture des journaux de sécurité et des alertes Sentinel",
            "Sécurité",
            "Marc-Olivier Tremblay",
            "mo.tremblay",
            now.AddDays(-1),
            [
                ("Marc-Olivier Tremblay", "mo.tremblay", "Analyste SOC"),
                ("Priya Nair", "priya.nair", "Analyste SOC"),
                ("Alexandre Pelletier", "alexandre.pelletier", "Responsable SOC")
            ]),
        Group(
            "APP-Direction-Indicateurs",
            "Consultation des indicateurs de performance de la direction",
            "Direction",
            "Louis-Philippe Roy",
            "lp.roy",
            now.AddHours(-9),
            [
                ("Louis-Philippe Roy", "lp.roy", "Analyste, Cabinet du DG"),
                ("Danielle Marchand", "danielle.marchand", "Directrice générale"),
                ("Pierre-Luc Savard", "pierre-luc.savard", "Directeur, Performance"),
                ("Manon Desjardins", "manon.desjardins", "Adjointe de direction"),
                ("Éric Bélanger", "eric.belanger", "Conseiller stratégique")
            ])
    ];

    private static DirectoryGroupDetails Group(
        string name,
        string description,
        string unit,
        string ownerName,
        string ownerAccount,
        DateTimeOffset changedAt,
        IReadOnlyList<(string DisplayName, string Account, string Title)> members)
    {
        var dn = $"CN={name},OU={unit},{GroupsRoot}";
        var summary = new DirectoryGroupSummary(
            name,
            dn,
            description,
            $"OU={unit},{GroupsRoot}",
            ownerName,
            ownerAccount,
            members.Count,
            changedAt);

        var directoryMembers = members
            .Select(member => new DirectoryMember(
                member.DisplayName,
                member.Account,
                $"{member.Account}@exemple.org",
                $"CN={member.DisplayName},OU=Utilisateurs,{Domain}",
                Enabled: true))
            .ToArray();

        return new DirectoryGroupDetails(summary, directoryMembers, changedAt);
    }
}
