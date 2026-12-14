using System.DirectoryServices.Protocols;
using System.Net;
using Guichet.Acces.Application.Directory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Directory;

public sealed class LdapDirectoryMembershipWriter(
    IOptions<DirectoryOptions> options,
    ILogger<LdapDirectoryMembershipWriter> logger)
    : IDirectoryMembershipWriter, IDirectoryMemberResolver
{
    private static readonly string[] GroupAttributes =
    [
        "cn",
        "distinguishedName",
        "allowedAttributesEffective"
    ];

    private static readonly string[] MemberAttributes =
    [
        "displayName",
        "sAMAccountName",
        "mail",
        "userAccountControl",
        "distinguishedName"
    ];

    private readonly DirectoryOptions _options = options.Value;

    public async Task<DirectoryMember?> ResolveMemberAsync(
        string identity,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await Task.Run(() =>
            {
                using var connection = Connect();
                var member = FindMember(connection, identity, cancellationToken);
                return member is null ? null : ToDirectoryMember(member);
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Échec de la résolution LDAP de {Identity}.", identity);
            throw new DirectoryUnavailableException(
                "L'annuaire est injoignable. Réessayez plus tard.",
                exception);
        }
    }

    public Task<MembershipWriteResult> AddMemberAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            () => Modify(groupName, memberIdentity, add: true, cancellationToken),
            groupName,
            memberIdentity,
            add: true,
            cancellationToken);

    public Task<MembershipWriteResult> RemoveMemberAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            () => Modify(groupName, memberIdentity, add: false, cancellationToken),
            groupName,
            memberIdentity,
            add: false,
            cancellationToken);

    private MembershipWriteResult Modify(
        string groupName,
        string memberIdentity,
        bool add,
        CancellationToken cancellationToken)
    {
        if (!_options.WritesEnabled)
        {
            return MembershipWriteResult.Failure("Les écritures déléguées sont désactivées.");
        }

        using var connection = Connect();

        var group = FindGroup(connection, groupName, cancellationToken);
        if (group is null)
        {
            return MembershipWriteResult.Failure("Groupe introuvable dans l'annuaire.");
        }

        var groupDn = group.DistinguishedName;
        var allowed = group.Attributes["allowedAttributesEffective"];
        var canWriteMembers = CanWriteMemberAttribute(
            allowed?.GetValues(typeof(string)).OfType<string>());

        if (!canWriteMembers)
        {
            logger.LogWarning(
                "Droit Write Members absent pour le compte de service sur {GroupDn}.",
                groupDn);

            return new MembershipWriteResult(
                false,
                "Le compte de service ne dispose pas du droit Write Members sur ce groupe.",
                groupDn);
        }

        var member = FindMember(connection, memberIdentity, cancellationToken);
        if (member is null)
        {
            return new MembershipWriteResult(
                false,
                "Aucun compte ne correspond à cette identité dans l'annuaire.",
                groupDn);
        }

        var memberDn = member.DistinguishedName;
        var displayName = GetString(member, "displayName")
                          ?? GetString(member, "sAMAccountName")
                          ?? memberDn;

        var modification = new DirectoryAttributeModification
        {
            Name = "member",
            Operation = add ? DirectoryAttributeOperation.Add : DirectoryAttributeOperation.Delete
        };
        modification.Add(memberDn);

        try
        {
            var request = new ModifyRequest(groupDn, modification);

            connection.SendRequest(request);

            var verb = add ? "ajouté à" : "retiré de";
            return new MembershipWriteResult(
                true,
                $"{displayName} a été {verb} groupe.",
                groupDn,
                memberDn,
                displayName);
        }
        catch (DirectoryOperationException exception)
        {
            logger.LogWarning(
                exception,
                "Échec de la modification de {GroupDn} pour {MemberDn}.",
                groupDn,
                memberDn);

            return new MembershipWriteResult(
                false,
                MapError(exception, add),
                groupDn,
                memberDn,
                displayName);
        }
    }

    private SearchResultEntry? FindGroup(
        LdapConnection connection,
        string groupName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var filter = $"(&(objectCategory=group)(objectClass=group)(cn={LdapDirectoryGroupReader.EscapeFilterValue(groupName)}))";
        var request = new SearchRequest(
            _options.SearchBase,
            filter,
            SearchScope.Subtree,
            GroupAttributes)
        {
            TimeLimit = TimeSpan.FromSeconds(_options.TimeoutSeconds)
        };

        var response = (SearchResponse)connection.SendRequest(request);
        return response.Entries.Count == 0 ? null : (SearchResultEntry)response.Entries[0];
    }

    private SearchResultEntry? FindMember(
        LdapConnection connection,
        string identity,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var value = LdapDirectoryGroupReader.EscapeFilterValue(identity.Trim());
        var filter = LooksLikeDistinguishedName(identity)
            ? $"(distinguishedName={value})"
            : $"(&(|(objectCategory=person)(objectCategory=group))(|(sAMAccountName={value})(userPrincipalName={value})(mail={value})))";

        var request = new SearchRequest(
            UsersSearchBase,
            filter,
            SearchScope.Subtree,
            MemberAttributes)
        {
            TimeLimit = TimeSpan.FromSeconds(_options.TimeoutSeconds)
        };

        var response = (SearchResponse)connection.SendRequest(request);
        return response.Entries.Count == 0 ? null : (SearchResultEntry)response.Entries[0];
    }

    private LdapConnection Connect()
    {
        var connection = new LdapConnection(new LdapDirectoryIdentifier(_options.Server, _options.Port))
        {
            AuthType = ParseAuthenticationType(_options.AuthenticationType),
            Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds)
        };

        connection.SessionOptions.ProtocolVersion = 3;
        connection.SessionOptions.SecureSocketLayer = _options.UseSsl;

        try
        {
            if (string.IsNullOrWhiteSpace(_options.BindDistinguishedName))
            {
                connection.Bind();
            }
            else
            {
                connection.Bind(new NetworkCredential(
                    _options.BindDistinguishedName,
                    _options.BindPassword ?? string.Empty));
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task<MembershipWriteResult> RunAsync(
        Func<MembershipWriteResult> operation,
        string groupName,
        string memberIdentity,
        bool add,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(operation, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Échec de l'écriture LDAP ({Action}) sur {Group} pour {Member}.",
                add ? "ajout" : "retrait",
                groupName,
                memberIdentity);

            return MembershipWriteResult.Failure(
                "L'annuaire est injoignable ou a refusé la modification. Réessayez plus tard.");
        }
    }

    private string UsersSearchBase =>
        string.IsNullOrWhiteSpace(_options.UsersSearchBase)
            ? DomainRoot(_options.SearchBase)
            : _options.UsersSearchBase;

    private static string DomainRoot(string distinguishedName)
    {
        var index = distinguishedName.IndexOf("DC=", StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? distinguishedName[index..] : distinguishedName;
    }

    private static bool LooksLikeDistinguishedName(string value) =>
        value.Contains('=', StringComparison.Ordinal)
        && value.Contains(',', StringComparison.Ordinal);

    private static DirectoryMember ToDirectoryMember(SearchResultEntry entry) => new(
        GetString(entry, "displayName")
        ?? GetString(entry, "sAMAccountName")
        ?? entry.DistinguishedName,
        GetString(entry, "sAMAccountName") ?? "",
        GetString(entry, "mail"),
        entry.DistinguishedName,
        IsEnabled(GetString(entry, "userAccountControl")));

    private static bool IsEnabled(string? userAccountControl) =>
        !int.TryParse(userAccountControl, out var flags) || (flags & 2) == 0;

    private static string? GetString(SearchResultEntry entry, string attributeName)
    {
        var attribute = entry.Attributes[attributeName];
        if (attribute is null || attribute.Count == 0)
        {
            return null;
        }

        return attribute.GetValues(typeof(string)).FirstOrDefault() as string;
    }

    private static string MapError(DirectoryOperationException exception, bool add)
    {
        var code = exception.Response?.ResultCode;

        return code switch
        {
            ResultCode.InsufficientAccessRights =>
                "Le compte de service ne dispose pas des droits nécessaires pour modifier les membres.",
            ResultCode.EntryAlreadyExists =>
                "Ce compte est déjà membre du groupe.",
            ResultCode.AttributeOrValueExists when add =>
                "Ce compte est déjà membre du groupe.",
            ResultCode.NoSuchAttribute when !add =>
                "Ce compte n'est pas membre du groupe.",
            ResultCode.UnwillingToPerform =>
                "L'annuaire refuse cette modification avec les droits actuels.",
            _ => "La modification a été refusée par l'annuaire."
        };
    }

    public static bool CanWriteMemberAttribute(IEnumerable<string>? allowedAttributesEffective) =>
        allowedAttributesEffective is not null
        && allowedAttributesEffective.Any(value =>
            value.Equals("member", StringComparison.OrdinalIgnoreCase));

    private static AuthType ParseAuthenticationType(string value) =>
        Enum.TryParse<AuthType>(value, ignoreCase: true, out var authType)
            ? authType
            : throw new InvalidOperationException(
                $"Type d'authentification LDAP inconnu : {value}.");
}
