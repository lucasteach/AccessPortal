using Guichet.Acces.Application.Security;

namespace Guichet.Acces.Application.Directory;

public static class MembershipIdentity
{
    public static bool IsSelf(CurrentUserContext user, string memberIdentity)
    {
        var identity = Normalize(memberIdentity);
        return identity.Equals(user.AccountName, StringComparison.OrdinalIgnoreCase)
               || identity.Equals(user.DisplayName, StringComparison.OrdinalIgnoreCase)
               || identity.Equals(user.Email, StringComparison.OrdinalIgnoreCase)
               || identity.Equals(LocalPart(user.Email), StringComparison.OrdinalIgnoreCase);
    }

    public static bool Matches(DirectoryMember member, string identity)
    {
        var value = identity.Trim();
        return member.AccountName.Equals(value, StringComparison.OrdinalIgnoreCase)
               || member.DisplayName.Equals(value, StringComparison.OrdinalIgnoreCase)
               || member.DistinguishedName.Equals(value, StringComparison.OrdinalIgnoreCase)
               || (member.Email?.Equals(value, StringComparison.OrdinalIgnoreCase) ?? false)
               || LocalPart(member.Email).Equals(LocalPart(value), StringComparison.OrdinalIgnoreCase);
    }

    public static string Key(string groupName, string memberIdentity) =>
        $"{groupName.Trim().ToLowerInvariant()}\u001f{Normalize(memberIdentity).ToLowerInvariant()}";

    private static string Normalize(string identity)
    {
        var value = identity.Trim();
        var separator = value.LastIndexOf('\\');
        if (separator >= 0)
        {
            value = value[(separator + 1)..];
        }

        if (value.Contains('=', StringComparison.Ordinal) && value.Contains(',', StringComparison.Ordinal))
        {
            var first = value.Split(',')[0];
            value = first.StartsWith("CN=", StringComparison.OrdinalIgnoreCase) ? first[3..] : first;
        }

        return value;
    }

    private static string LocalPart(string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity))
        {
            return "";
        }

        var value = Normalize(identity);
        var at = value.IndexOf('@');
        return at >= 0 ? value[..at] : value;
    }
}
