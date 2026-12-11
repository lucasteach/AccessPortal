using Microsoft.Extensions.Logging;

namespace Guichet.Acces.Application.Itsm;

public sealed class ItsmAuditBridge(
    IItsmConnector connector,
    ILogger<ItsmAuditBridge> logger)
{
    public async Task<bool> TryPublishAsync(
        string? ticketNumber,
        string milestone,
        string detail,
        CancellationToken cancellationToken = default)
    {
        if (!connector.IsEnabled || string.IsNullOrWhiteSpace(ticketNumber))
        {
            return false;
        }

        var normalizedTicket = ticketNumber.Trim();
        var comment = $"[Guichet des accès · {milestone}] {detail}";

        try
        {
            var result = await connector.AddAuditCommentAsync(normalizedTicket, comment, cancellationToken);
            if (!result.Succeeded)
            {
                logger.LogWarning(
                    "Échec non bloquant de la publication ITSM sur le billet {Ticket} ({Provider}) : {Error}",
                    normalizedTicket,
                    connector.Provider,
                    result.Error);
                return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Indisponibilité ITSM non bloquante lors de la publication sur le billet {Ticket} ({Provider}).",
                normalizedTicket,
                connector.Provider);
            return false;
        }
    }
}
