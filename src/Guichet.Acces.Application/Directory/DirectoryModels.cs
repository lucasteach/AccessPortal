namespace Guichet.Acces.Application.Directory;

public sealed record DirectoryGroupSummary(
    string Name,
    string DistinguishedName,
    string Description,
    string OrganizationalUnit,
    string? OwnerName,
    string? OwnerAccountName,
    int MemberCount,
    DateTimeOffset? ChangedAt);

public sealed record DirectoryMember(
    string DisplayName,
    string AccountName,
    string? Email,
    string DistinguishedName,
    bool Enabled);

public sealed record DirectoryGroupDetails(
    DirectoryGroupSummary Group,
    IReadOnlyList<DirectoryMember> Members,
    DateTimeOffset CapturedAt);

public sealed record DirectorySnapshot(
    IReadOnlyList<DirectoryGroupSummary> Groups,
    DateTimeOffset CapturedAt);
