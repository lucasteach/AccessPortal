using Guichet.Acces.Application.Itsm;

namespace Guichet.Acces.Infrastructure.Itsm;

public sealed class DisabledItsmConnector : IItsmConnector
{
    public bool IsEnabled => false;

    public ItsmProvider Provider => ItsmProvider.None;

    public Task<ItsmTicketValidationResult> ValidateTicketAsync(
        string ticketNumber,
        string expectedRequesterEmail,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ItsmTicketValidationResult.Valid(ticketNumber, "Disabled", expectedRequesterEmail, null));

    public Task<ItsmCommentResult> AddAuditCommentAsync(
        string ticketNumber,
        string comment,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ItsmCommentResult.Ok);
}
