namespace Guichet.Acces.Application.Imports;

public enum BulkImportAction
{
    Add,
    Remove
}

public sealed record BulkImportRow(
    int Line,
    BulkImportAction? Action,
    string GroupName,
    string MemberIdentity,
    string Reason,
    string? GroupDistinguishedName,
    string? MemberDistinguishedName,
    string? MemberDisplayName,
    bool IsValid,
    string Message);

public sealed record BulkImportPlan(
    string BatchId,
    string FileName,
    DateTimeOffset SimulatedAt,
    IReadOnlyList<BulkImportRow> Rows,
    string? Error)
{
    public int ValidCount => Rows.Count(row => row.IsValid);

    public int InvalidCount => Rows.Count(row => !row.IsValid);

    public bool CanExecute => Error is null && Rows.Count > 0 && InvalidCount == 0;
}

public sealed record BulkImportExecution(
    bool Succeeded,
    BulkImportPlan Plan,
    int AppliedCount,
    int RolledBackCount,
    IReadOnlyList<string> Notes,
    string Message);
