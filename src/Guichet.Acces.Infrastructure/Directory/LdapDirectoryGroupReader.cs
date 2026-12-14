using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Guichet.Acces.Application.Directory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Directory;

public sealed partial class LdapDirectoryGroupReader(
    IOptions<DirectoryOptions> options,
    TimeProvider clock,
    ILogger<LdapDirectoryGroupReader> logger) : IDirectoryGroupReader
{
    private static readonly string[] GroupAttributes =
    [
        "cn",
        "distinguishedName",
        "description",
        "managedBy",
        "member",
        "whenChanged"
    ];

    private static readonly string[] MemberAttributes =
    [
        "displayName",
        "sAMAccountName",
        "mail",
        "distinguishedName",
        "userAccountControl",
        "objectClass"
    ];

    private readonly DirectoryOptions _options = options.Value;

    public Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default) =>
        RunAsync(ReadGroups, cancellationToken);

    public Task<DirectoryGroupDetails?> ReadGroupAsync(
        string name,
        CancellationToken cancellationToken = default) =>
        RunAsync(cancellationToken => ReadGroup(name, cancellationToken), cancellationToken);

    private DirectorySnapshot ReadGroups(CancellationToken cancellationToken)
    {
        using var connection = Connect();
        var entries = Search(
            connection,
            _options.SearchBase,
            BuildGroupFilter(),
            SearchScope.Subtree,
            GroupAttributes,
            cancellationToken);

        var owners = ResolveOwners(
            connection,
            entries.Select(entry => GetString(entry, "managedBy")).OfType<string>(),
            cancellationToken);

        // Lectura ligera de conteo de miembros para todos los grupos
        // (evita enumerar todos los miembros con range queries completas)
        var memberCounts = entries
            .Select(entry => (Entry: entry, Count: ReadMemberCount(connection, entry, cancellationToken)))
            .ToList();

        var groups = memberCounts
            .Select(mc => ToSummary(connection, mc.Entry, owners, cancellationToken, mc.Count))
            .OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new DirectorySnapshot(groups, clock.GetUtcNow());
    }

    private DirectoryGroupDetails? ReadGroup(string name, CancellationToken cancellationToken)
    {
        using var connection = Connect();
        var filter = $"(&(objectCategory=group)(objectClass=group)(cn={EscapeFilterValue(name)}))";
        var entries = Search(
            connection,
            _options.SearchBase,
            filter,
            SearchScope.Subtree,
            GroupAttributes,
            cancellationToken);

        if (entries.Count == 0)
        {
            return null;
        }

        var entry = entries[0];
        var ownerDns = GetString(entry, "managedBy") is { } ownerDn ? new[] { ownerDn } : [];
        var owners = ResolveOwners(connection, ownerDns, cancellationToken);
        var memberDns = ReadMemberDns(connection, entry, cancellationToken);
        var summary = ToSummary(connection, entry, owners, cancellationToken, memberDns.Count);
        var members = ResolveMembers(connection, memberDns, cancellationToken);

        return new DirectoryGroupDetails(summary, members, clock.GetUtcNow());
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

    private List<SearchResultEntry> Search(
        LdapConnection connection,
        string searchBase,
        string filter,
        SearchScope scope,
        string[] attributes,
        CancellationToken cancellationToken)
    {
        var results = new List<SearchResultEntry>();
        byte[]? cookie = null;
        var pageSize = Math.Max(1, _options.PageSize);

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var request = new SearchRequest(searchBase, filter, scope, attributes)
            {
                TimeLimit = TimeSpan.FromSeconds(_options.TimeoutSeconds)
            };

            var page = new PageResultRequestControl(pageSize);
            if (cookie is { Length: > 0 })
            {
                page.Cookie = cookie;
            }

            request.Controls.Add(page);

            var response = (SearchResponse)connection.SendRequest(request);
            foreach (SearchResultEntry entry in response.Entries)
            {
                results.Add(entry);
            }

            cookie = response.Controls
                .OfType<PageResultResponseControl>()
                .FirstOrDefault()
                ?.Cookie;
        }
        while (cookie is { Length: > 0 });

        return results;
    }

    private DirectoryGroupSummary ToSummary(
        LdapConnection connection,
        SearchResultEntry entry,
        IReadOnlyDictionary<string, DirectoryOwner> owners,
        CancellationToken cancellationToken,
        int? memberCount = null)
    {
        var ownerDn = GetString(entry, "managedBy");
        owners.TryGetValue(ownerDn ?? string.Empty, out var owner);

        return new DirectoryGroupSummary(
            GetString(entry, "cn") ?? NameFromDn(entry.DistinguishedName),
            entry.DistinguishedName,
            GetString(entry, "description") ?? "",
            UnitFromDn(entry.DistinguishedName),
            owner?.DisplayName,
            owner?.AccountName,
            memberCount ?? ReadMemberDns(connection, entry, cancellationToken).Count,
            ParseChanged(GetString(entry, "whenChanged")));
    }

    private Dictionary<string, DirectoryOwner> ResolveOwners(
        LdapConnection connection,
        IEnumerable<string> distinguishedNames,
        CancellationToken cancellationToken)
    {
        var owners = new Dictionary<string, DirectoryOwner>(StringComparer.OrdinalIgnoreCase);
        var unique = distinguishedNames
            .Where(dn => !string.IsNullOrWhiteSpace(dn))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var chunk in unique.Chunk(100))
        {
            var filter = BuildDistinguishedNameFilter(chunk);
            var entries = Search(
                connection,
                UsersSearchBase,
                filter,
                SearchScope.Subtree,
                ["displayName", "sAMAccountName", "distinguishedName"],
                cancellationToken);

            foreach (var entry in entries)
            {
                var account = GetString(entry, "sAMAccountName") ?? "";
                var display = GetString(entry, "displayName")
                              ?? (string.IsNullOrWhiteSpace(account) ? NameFromDn(entry.DistinguishedName) : account);

                owners[entry.DistinguishedName] = new DirectoryOwner(display, account);
            }
        }

        return owners;
    }

    private IReadOnlyList<DirectoryMember> ResolveMembers(
        LdapConnection connection,
        IReadOnlyList<string> distinguishedNames,
        CancellationToken cancellationToken)
    {
        var members = new List<DirectoryMember>();

        foreach (var chunk in distinguishedNames.Chunk(100))
        {
            var filter = BuildDistinguishedNameFilter(chunk);
            var entries = Search(
                connection,
                UsersSearchBase,
                filter,
                SearchScope.Subtree,
                MemberAttributes,
                cancellationToken);

            foreach (var entry in entries)
            {
                var account = GetString(entry, "sAMAccountName") ?? "";
                var display = GetString(entry, "displayName")
                              ?? (string.IsNullOrWhiteSpace(account) ? NameFromDn(entry.DistinguishedName) : account);

                members.Add(new DirectoryMember(
                    display,
                    account,
                    GetString(entry, "mail"),
                    entry.DistinguishedName,
                    IsEnabled(entry)));
            }
        }

        return members
            .OrderBy(member => member.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private IReadOnlyList<string> ReadMemberDns(
        LdapConnection connection,
        SearchResultEntry entry,
        CancellationToken cancellationToken)
    {
        var values = new List<string>();
        var attribute = FindMemberAttribute(entry);
        if (attribute is null)
        {
            return values;
        }

        AddValues(attribute, values);

        var guard = 0;
        while (TryParseRange(attribute.Name, out var start, out var end)
               && end.HasValue
               && guard++ < 100)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var request = new SearchRequest(
                entry.DistinguishedName,
                "(objectClass=*)",
                SearchScope.Base,
                $"member;range={end.Value + 1}-*")
            {
                TimeLimit = TimeSpan.FromSeconds(_options.TimeoutSeconds)
            };

            var response = (SearchResponse)connection.SendRequest(request);
            if (response.Entries.Count == 0)
            {
                break;
            }

            var next = (SearchResultEntry)response.Entries[0];
            attribute = FindMemberAttribute(next);
            if (attribute is null)
            {
                break;
            }

            AddValues(attribute, values);

            if (attribute.Name.Equals("member", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!TryParseRange(attribute.Name, out start, out end))
            {
                break;
            }
        }

        return values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Obtiene el número de miembros de un grupo sin enumerarlos.
    /// Utiliza una consulta base-scoped con <c>member;range=0-0</c>
    /// y deriva el conteo del sufijo de rango en el nombre del atributo.
    /// </summary>
    private int ReadMemberCount(
        LdapConnection connection,
        SearchResultEntry entry,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var request = new SearchRequest(
            entry.DistinguishedName,
            "(objectClass=*)",
            SearchScope.Base,
            "member;range=0-0")
        {
            TimeLimit = TimeSpan.FromSeconds(_options.TimeoutSeconds)
        };

        var response = (SearchResponse)connection.SendRequest(request);
        if (response.Entries.Count == 0)
        {
            return 0;
        }

        var attr = FindMemberAttribute(response.Entries[0]);
        if (attr is null)
        {
            return 0;
        }

        // Sin sufijo de rango → respuesta final exacta
        if (attr.Name.Equals("member", StringComparison.OrdinalIgnoreCase))
        {
            return attr.Count;
        }

        return ExtractCountFromRange(attr.Name);
    }

    private static int ExtractCountFromRange(string attributeName)
    {
        var match = RangePattern().Match(attributeName);
        if (!match.Success)
        {
            return 0;
        }

        var start = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var endGroup = match.Groups[2];

        if (endGroup.Success)
        {
            // member;range=0-M → count = M + 1
            var end = int.Parse(endGroup.Value, CultureInfo.InvariantCulture);
            return end - start + 1;
        }

        // member;range=N-* → no podemos saber el conteo exacto
        // Esto no debería ocurrir con range=0-0, pero manejamos el caso
        return 0;
    }

    private static DirectoryAttribute? FindMemberAttribute(SearchResultEntry entry)
    {
        foreach (string name in entry.Attributes.AttributeNames)
        {
            if (name.Equals("member", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("member;range=", StringComparison.OrdinalIgnoreCase))
            {
                return entry.Attributes[name];
            }
        }

        return null;
    }

    private static void AddValues(DirectoryAttribute attribute, ICollection<string> values)
    {
        foreach (var value in attribute.GetValues(typeof(string)))
        {
            if (value is string text && !string.IsNullOrWhiteSpace(text))
            {
                values.Add(text);
            }
        }
    }

    private static bool TryParseRange(string attributeName, out int start, out int? end)
    {
        var match = RangePattern().Match(attributeName);
        if (!match.Success)
        {
            start = 0;
            end = null;
            return false;
        }

        start = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        end = match.Groups[2].Success
            ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)
            : null;

        return true;
    }

    private string BuildGroupFilter()
    {
        var filter = new StringBuilder("(&(objectCategory=group)(objectClass=group)");
        if (!string.IsNullOrWhiteSpace(_options.ManagedGroupPrefix))
        {
            filter.Append("(cn=")
                .Append(EscapeFilterValue(_options.ManagedGroupPrefix))
                .Append("*)");
        }

        return filter.Append(')').ToString();
    }

    private static string BuildDistinguishedNameFilter(IEnumerable<string> distinguishedNames) =>
        "(|" + string.Concat(distinguishedNames.Select(dn =>
            $"(distinguishedName={EscapeFilterValue(dn)})")) + ")";

    private string UsersSearchBase =>
        string.IsNullOrWhiteSpace(_options.UsersSearchBase)
            ? DomainRoot(_options.SearchBase)
            : _options.UsersSearchBase;

    private static string DomainRoot(string distinguishedName)
    {
        var index = distinguishedName.IndexOf("DC=", StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? distinguishedName[index..] : distinguishedName;
    }

    private static string UnitFromDn(string distinguishedName)
    {
        var index = distinguishedName.IndexOf(',');
        return index >= 0 ? distinguishedName[(index + 1)..] : distinguishedName;
    }

    private static string NameFromDn(string distinguishedName)
    {
        var first = distinguishedName.Split(',')[0];
        return first.StartsWith("CN=", StringComparison.OrdinalIgnoreCase) ? first[3..] : first;
    }

    private static string? GetString(SearchResultEntry entry, string attributeName)
    {
        var attribute = entry.Attributes[attributeName];
        if (attribute is null || attribute.Count == 0)
        {
            return null;
        }

        return attribute.GetValues(typeof(string)).FirstOrDefault() as string;
    }

    private static bool IsEnabled(SearchResultEntry entry)
    {
        var classes = entry.Attributes["objectClass"]?
            .GetValues(typeof(string))
            .OfType<string>()
            .ToArray() ?? [];

        if (!classes.Any(value => value.Equals("user", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var raw = GetString(entry, "userAccountControl");
        return !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags)
               || (flags & 2) == 0;
    }

    private static DateTimeOffset? ParseChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string[] formats = ["yyyyMMddHHmmss.0Z", "yyyyMMddHHmmssZ", "yyyyMMddHHmmss.fZ"];
        return DateTimeOffset.TryParseExact(
            value,
            formats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static AuthType ParseAuthenticationType(string value) =>
        Enum.TryParse<AuthType>(value, ignoreCase: true, out var authType)
            ? authType
            : throw new InvalidOperationException(
                $"Type d'authentification LDAP inconnu : {value}.");

    public static string EscapeFilterValue(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\':
                    escaped.Append("\\5c");
                    break;
                case '*':
                    escaped.Append("\\2a");
                    break;
                case '(':
                    escaped.Append("\\28");
                    break;
                case ')':
                    escaped.Append("\\29");
                    break;
                case '\0':
                    escaped.Append("\\00");
                    break;
                default:
                    escaped.Append(character);
                    break;
            }
        }

        return escaped.ToString();
    }

    public async Task<IReadOnlySet<string>> GetManagedGroupsAsync(
        string accountName,
        CancellationToken cancellationToken = default) =>
        await RunAsync(ct => DiscoverManagedGroups(accountName, ct), cancellationToken);

    private IReadOnlySet<string> DiscoverManagedGroups(
        string accountName,
        CancellationToken cancellationToken)
    {
        using var connection = Connect();

        var userDns = ResolveUserDns(connection, accountName, cancellationToken);
        if (userDns.Count == 0)
        {
            return new HashSet<string>();
        }

        var filter = BuildManagedByFilter(userDns);
        var entries = Search(
            connection,
            _options.SearchBase,
            filter,
            SearchScope.Subtree,
            ["cn", "managedBy"],
            cancellationToken);

        return entries
            .Select(entry => GetString(entry, "cn") ?? NameFromDn(entry.DistinguishedName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private List<string> ResolveUserDns(
        LdapConnection connection,
        string accountName,
        CancellationToken cancellationToken)
    {
        var filter = $"(&(objectClass=user)(sAMAccountName={EscapeFilterValue(accountName)}))";
        var entries = Search(
            connection,
            UsersSearchBase,
            filter,
            SearchScope.Subtree,
            ["distinguishedName"],
            cancellationToken);

        return entries
            .Select(entry => entry.DistinguishedName)
            .ToList();
    }

    private static string BuildManagedByFilter(IReadOnlyList<string> userDns)
    {
        var filter = new StringBuilder("(&(objectCategory=group)(objectClass=group)(");
        foreach (var dn in userDns)
        {
            filter.Append("(managedBy=")
                .Append(EscapeFilterValue(dn))
                .Append(')');
        }

        return filter.Append(')').ToString();
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, T> operation, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => operation(cancellationToken), cancellationToken);
        }
        catch (LdapException exception)
        {
            logger.LogError(exception, "Échec de la lecture de l'annuaire LDAP.");
            throw new DirectoryUnavailableException(
                "L'annuaire est temporairement injoignable. Réessayez dans quelques instants.",
                exception);
        }
    }

    [GeneratedRegex(@"^member;range=(\d+)-(?:(\d+)|\*)$", RegexOptions.IgnoreCase)]
    private static partial Regex RangePattern();

    private sealed record DirectoryOwner(string DisplayName, string AccountName);
}
