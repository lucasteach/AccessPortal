using System.Security.Cryptography;
using System.Text;

namespace Guichet.Acces.Application.Auditing;

public static class AuditHash
{
    public static string Compute(AuditEntry entry, string previousHash) =>
        Compute(
            entry.Id,
            entry.Timestamp,
            entry.Actor,
            entry.Action,
            entry.GroupName,
            entry.GroupDistinguishedName,
            entry.Target,
            entry.TargetDistinguishedName,
            entry.Before,
            entry.After,
            entry.Reason,
            entry.Result,
            entry.Detail,
            previousHash);

    public static string Compute(
        string id,
        DateTimeOffset timestamp,
        string actor,
        string action,
        string groupName,
        string? groupDistinguishedName,
        string target,
        string? targetDistinguishedName,
        string before,
        string after,
        string reason,
        string result,
        string? detail,
        string previousHash)
    {
        var canonical = string.Join(
            '\u001f',
            id,
            timestamp.ToString("O"),
            actor,
            action,
            groupName,
            groupDistinguishedName ?? "",
            target,
            targetDistinguishedName ?? "",
            before,
            after,
            reason,
            result,
            detail ?? "",
            previousHash);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash);
    }
}
