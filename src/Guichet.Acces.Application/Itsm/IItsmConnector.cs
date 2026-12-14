namespace Guichet.Acces.Application.Itsm;

public enum ItsmProvider
{
    None,
    ServiceNow,
    JiraServiceManagement
}

public sealed record ItsmTicketValidationResult(
    bool IsValid,
    string TicketNumber,
    string? Status,
    string? RequesterEmail,
    string? Summary,
    string? Error)
{
    public static ItsmTicketValidationResult Valid(
        string ticketNumber,
        string? status,
        string? requesterEmail,
        string? summary) =>
        new(true, ticketNumber, status, requesterEmail, summary, null);

    public static ItsmTicketValidationResult Invalid(string ticketNumber, string error) =>
        new(false, ticketNumber, null, null, null, error);
}

public sealed record ItsmCommentResult(bool Succeeded, string? Error)
{
    public static readonly ItsmCommentResult Ok = new(true, null);

    public static ItsmCommentResult Failure(string error) => new(false, error);
}

public interface IItsmConnector
{
    bool IsEnabled { get; }

    ItsmProvider Provider { get; }

    Task<ItsmTicketValidationResult> ValidateTicketAsync(
        string ticketNumber,
        string expectedRequesterEmail,
        CancellationToken cancellationToken = default);

    Task<ItsmCommentResult> AddAuditCommentAsync(
        string ticketNumber,
        string comment,
        CancellationToken cancellationToken = default);
}
